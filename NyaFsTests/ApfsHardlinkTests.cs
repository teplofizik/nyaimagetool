using NyaFs.Filesystem.Apfs;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Elements.Fs.Writer;
using NyaFs.ImageFormat.Types;
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Xunit;
using FDir = NyaFs.Filesystem.Universal.Items.Dir;
using FFile = NyaFs.Filesystem.Universal.Items.File;
using FLink = NyaFs.Filesystem.Universal.Items.SymLink;

namespace NyaFsTests
{
    /// <summary>
    /// APFS hard links: one inode (<c>nchildren_or_nlink</c> = number of names), one data
    /// stream/extent set, one attribute set, one directory record per name plus a sibling
    /// link record per name and a sibling map record per sibling id.
    /// </summary>
    public class ApfsHardlinkTests
    {
        private const ulong LinkId = 0x2A;
        private const long ImageSize = 4L << 20;

        /// <summary>Deterministic non-periodic payload (used for "stored once" scans).</summary>
        private static byte[] UniquePayload(int Length = 30000)
        {
            var Res = new byte[Length];
            uint State = 0x12345678;
            for (int I = 0; I < Length; I++)
            {
                State = (State * 1664525u) + 1013904223u;
                Res[I] = (byte)(State >> 24);
            }

            return Res;
        }

        /// <summary>Optionally dump generated images for external apfsck runs.</summary>
        private static void MaybeDump(byte[] Data, string Name)
        {
            var Dir = Environment.GetEnvironmentVariable("NYA_APFS_DUMP");
            if (string.IsNullOrEmpty(Dir))
                return;

            Directory.CreateDirectory(Dir);
            File.WriteAllBytes(Path.Combine(Dir, Name), Data);
        }

        private static byte[] Build(LinuxFilesystem Fs, string Label = "NYAHL")
        {
            if (Fs.FsSize <= 0)
                Fs.FsSize = ImageSize;

            var Builder = new ApfsFsBuilder(Fs.FsSize, Label);
            BaseFsWriter.Populate(Builder, Fs);
            return Builder.GetFilesystemImage();
        }

        private static FilesystemEntry Find(FilesystemEntry[] Entries, string Name) =>
            Entries.Single(E => (E.ShortName == Name) || (E.ShortName == "/" + Name));

        /// <summary>a.txt + b.txt share an inode; d/c.txt is a third name of the same inode.</summary>
        private static LinuxFilesystem Tree(byte[] Data = null, bool WithNestedLink = true,
            bool WithSecondLink = true)
        {
            Data = Data ?? UniquePayload();

            var Fs = new LinuxFilesystem { FsSize = ImageSize };
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Items.Add(new FFile("a.txt", 7, 8, 0x1A4, Data) { HardlinkId = LinkId });
            if (WithSecondLink)
                Fs.Fs.Root.Items.Add(new FFile("b.txt", 7, 8, 0x1A4, Data) { HardlinkId = LinkId });

            var Dir = new FDir("d", 0, 0, 0x1ED);
            Dir.Items.Add(new FFile("d/n.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("plain")));
            if (WithNestedLink)
                Dir.Items.Add(new FFile("d/c.txt", 7, 8, 0x1A4, Data) { HardlinkId = LinkId });
            Fs.Fs.Root.Items.Add(Dir);

            return Fs;
        }

        [Fact]
        public void Apfs_WriterCreatesHardLinks()
        {
            var Data = UniquePayload();
            var Image = Build(Tree(Data));
            MaybeDump(Image, "hardlink.img");

            var Reader = new ApfsReader(Image);
            Assert.True(Reader.IsComplete);
            Assert.Equal(Data, Reader.Read("/a.txt"));
            Assert.Equal(Data, Reader.Read("/b.txt"));
            Assert.Equal(Data, Reader.Read("/d/c.txt"));
            Assert.Equal("plain", Encoding.ASCII.GetString(Reader.Read("/d/n.txt")));

            var Root = Reader.ReadDir("/");
            var A = Find(Root, "a.txt");
            var B = Find(Root, "b.txt");
            var Nested = Find(Reader.ReadDir("/d"), "c.txt");
            var Plain = Find(Reader.ReadDir("/d"), "n.txt");

            Assert.NotNull(A.InodeId);
            Assert.Equal(A.InodeId, B.InodeId);
            Assert.Equal(A.InodeId, Nested.InodeId);

            Assert.Equal(3u, A.LinkCount);
            Assert.Equal(3u, B.LinkCount);
            Assert.Equal(3u, Nested.LinkCount);

            // A plain neighbour keeps its own inode and a single link.
            Assert.NotEqual(A.InodeId, Plain.InodeId);
            Assert.Equal(1u, Plain.LinkCount);

            // Directories report their child count, never a hard link count.
            var Sub = Find(Root, "d");
            Assert.Equal(1u, Sub.LinkCount);
        }

        [Fact]
        public void Apfs_HardLinkDataIsStoredOnce()
        {
            var Data = UniquePayload();
            var Single = Build(Tree(Data, WithNestedLink: false, WithSecondLink: false));
            var Linked = Build(Tree(Data, WithNestedLink: false));

            // The second name reuses the inode, so the payload appears exactly once.  A control
            // image with two independent inodes shows the marker twice.
            Assert.Equal(1, CountOccurrences(Single, Marker(Data)));
            Assert.Equal(1, CountOccurrences(Linked, Marker(Data)));

            var Fs = new LinuxFilesystem { FsSize = ImageSize };
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Items.Add(new FFile("a.txt", 0, 0, 0x1A4, Data));
            Fs.Fs.Root.Items.Add(new FFile("c.txt", 0, 0, 0x1A4, Data));
            Assert.Equal(2, CountOccurrences(Build(Fs), Marker(Data)));
        }

        [Fact]
        public void Apfs_HardLinkSharesMetadataOfFirstInode()
        {
            var Created = new DateTime(2021, 2, 3, 4, 5, 6, DateTimeKind.Utc);
            var Modified = new DateTime(2021, 6, 7, 8, 9, 10, DateTimeKind.Utc);

            var Fs = new LinuxFilesystem { FsSize = ImageSize };
            Fs.Fs.Root.Mode = 0x1ED;

            var A = new FFile("a.txt", 7, 8, 0x1A4, Encoding.ASCII.GetBytes("payload"))
            {
                HardlinkId = LinkId,
                Created = Created,
                Modified = Modified
            };
            A.Xattrs["user.tag"] = Encoding.ASCII.GetBytes("shared");
            Fs.Fs.Root.Items.Add(A);

            // The second name carries its own (ignored) metadata: it belongs to the shared inode.
            var B = new FFile("b.txt", 0, 0, 0x1FF, Encoding.ASCII.GetBytes("payload"))
            {
                HardlinkId = LinkId,
                Created = new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                Modified = new DateTime(2002, 2, 2, 0, 0, 0, DateTimeKind.Utc)
            };
            B.Xattrs["user.other"] = Encoding.ASCII.GetBytes("dropped");
            Fs.Fs.Root.Items.Add(B);

            var Image = Build(Fs);
            MaybeDump(Image, "hardlink-meta.img");

            var Reader = new ApfsReader(Image);
            var Root = Reader.ReadDir("/");
            var EntryA = Find(Root, "a.txt");
            var EntryB = Find(Root, "b.txt");

            Assert.Equal(EntryA.InodeId, EntryB.InodeId);
            Assert.Equal(2u, EntryB.LinkCount);
            Assert.Equal(Modified, EntryB.Modified);
            Assert.Equal(7u, EntryB.User);
            Assert.Equal(8u, EntryB.Group);
            Assert.Equal(0x1A4u, EntryB.HexMode);

            Assert.NotNull(EntryB.Xattrs);
            Assert.Equal("shared", Encoding.ASCII.GetString(EntryB.Xattrs["user.tag"]));
            Assert.False(EntryB.Xattrs.ContainsKey("user.other"));
        }

        [Fact]
        public void Apfs_BuildLoadStoreRoundTrip()
        {
            var Data = UniquePayload();
            var Image = Build(Tree(Data));

            var Fs = new LinuxFilesystem();
            new BaseFsReader(FsType.Unknown, new ApfsReader(Image)).ReadToFs(Fs);

            var Items = Fs.Fs.Root.Items;
            var ItemA = Items.Single(I => I.Filename == "a.txt");
            var ItemB = Items.Single(I => I.Filename == "b.txt");
            var ItemNested = ((FDir)Items.Single(I => I.Filename == "d")).Items
                .Single(I => I.Filename == "d/c.txt");
            Assert.NotNull(ItemA.HardlinkId);
            Assert.Equal(ItemA.HardlinkId, ItemB.HardlinkId);
            Assert.Equal(ItemA.HardlinkId, ItemNested.HardlinkId);
            Assert.Null(Items.Single(I => I.Filename == "d").HardlinkId);

            // Store the imported tree again: one inode, nlink 3, same content, still one copy.
            var Stored = Build(Fs);
            MaybeDump(Stored, "hardlink-stored.img");

            var Reader = new ApfsReader(Stored);
            Assert.Equal(Data, Reader.Read("/b.txt"));
            Assert.Equal(Data, Reader.Read("/d/c.txt"));

            var ReRoot = Reader.ReadDir("/");
            Assert.Equal(Find(ReRoot, "a.txt").InodeId, Find(ReRoot, "b.txt").InodeId);
            Assert.Equal(3u, Find(ReRoot, "b.txt").LinkCount);
            Assert.Equal(3u, Find(Reader.ReadDir("/d"), "c.txt").LinkCount);
            Assert.Equal(1, CountOccurrences(Stored, Marker(Data)));
        }

        [Fact]
        public void Apfs_FixtureHardLinksLoadStore()
        {
            var Image = LoadFixture("apfs-hardlink.img.gz");
            if (Image == null)
            {
                // Regeneration aid: set NYA_APFS_FIXTURE to NyaFsTests/Fixtures/apfs.
                MaybeWriteFixture(FixtureImage());
                return;
            }

            // Fixture: 2 MiB container written by this builder (a.txt/b.txt/d/c.txt share an
            // inode, d/n.txt is a plain neighbour) and checked with `apfsck -cuw` plus the
            // independent Python checker.
            var Reader = new ApfsReader(Image);
            Assert.True(Reader.IsComplete);

            var Root = Reader.ReadDir("/");
            var A = Find(Root, "a.txt");
            var B = Find(Root, "b.txt");
            var C = Find(Reader.ReadDir("/d"), "c.txt");
            var Neighbour = Find(Reader.ReadDir("/d"), "n.txt");

            Assert.NotNull(A.InodeId);
            Assert.Equal(A.InodeId, B.InodeId);
            Assert.Equal(A.InodeId, C.InodeId);
            Assert.Equal(3u, A.LinkCount);
            Assert.Equal(3u, B.LinkCount);
            Assert.Equal(3u, C.LinkCount);
            Assert.Equal(1u, Neighbour.LinkCount);
            Assert.NotEqual(A.InodeId, Neighbour.InodeId);
            Assert.Equal(Reader.Read("/a.txt"), Reader.Read("/b.txt"));
            Assert.Equal(Reader.Read("/a.txt"), Reader.Read("/d/c.txt"));

            // Load into the universal model: the three names form one link group.
            var Fs = new LinuxFilesystem();
            new BaseFsReader(FsType.Unknown, new ApfsReader(Image)).ReadToFs(Fs);

            var ItemA = Fs.Fs.Root.Items.Single(I => I.Filename == "a.txt");
            var ItemB = Fs.Fs.Root.Items.Single(I => I.Filename == "b.txt");
            var ItemC = ((FDir)Fs.Fs.Root.Items.Single(I => I.Filename == "d")).Items
                .Single(I => I.Filename == "d/c.txt");
            Assert.NotNull(ItemA.HardlinkId);
            Assert.Equal(ItemA.HardlinkId, ItemB.HardlinkId);
            Assert.Equal(ItemA.HardlinkId, ItemC.HardlinkId);
            Assert.Null(((FDir)Fs.Fs.Root.Items.Single(I => I.Filename == "d")).Items
                .Single(I => I.Filename == "d/n.txt").HardlinkId);

            // Store it back and verify the identities survive.
            var Stored = Build(Fs);
            MaybeDump(Stored, "hardlink-from-fixture.img");

            var ReReader = new ApfsReader(Stored);
            var ReRoot = ReReader.ReadDir("/");
            var ReA = Find(ReRoot, "a.txt");
            var ReB = Find(ReRoot, "b.txt");
            var ReC = Find(ReReader.ReadDir("/d"), "c.txt");

            Assert.Equal(ReA.InodeId, ReB.InodeId);
            Assert.Equal(ReA.InodeId, ReC.InodeId);
            Assert.Equal(3u, ReA.LinkCount);
            Assert.Equal(3u, ReB.LinkCount);
            Assert.Equal(3u, ReC.LinkCount);
            Assert.Equal(1u, Find(ReReader.ReadDir("/d"), "n.txt").LinkCount);
            Assert.Equal(Reader.Read("/a.txt"), ReReader.Read("/b.txt"));
            Assert.Equal("plain neighbour", Encoding.ASCII.GetString(ReReader.Read("/d/n.txt")));
            Assert.True(ReReader.IsComplete);
        }

        [Fact]
        public void Apfs_WriterRejectsDirectoryHardLink()
        {
            var Fs = new LinuxFilesystem { FsSize = ImageSize };
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Items.Add(new FDir("dir", 0, 0, 0x1ED) { HardlinkId = LinkId });

            var Builder = new ApfsFsBuilder(ImageSize, "HL");
            Assert.False(Builder.CheckFilesystem(Fs));

            var Plugin = new NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins
                .ApfsFilesystemPlugin();
            Assert.False(Plugin.CheckFilesystem(Fs));
        }

        [Fact]
        public void Apfs_HardLinkSupportsNestedFirstTarget()
        {
            var Data = UniquePayload();
            var Fs = new LinuxFilesystem { FsSize = ImageSize };
            Fs.Fs.Root.Mode = 0x1ED;

            // The nested name is written first, so the root-level name links across directories.
            var Dir = new FDir("d", 0, 0, 0x1ED);
            Dir.Items.Add(new FFile("d/c.txt", 0, 0, 0x1A4, Data) { HardlinkId = LinkId });
            Fs.Fs.Root.Items.Add(Dir);
            Fs.Fs.Root.Items.Add(new FFile("b.txt", 0, 0, 0x1A4, Data) { HardlinkId = LinkId });

            var Reader = new ApfsReader(Build(Fs));
            Assert.Equal(Data, Reader.Read("/b.txt"));
            Assert.Equal(Data, Reader.Read("/d/c.txt"));

            var B = Find(Reader.ReadDir("/"), "b.txt");
            var C = Find(Reader.ReadDir("/d"), "c.txt");
            Assert.NotNull(B.InodeId);
            Assert.Equal(B.InodeId, C.InodeId);
            Assert.Equal(2u, B.LinkCount);
            Assert.Equal(2u, C.LinkCount);
        }

        [Fact]
        public void Apfs_HardLinkSharesSymlinkAndDeviceInodes()
        {
            var Fs = new LinuxFilesystem { FsSize = ImageSize };
            Fs.Fs.Root.Mode = 0x1ED;

            Fs.Fs.Root.Items.Add(new FLink("s", 0, 0, 0x1FF, "target") { HardlinkId = LinkId });
            Fs.Fs.Root.Items.Add(new FLink("s2", 0, 0, 0x1FF, "target") { HardlinkId = LinkId });

            var Char = new NyaFs.Filesystem.Universal.Items.Char("c", 0, 0, 0x1B6)
            {
                Major = 1,
                Minor = 3,
                HardlinkId = LinkId + 1
            };
            Fs.Fs.Root.Items.Add(Char);
            Fs.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.Char("c2", 0, 0, 0x1B6)
            {
                Major = 1,
                Minor = 3,
                HardlinkId = LinkId + 1
            });

            var Image = Build(Fs);
            MaybeDump(Image, "hardlink-types.img");

            var Reader = new ApfsReader(Image);
            var Root = Reader.ReadDir("/");

            Assert.Equal("target", Reader.ReadLink("/s2"));
            foreach (var Pair in new[] { ("s", "s2"), ("c", "c2") })
            {
                var First = Find(Root, Pair.Item1);
                var Second = Find(Root, Pair.Item2);
                Assert.Equal(First.InodeId, Second.InodeId);
                Assert.Equal(2u, Second.LinkCount);
                Assert.Equal(First.NodeType, Second.NodeType);
            }

            var Device = Reader.ReadDevice("/c2");
            Assert.NotNull(Device);
            Assert.Equal(1u, Device.Major);
            Assert.Equal(3u, Device.Minor);
        }

        [Fact]
        public void Apfs_HardLinkRejectsInvalidCalls()
        {
            var Builder = new ApfsFsBuilder(ImageSize, "HL");
            Builder.Directory("/", 0, 0, 0x1ED);
            Builder.Directory("/d", 0, 0, 0x1ED);
            Builder.File("/a.txt", Encoding.ASCII.GetBytes("x"), 0, 0, 0x1A4);

            Assert.Throws<ArgumentException>(() => Builder.HardLink("b.txt", "missing.txt", 0, 0, 0x1A4));
            Assert.Throws<ArgumentException>(() => Builder.HardLink("x", "d", 0, 0, 0x1ED));

            Builder.HardLink("b.txt", "a.txt", 0, 0, 0x1A4);
            Assert.Throws<ArgumentException>(() => Builder.HardLink("b.txt", "a.txt", 0, 0, 0x1A4));

            var Plugin = new NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins
                .ApfsFilesystemPlugin();
            var Fs = new LinuxFilesystem();
            new BaseFsReader(FsType.Unknown, new ApfsReader(Builder.GetFilesystemImage())).ReadToFs(Fs);
            Assert.True(Plugin.CheckFilesystem(Fs));
        }

        [Fact]
        public void Apfs_HardLinkSurvivesPluginStorePipeline()
        {
            var Data = UniquePayload();
            var Fs = new LinuxFilesystem { FsSize = ImageSize };
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Items.Add(new FFile("a.txt", 0, 0, 0x1A4, Data) { HardlinkId = LinkId });
            Fs.Fs.Root.Items.Add(new FFile("b.txt", 0, 0, 0x1A4, Data) { HardlinkId = LinkId });

            var Plugin = new NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins
                .ApfsFilesystemPlugin();
            Assert.True(Plugin.CheckFilesystem(Fs));

            var Writer = Plugin.GetFilesystemWriter(Fs);
            using (var Output = new MemoryStream())
            {
                Assert.True(Writer.WriteFsTo(Output, Fs));
                var Image = Output.ToArray();
                Assert.Equal(1, CountOccurrences(Image, Marker(Data)));

                var Reader = new ApfsReader(Image);
                var Root = Reader.ReadDir("/");
                Assert.Equal(Find(Root, "a.txt").InodeId, Find(Root, "b.txt").InodeId);
                Assert.Equal(2u, Find(Root, "b.txt").LinkCount);
                Assert.Equal(Data, Reader.Read("/b.txt"));
            }
        }

        [Fact]
        public void Apfs_SplitVolumesHardLinks()
        {
            var Data = UniquePayload();
            var Fs = new LinuxFilesystem { FsSize = 8L << 20 };
            Fs.Fs.Root.Mode = 0x1ED;

            var V1 = new FDir("Vol0", 0, 0, 0x1ED);
            V1.Items.Add(new FFile("Vol0/a.bin", 0, 0, 0x1A4, Data) { HardlinkId = LinkId });
            V1.Items.Add(new FFile("Vol0/b.bin", 0, 0, 0x1A4, Data) { HardlinkId = LinkId });
            Fs.Fs.Root.Items.Add(V1);

            var Builder = new ApfsFsBuilder(Fs.FsSize, "", 0, true);
            BaseFsWriter.Populate(Builder, Fs);
            var Image = Builder.GetFilesystemImage();
            MaybeDump(Image, "hardlink-split.img");

            var Reader = new ApfsReader(Image);
            Assert.Equal(1, Reader.VolumeCount);
            Assert.Equal("Vol0", Reader.VolumeName);

            // A container with a single volume is exposed directly at the root.
            var Root = Reader.ReadDir("/");
            var A = Find(Root, "a.bin");
            var B = Find(Root, "b.bin");
            Assert.NotNull(A.InodeId);
            Assert.Equal(A.InodeId, B.InodeId);
            Assert.Equal(2u, B.LinkCount);
            Assert.Equal(Data, Reader.Read("/b.bin"));
        }

        [Fact]
        public void Apfs_MultiVolumeInodeIdsAreQualified()
        {
            // Every volume numbers its own inodes from 16, so two volumes otherwise report the
            // same identity for unrelated files and the universal model would merge them.
            var Fs = new LinuxFilesystem { FsSize = 8L << 20 };
            Fs.Fs.Root.Mode = 0x1ED;

            var VolA = new FDir("VolA", 0, 0, 0x1ED);
            VolA.Items.Add(new FFile("VolA/a.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("volume a")));
            Fs.Fs.Root.Items.Add(VolA);

            var VolB = new FDir("VolB", 0, 0, 0x1ED);
            VolB.Items.Add(new FFile("VolB/a.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("volume b")));
            Fs.Fs.Root.Items.Add(VolB);

            var Builder = new ApfsFsBuilder(Fs.FsSize, "", 0, true);
            BaseFsWriter.Populate(Builder, Fs);
            var Image = Builder.GetFilesystemImage();
            MaybeDump(Image, "hardlink-multivol.img");

            var Reader = new ApfsReader(Image);
            Assert.Equal(2, Reader.VolumeCount);
            var A = Find(Reader.ReadDir("/VolA"), "a.txt");
            var B = Find(Reader.ReadDir("/VolB"), "a.txt");

            Assert.NotNull(A.InodeId);
            Assert.NotNull(B.InodeId);
            Assert.NotEqual(A.InodeId, B.InodeId);
            Assert.Equal(1u, A.LinkCount);
            Assert.Equal(1u, B.LinkCount);

            // The universal model must see two independent files, not one hard link group.
            var Loaded = new LinuxFilesystem();
            new BaseFsReader(FsType.Unknown, new ApfsReader(Image)).ReadToFs(Loaded);
            var ItemA = ((FDir)Loaded.Fs.Root.Items.Single(I => I.Filename == "VolA")).Items
                .Single(I => I.Filename == "VolA/a.txt");
            var ItemB = ((FDir)Loaded.Fs.Root.Items.Single(I => I.Filename == "VolB")).Items
                .Single(I => I.Filename == "VolB/a.txt");
            Assert.Null(ItemA.HardlinkId);
            Assert.Null(ItemB.HardlinkId);
            Assert.Equal("volume a", Encoding.ASCII.GetString(
                (ItemA as FFile).Content));
            Assert.Equal("volume b", Encoding.ASCII.GetString(
                (ItemB as FFile).Content));
        }

        private static byte[] LoadFixture(string Name)
        {
            var PathName = Path.Combine(AppContext.BaseDirectory, "Fixtures", "apfs", Name);
            if (!File.Exists(PathName))
                return null;

            using var Stream = File.OpenRead(PathName);
            using var Gzip = new GZipStream(Stream, CompressionMode.Decompress);
            using var Output = new MemoryStream();
            Gzip.CopyTo(Output);
            return Output.ToArray();
        }

        /// <summary>The fixture tree: three names of one inode plus a plain neighbour.</summary>
        private static LinuxFilesystem FixtureTree()
        {
            var Data = UniquePayload();
            var Fs = new LinuxFilesystem { FsSize = 2L << 20 };
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Items.Add(new FFile("a.txt", 0, 0, 0x1A4, Data) { HardlinkId = LinkId });
            Fs.Fs.Root.Items.Add(new FFile("b.txt", 0, 0, 0x1A4, Data) { HardlinkId = LinkId });

            var Dir = new FDir("d", 0, 0, 0x1ED);
            Dir.Items.Add(new FFile("d/c.txt", 0, 0, 0x1A4, Data) { HardlinkId = LinkId });
            Dir.Items.Add(new FFile("d/n.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("plain neighbour")));
            Fs.Fs.Root.Items.Add(Dir);

            return Fs;
        }

        private static byte[] FixtureImage() => Build(FixtureTree());

        private static void MaybeWriteFixture(byte[] Image)
        {
            var Dir = Environment.GetEnvironmentVariable("NYA_APFS_FIXTURE");
            if (string.IsNullOrEmpty(Dir))
                return;

            Directory.CreateDirectory(Dir);
            using var Stream = File.Create(Path.Combine(Dir, "apfs-hardlink.img.gz"));
            using var Gzip = new GZipStream(Stream, CompressionLevel.Optimal);
            Gzip.Write(Image, 0, Image.Length);
        }

        private static byte[] Marker(byte[] Data) => Data.Skip(5000).Take(32).ToArray();

        private static int CountOccurrences(byte[] Haystack, byte[] Needle)
        {
            int Count = 0;
            int Position = 0;
            var Span = new ReadOnlySpan<byte>(Haystack);
            var Pattern = new ReadOnlySpan<byte>(Needle);
            while (Position <= Haystack.Length - Needle.Length)
            {
                int Found = Span.Slice(Position).IndexOf(Pattern);
                if (Found < 0)
                    break;
                Count++;
                Position += Found + 1;
            }

            return Count;
        }
    }
}
