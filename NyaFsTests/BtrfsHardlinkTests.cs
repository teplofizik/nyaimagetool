using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Types;
using NyaFsBtrfs;
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Xunit;
using FDir = NyaFs.Filesystem.Universal.Items.Dir;
using FFile = NyaFs.Filesystem.Universal.Items.File;

namespace NyaFsTests
{
    /// <summary>
    /// Btrfs hard links: one INODE_ITEM for all names (nlink = number of directory entries),
    /// one DIR_ITEM/DIR_INDEX per parent, one INODE_REF per parent (several names in the same
    /// directory share the item value) and a single set of EXTENT_DATA items.
    /// </summary>
    public class BtrfsHardlinkTests
    {
        private const ulong LinkId = 0x2A;
        private const long ImageSize = 16L << 20;

        private static byte[] Content() =>
            Enumerable.Range(0, 30000).Select(I => (byte)((I * 31 + 7) & 0xFF)).ToArray();

        /// <summary>Deterministic non-periodic payload (for "stored once" scans).</summary>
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

        private static byte[] Build(LinuxFilesystem Fs)
        {
            if (Fs.FsSize <= 0)
                Fs.FsSize = Math.Max(ImageSize, BtrfsWriter.ImageSize(Fs));

            var Writer = new BtrfsWriter(Fs.FsSize, "NYAHL", 4096);
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            return Writer.RawStream;
        }

        private static FilesystemEntry Find(FilesystemEntry[] Entries, string Name) =>
            Entries.Single(E => (E.ShortName == Name) || (E.ShortName == "/" + Name));

        /// <summary>a.txt + b.txt share an inode; d/c.txt is a third name of the same inode.</summary>
        private static LinuxFilesystem Tree(byte[] Data = null, bool WithNestedLink = true,
            bool WithSecondLink = true)
        {
            Data = Data ?? Content();

            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Items.Add(new FFile("a.txt", 0, 0, 0x1A4, Data) { HardlinkId = LinkId });
            if (WithSecondLink)
                Fs.Fs.Root.Items.Add(new FFile("b.txt", 0, 0, 0x1A4, Data) { HardlinkId = LinkId });

            var Dir = new FDir("d", 0, 0, 0x1ED);
            Dir.Items.Add(new FFile("d/n.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("plain")));
            if (WithNestedLink)
                Dir.Items.Add(new FFile("d/c.txt", 0, 0, 0x1A4, Data) { HardlinkId = LinkId });
            Fs.Fs.Root.Items.Add(Dir);

            return Fs;
        }

        private static byte[] LoadFixture(string Name)
        {
            var PathName = Path.Combine(AppContext.BaseDirectory, "Fixtures", "btrfs",
                Name + ".img.gz");
            if (!File.Exists(PathName))
                return null;

            using var Stream = System.IO.File.OpenRead(PathName);
            using var Gzip = new GZipStream(Stream, CompressionMode.Decompress);
            using var Output = new MemoryStream();
            Gzip.CopyTo(Output);
            return Output.ToArray();
        }

        [Fact]
        public void Btrfs_WriterCreatesHardLinks()
        {
            var Data = Content();
            var Reader = new BtrfsReader(Build(Tree(Data)));

            Assert.Equal(Data, Reader.Read("/a.txt"));
            Assert.Equal(Data, Reader.Read("/b.txt"));
            Assert.Equal(Data, Reader.Read("/d/c.txt"));
            Assert.Equal("plain", Encoding.ASCII.GetString(Reader.Read("/d/n.txt")));

            var Root = Reader.ReadDir("/");
            var A = Find(Root, "a.txt");
            var B = Find(Root, "b.txt");
            var Nested = Find(Reader.ReadDir("/d"), "c.txt");

            Assert.NotNull(A.InodeId);
            Assert.Equal(A.InodeId, B.InodeId);
            Assert.Equal(A.InodeId, Nested.InodeId);
            Assert.Equal(3u, A.LinkCount);
            Assert.Equal(3u, B.LinkCount);
            Assert.Equal(3u, Nested.LinkCount);

            // A plain neighbour keeps its own inode and a single link.
            Assert.NotEqual(A.InodeId, Find(Root, "d").InodeId);
            Assert.NotEqual(A.InodeId, Find(Reader.ReadDir("/d"), "n.txt").InodeId);
            Assert.Equal(1u, Find(Reader.ReadDir("/d"), "n.txt").LinkCount);
        }

        [Fact]
        public void Btrfs_HardLinkDataIsStoredOnce()
        {
            var Data = UniquePayload();
            var Single = Build(Tree(Data, WithNestedLink: false, WithSecondLink: false));
            var Linked = Build(Tree(Data, WithNestedLink: false));

            // The second name reuses the inode: the payload is written exactly once. A control
            // image with two independent inodes shows the marker twice, so the check is sensitive.
            Assert.Equal(1, CountOccurrences(Single, Marker(Data)));
            Assert.Equal(1, CountOccurrences(Linked, Marker(Data)));

            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Items.Add(new FFile("a.txt", 0, 0, 0x1A4, Data));
            Fs.Fs.Root.Items.Add(new FFile("c.txt", 0, 0, 0x1A4, Data));
            Assert.Equal(2, CountOccurrences(Build(Fs), Marker(Data)));
        }

        [Fact]
        public void Btrfs_HardLinkSharesMetadataOfFirstInode()
        {
            var Created = new DateTime(2021, 2, 3, 4, 5, 6, DateTimeKind.Utc);
            var Modified = new DateTime(2021, 6, 7, 8, 9, 10, DateTimeKind.Utc);

            var Fs = new LinuxFilesystem();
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

            var Reader = new BtrfsReader(Build(Fs));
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
        public void Btrfs_BuildLoadStoreRoundTrip()
        {
            var Data = UniquePayload();
            var Image = Build(Tree(Data));

            var Fs = new LinuxFilesystem();
            new BaseFsReader(FsType.Unknown, new BtrfsReader(Image)).ReadToFs(Fs);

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
            var Reader = new BtrfsReader(Stored);
            Assert.Equal(Data, Reader.Read("/b.txt"));
            Assert.Equal(Data, Reader.Read("/d/c.txt"));

            var ReRoot = Reader.ReadDir("/");
            Assert.Equal(Find(ReRoot, "a.txt").InodeId, Find(ReRoot, "b.txt").InodeId);
            Assert.Equal(3u, Find(ReRoot, "b.txt").LinkCount);
            Assert.Equal(3u, Find(Reader.ReadDir("/d"), "c.txt").LinkCount);
            Assert.Equal(1, CountOccurrences(Stored, Marker(Data)));
        }

        [Fact]
        public void Btrfs_RealFixtureHardLinks()
        {
            var Image = LoadFixture("btrfs-hardlink");
            if (Image == null)
                return;

            // Fixture: mkfs.btrfs 128 MiB (nodesize 4096), then a.txt, `ln a.txt b.txt`,
            // `ln a.txt d/c.txt`, d/n.txt; checked with `btrfs check --readonly`.
            var Reader = new BtrfsReader(Image);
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
            new BaseFsReader(FsType.Unknown, new BtrfsReader(Image)).ReadToFs(Fs);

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
            var ReReader = new BtrfsReader(Stored);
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
        public void Btrfs_WriterRejectsDirectoryHardLink()
        {
            var Fs = new LinuxFilesystem { FsSize = ImageSize };
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Items.Add(new FDir("dir", 0, 0, 0x1ED) { HardlinkId = LinkId });

            var Writer = new BtrfsWriter(ImageSize, "HL", 4096);
            Assert.False(Writer.CheckFilesystem(Fs));
            Assert.Throws<InvalidOperationException>(() => Writer.WriteFs(Fs));

            var Plugin = new BtrfsFilesystemPlugin();
            Assert.False(Plugin.CheckFilesystem(Fs));
        }

        [Fact]
        public void Btrfs_HardLinkSupportsNestedFirstTarget()
        {
            var Data = Content();
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Mode = 0x1ED;

            // The nested name is written first, so the root-level name links across directories.
            var Dir = new FDir("d", 0, 0, 0x1ED);
            Dir.Items.Add(new FFile("d/c.txt", 0, 0, 0x1A4, Data) { HardlinkId = LinkId });
            Fs.Fs.Root.Items.Add(Dir);
            Fs.Fs.Root.Items.Add(new FFile("b.txt", 0, 0, 0x1A4, Data) { HardlinkId = LinkId });

            var Reader = new BtrfsReader(Build(Fs));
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
        public void Btrfs_HardLinkSharesSymlinkAndDeviceInodes()
        {
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.SymLink("s", 0, 0, 0x1FF,
                "target") { HardlinkId = LinkId });
            Fs.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.SymLink("s2", 0, 0, 0x1FF,
                "target") { HardlinkId = LinkId });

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
            Fs.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.Fifo("p", 0, 0, 0x1A4)
            {
                HardlinkId = LinkId + 2
            });
            Fs.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.Fifo("p2", 0, 0, 0x1A4)
            {
                HardlinkId = LinkId + 2
            });
            Fs.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.Socket("k", 0, 0, 0x1A0)
            {
                HardlinkId = LinkId + 3
            });
            Fs.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.Socket("k2", 0, 0, 0x1A0)
            {
                HardlinkId = LinkId + 3
            });

            var Reader = new BtrfsReader(Build(Fs));
            var Root = Reader.ReadDir("/");

            Assert.Equal("target", Reader.ReadLink("/s2"));
            foreach (var Pair in new[] { ("s", "s2"), ("c", "c2"), ("p", "p2"), ("k", "k2") })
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
