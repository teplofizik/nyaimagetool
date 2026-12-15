using NyaFs.Filesystem.Ntfs;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Types;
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
    /// NTFS hard links: one MFT record with several FILE_NAME attributes, one $I30 entry per
    /// parent directory and a single DATA attribute/runlist. The record number is the inode and
    /// the number of visible FILE_NAME attributes is the link count.
    /// </summary>
    public class NtfsHardlinkTests
    {
        private const ulong LinkId = 0x51;
        private const long ImageSize = 16L << 20;

        private static byte[] Content() =>
            Enumerable.Range(0, 3000).Select(I => (byte)((I * 37 + 13) & 0xFF)).ToArray();

        /// <summary>Deterministic non-periodic payload (for "stored once" scans).</summary>
        private static byte[] UniquePayload(int Length = 20000)
        {
            var Res = new byte[Length];
            uint State = 0x9E3779B9;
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
                Fs.FsSize = ImageSize;

            var Writer = new NtfsWriter(Fs.FsSize, "NYAHL");
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            return Writer.RawStream;
        }

        private static FilesystemEntry Find(FilesystemEntry[] Entries, string Name) =>
            Entries.Single(E => (E.ShortName == Name) || (E.ShortName == "/" + Name));

        /// <summary>a.txt + b.txt share an MFT record; d/c.txt is a third name of the same record.</summary>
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
            var PathName = Path.Combine(AppContext.BaseDirectory, "Fixtures", Name + ".img.gz");
            if (!File.Exists(PathName))
                return null;

            using var Stream = System.IO.File.OpenRead(PathName);
            using var Gzip = new GZipStream(Stream, CompressionMode.Decompress);
            using var Output = new MemoryStream();
            Gzip.CopyTo(Output);
            return Output.ToArray();
        }

        [Fact]
        public void Ntfs_WriterCreatesHardLinks()
        {
            var Data = Content();
            var Reader = new NtfsReader(Build(Tree(Data)));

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

            // A plain neighbour keeps its own record and a single link.
            var Neighbour = Find(Reader.ReadDir("/d"), "n.txt");
            Assert.NotEqual(A.InodeId, Neighbour.InodeId);
            Assert.Equal(1u, Neighbour.LinkCount);
            Assert.NotEqual(A.InodeId, Find(Root, "d").InodeId);
        }

        [Fact]
        public void Ntfs_HardLinkDataIsStoredOnce()
        {
            var Data = UniquePayload();
            var Marker = Data.Skip(5000).Take(32).ToArray();

            var Single = Build(Tree(Data, WithNestedLink: false, WithSecondLink: false));
            var Linked = Build(Tree(Data, WithNestedLink: false));

            // The second name reuses the record: the payload is written exactly once. A control
            // image with two independent records shows the marker twice.
            Assert.Equal(1, CountOccurrences(Single, Marker));
            Assert.Equal(1, CountOccurrences(Linked, Marker));

            var Fs = new LinuxFilesystem { FsSize = ImageSize };
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Items.Add(new FFile("a.txt", 0, 0, 0x1A4, Data));
            Fs.Fs.Root.Items.Add(new FFile("c.txt", 0, 0, 0x1A4, Data));
            Assert.Equal(2, CountOccurrences(Build(Fs), Marker));
        }

        [Fact]
        public void Ntfs_HardLinkSharesMetadataOfFirstInode()
        {
            var Created = new DateTime(2021, 2, 3, 4, 5, 6, DateTimeKind.Utc);
            var Modified = new DateTime(2021, 6, 7, 8, 9, 10, DateTimeKind.Utc);

            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Mode = 0x1ED;

            Fs.Fs.Root.Items.Add(new FFile("a.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("payload"))
            {
                HardlinkId = LinkId,
                Created = Created,
                Modified = Modified
            });

            // The second name carries its own (ignored) metadata: it belongs to the shared record.
            Fs.Fs.Root.Items.Add(new FFile("b.txt", 0, 0, 0x1FF, Encoding.ASCII.GetBytes("payload"))
            {
                HardlinkId = LinkId,
                Created = new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                Modified = new DateTime(2002, 2, 2, 0, 0, 0, DateTimeKind.Utc)
            });

            var Reader = new NtfsReader(Build(Fs));
            var Root = Reader.ReadDir("/");
            var A = Find(Root, "a.txt");
            var B = Find(Root, "b.txt");

            Assert.Equal(A.InodeId, B.InodeId);
            Assert.Equal(2u, B.LinkCount);
            Assert.Equal(Created, A.Created);
            Assert.Equal(Modified, B.Modified);
            Assert.Equal(Modified, B.Modified);
            Assert.Equal(0x1A4u, B.HexMode);
            Assert.Equal("payload", Encoding.ASCII.GetString(Reader.Read("/b.txt")));
        }

        [Fact]
        public void Ntfs_BuildLoadStoreRoundTrip()
        {
            var Data = UniquePayload(5000);
            var Marker = Data.Skip(1000).Take(32).ToArray();
            var Image = Build(Tree(Data));

            var Fs = new LinuxFilesystem();
            new BaseFsReader(FsType.Unknown, new NtfsReader(Image)).ReadToFs(Fs);

            var Items = Fs.Fs.Root.Items;
            var ItemA = Items.Single(I => I.Filename == "a.txt");
            var ItemB = Items.Single(I => I.Filename == "b.txt");
            var ItemNested = ((FDir)Items.Single(I => I.Filename == "d")).Items
                .Single(I => I.Filename == "d/c.txt");
            Assert.NotNull(ItemA.HardlinkId);
            Assert.Equal(ItemA.HardlinkId, ItemB.HardlinkId);
            Assert.Equal(ItemA.HardlinkId, ItemNested.HardlinkId);
            Assert.Null(Items.Single(I => I.Filename == "d").HardlinkId);
            Assert.Null(((FDir)Items.Single(I => I.Filename == "d")).Items
                .Single(I => I.Filename == "d/n.txt").HardlinkId);

            // Store the imported tree again: one record, link count 3, still a single copy.
            var Stored = Build(Fs);
            var Reader = new NtfsReader(Stored);
            Assert.Equal(Data, Reader.Read("/b.txt"));
            Assert.Equal(Data, Reader.Read("/d/c.txt"));

            var ReRoot = Reader.ReadDir("/");
            Assert.Equal(Find(ReRoot, "a.txt").InodeId, Find(ReRoot, "b.txt").InodeId);
            Assert.Equal(3u, Find(ReRoot, "b.txt").LinkCount);
            Assert.Equal(3u, Find(Reader.ReadDir("/d"), "c.txt").LinkCount);
            Assert.Equal(1u, Find(Reader.ReadDir("/d"), "n.txt").LinkCount);
            Assert.Equal(1, CountOccurrences(Stored, Marker));
        }

        [Fact]
        public void Ntfs_HardLinkSupportsNestedFirstTarget()
        {
            var Data = Content();
            var Fs = new LinuxFilesystem { FsSize = ImageSize };
            Fs.Fs.Root.Mode = 0x1ED;

            // The nested name is written first, so the root-level name links across directories.
            var Dir = new FDir("d", 0, 0, 0x1ED);
            Dir.Items.Add(new FFile("d/c.txt", 0, 0, 0x1A4, Data) { HardlinkId = LinkId });
            Fs.Fs.Root.Items.Add(Dir);
            Fs.Fs.Root.Items.Add(new FFile("b.txt", 0, 0, 0x1A4, Data) { HardlinkId = LinkId });

            var Reader = new NtfsReader(Build(Fs));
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
        public void Ntfs_HardLinkInLargeDirectory()
        {
            var Data = Content();
            var Fs = new LinuxFilesystem { FsSize = 32L << 20 };
            Fs.Fs.Root.Mode = 0x1ED;

            // 301 entries force a multi-block $I30 index; the shared name is one of them.
            var Many = new FDir("many", 0, 0, 0x1ED);
            for (int I = 0; I < 300; I++)
                Many.Items.Add(new FFile("many/f" + I.ToString("D4") + ".txt", 0, 0, 0x1A4,
                    Encoding.ASCII.GetBytes("value " + I)));
            Many.Items.Add(new FFile("many/shared.bin", 0, 0, 0x1A4, Data) { HardlinkId = LinkId });
            Fs.Fs.Root.Items.Add(Many);
            Fs.Fs.Root.Items.Add(new FFile("root-shared.bin", 0, 0, 0x1A4, Data)
            {
                HardlinkId = LinkId
            });

            var Nested = new FDir("sub", 0, 0, 0x1ED);
            Nested.Items.Add(new FFile("sub/nested-shared.bin", 0, 0, 0x1A4, Data)
            {
                HardlinkId = LinkId
            });
            Fs.Fs.Root.Items.Add(Nested);

            var Reader = new NtfsReader(Build(Fs));
            Assert.Equal(301, Reader.ReadDir("/many").Length);

            var InMany = Find(Reader.ReadDir("/many"), "shared.bin");
            var InRoot = Find(Reader.ReadDir("/"), "root-shared.bin");
            var InNested = Find(Reader.ReadDir("/sub"), "nested-shared.bin");

            Assert.NotNull(InMany.InodeId);
            Assert.Equal(InMany.InodeId, InRoot.InodeId);
            Assert.Equal(InMany.InodeId, InNested.InodeId);
            Assert.Equal(3u, InMany.LinkCount);
            Assert.Equal(3u, InRoot.LinkCount);
            Assert.Equal(3u, InNested.LinkCount);
            Assert.Equal(Data, Reader.Read("/root-shared.bin"));
            Assert.Equal(Data, Reader.Read("/sub/nested-shared.bin"));
            Assert.Equal("value 150",
                Encoding.ASCII.GetString(Reader.Read("/many/f0150.txt")));
        }

        [Fact]
        public void Ntfs_WriterRejectsInvalidHardLinks()
        {
            // NTFS has no directory hard links.
            var Directory = new LinuxFilesystem { FsSize = ImageSize };
            Directory.Fs.Root.Items.Add(new FDir("dir", 0, 0, 0x1ED) { HardlinkId = LinkId });
            var Writer = new NtfsWriter(ImageSize, "HL");
            Assert.False(Writer.CheckFilesystem(Directory));
            Assert.Throws<InvalidOperationException>(() => Writer.WriteFs(Directory));

            var Plugin = new NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins.NtfsFilesystemPlugin();
            Assert.False(Plugin.CheckFilesystem(Directory));

            // A name that is not a regular file cannot share the record of the first name.
            var CrossFormat = new LinuxFilesystem { FsSize = ImageSize };
            CrossFormat.Fs.Root.Items.Add(new FFile("a.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("payload")) { HardlinkId = LinkId });
            CrossFormat.Fs.Root.Items.Add(new FilesystemItem(
                FilesystemItemType.HardLink, "b.txt", 0, 0, 0x1A4)
            { HardlinkId = LinkId });
            Assert.False(new NtfsWriter(ImageSize, "HL").CheckFilesystem(CrossFormat));

            // Duplicate names in one directory stay rejected.
            var Duplicate = new LinuxFilesystem { FsSize = ImageSize };
            Duplicate.Fs.Root.Items.Add(new FFile("a.txt", 0, 0, 0x1A4, Array.Empty<byte>()));
            Duplicate.Fs.Root.Items.Add(new FFile("a.txt", 0, 0, 0x1A4, Array.Empty<byte>()));
            Assert.False(new NtfsWriter(ImageSize, "HL").CheckFilesystem(Duplicate));
        }

        [Fact]
        public void Ntfs_RealImageHardLinks()
        {
            var Image = LoadFixture("ntfs_hardlink");
            if (Image == null)
                return;

            // Fixture: mkntfs 16 MiB, ntfs-3g mount, then a.txt, `ln a.txt b.txt`,
            // `ln a.txt d/c.txt` and a second pair with long (non-8.3) names.
            var Reader = new NtfsReader(Image);
            var Root = Reader.ReadDir("/");
            var A = Find(Root, "a.txt");
            var B = Find(Root, "b.txt");
            var C = Find(Reader.ReadDir("/d"), "c.txt");
            var Neighbour = Find(Reader.ReadDir("/d"), "n.txt");
            var LongSource = Find(Root, "long name source.txt");
            var LongLink = Find(Reader.ReadDir("/d"), "linked long name.txt");

            Assert.NotNull(A.InodeId);
            Assert.Equal(A.InodeId, B.InodeId);
            Assert.Equal(A.InodeId, C.InodeId);
            Assert.Equal(3u, A.LinkCount);
            Assert.Equal(3u, B.LinkCount);
            Assert.Equal(3u, C.LinkCount);
            Assert.Equal(1u, Neighbour.LinkCount);
            Assert.NotEqual(A.InodeId, Neighbour.InodeId);

            Assert.Equal(LongSource.InodeId, LongLink.InodeId);
            Assert.Equal(2u, LongLink.LinkCount);

            Assert.Equal(Reader.Read("/a.txt"), Reader.Read("/b.txt"));
            Assert.Equal(Reader.Read("/a.txt"), Reader.Read("/d/c.txt"));
            Assert.Equal("shared hardlink payload", Encoding.ASCII.GetString(Reader.Read("/b.txt")));

            // Load into the universal model: the three names form one link group.
            var Fs = new LinuxFilesystem();
            new BaseFsReader(FsType.Unknown, new NtfsReader(Image)).ReadToFs(Fs);

            var ItemA = Fs.Fs.Root.Items.Single(I => I.Filename == "a.txt");
            var ItemB = Fs.Fs.Root.Items.Single(I => I.Filename == "b.txt");
            var ItemC = ((FDir)Fs.Fs.Root.Items.Single(I => I.Filename == "d")).Items
                .Single(I => I.Filename == "d/c.txt");
            Assert.NotNull(ItemA.HardlinkId);
            Assert.Equal(ItemA.HardlinkId, ItemB.HardlinkId);
            Assert.Equal(ItemA.HardlinkId, ItemC.HardlinkId);
            Assert.Null(((FDir)Fs.Fs.Root.Items.Single(I => I.Filename == "d")).Items
                .Single(I => I.Filename == "d/n.txt").HardlinkId);

            // Store it back and verify the identities survive (one record, link count 3).
            var Stored = Build(Fs);
            var ReReader = new NtfsReader(Stored);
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
            Assert.Equal("shared hardlink payload",
                Encoding.ASCII.GetString(ReReader.Read("/d/c.txt")));
            Assert.Equal("plain neighbour",
                Encoding.ASCII.GetString(ReReader.Read("/d/n.txt")));
            Assert.Equal(2u, Find(ReReader.ReadDir("/d"), "linked long name.txt").LinkCount);
        }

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
