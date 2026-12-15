using NyaFs.Filesystem.Ext2;
using NyaFs.Filesystem.Gfs2;
using NyaFs.Filesystem.Jfs;
using NyaFs.Filesystem.Ocfs2;
using NyaFs.Filesystem.Reiserfs;
using NyaFs.Filesystem.Ufs;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.Filesystem.Xfs;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Elements.Fs.Writer;
using System;
using System.Collections.Generic;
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
    /// Hard link identity: readers report the on-disk inode and link count, the universal model
    /// groups the names through <see cref="FilesystemItem.HardlinkId"/>, and builders that
    /// implement <see cref="IFilesystemHardlinkBuilder"/> add one directory entry per extra name
    /// instead of writing the content again.
    /// </summary>
    public class HardlinkTests
    {
        private const ulong LinkId = 0x2A;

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

        private static byte[] Build(IFilesystemBuilder Builder, LinuxFilesystem Fs)
        {
            BaseFsWriter.Populate(Builder, Fs);
            return Builder.GetFilesystemImage();
        }

        private static FilesystemEntry Find(FilesystemEntry[] Entries, string Name) =>
            Entries.Single(E => (E.ShortName == Name) ||
                                (E.ShortName == "/" + Name) ||
                                (E.ShortName == "\\" + Name));

        /// <summary>a.txt + b.txt share an inode; d/c.txt is a third name of the same inode.</summary>
        private static LinuxFilesystem Tree(byte[] Data = null, bool WithNestedLink = true, bool WithSecondLink = true)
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

        private static uint Le32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));

        /// <summary>ext2/3/4 superblock field s_free_blocks_count_lo.</summary>
        private static uint FreeBlocks(byte[] Image) => Le32(Image, 0x40C);

        private static byte[] ReadGzipFixture(string Name)
        {
            var Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "ext", Name);
            if (!File.Exists(Path))
                return null;

            using (var Stream = File.OpenRead(Path))
            using (var Gzip = new GZipStream(Stream, CompressionMode.Decompress))
            using (var Output = new MemoryStream())
            {
                Gzip.CopyTo(Output);
                return Output.ToArray();
            }
        }

        [Theory]
        [InlineData("ext2")]
        [InlineData("ext3")]
        [InlineData("ext4")]
        public void Ext_WriterCreatesHardLinks(string Format)
        {
            var Data = Content();
            var Image = Build(NewExtBuilder(Format), Tree(Data));

            var Reader = NewExtReader(Format, Image);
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
            Assert.Equal(1u, Find(Reader.ReadDir("/d"), "n.txt").LinkCount);
        }

        [Fact]
        public void Ext_WriterDoesNotDuplicateHardLinkContent()
        {
            var Data = Content();
            var Single = Build(new Ext4FsBuilder(8u << 20), Tree(Data, WithNestedLink: false, WithSecondLink: false));
            var Linked = Build(new Ext4FsBuilder(8u << 20), Tree(Data, WithNestedLink: false));

            // Identical trees except for the extra "b.txt" entry, which lives in the already
            // allocated root directory block and shares the inode: no data block may be
            // allocated a second time.
            Assert.Equal(FreeBlocks(Single), FreeBlocks(Linked));
        }

        [Fact]
        public void Ext_HardLinkSharesXattrsAndTimestampsOfFirstInode()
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
            var B = new FFile("b.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("payload"))
            {
                HardlinkId = LinkId,
                Created = new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                Modified = new DateTime(2002, 2, 2, 0, 0, 0, DateTimeKind.Utc)
            };
            B.Xattrs["user.other"] = Encoding.ASCII.GetBytes("dropped");
            Fs.Fs.Root.Items.Add(B);

            var Reader = new Ext4FsReader(Build(new Ext4FsBuilder(8u << 20), Fs));
            var Root = Reader.ReadDir("/");
            var EntryA = Find(Root, "a.txt");
            var EntryB = Find(Root, "b.txt");

            Assert.Equal(EntryA.InodeId, EntryB.InodeId);
            Assert.Equal(2u, EntryB.LinkCount);
            Assert.Equal(Modified, EntryB.Modified);
            Assert.Equal(7u, EntryB.User);
            Assert.Equal(8u, EntryB.Group);

            Assert.NotNull(EntryB.Xattrs);
            Assert.Equal("shared", Encoding.ASCII.GetString(EntryB.Xattrs["user.tag"]));
            Assert.False(EntryB.Xattrs.ContainsKey("user.other"));
        }

        [Fact]
        public void Xfs_WriterCreatesHardLinks()
        {
            var Data = Content();
            var Fs = Tree(Data);
            Fs.FsSize = 32L << 20;

            var Writer = new XfsWriter(XfsWriter.ImageSize(Fs));
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);

            var Reader = new XfsReader(Writer.RawStream);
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

            Assert.Equal(1u, Find(Reader.ReadDir("/d"), "n.txt").LinkCount);
        }

        [Fact]
        public void Xfs_WriterRejectsDirectoryHardLink()
        {
            var Fs = new LinuxFilesystem { FsSize = 32L << 20 };
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Items.Add(new FDir("dir", 0, 0, 0x1ED) { HardlinkId = LinkId });

            var Writer = new XfsWriter(XfsWriter.ImageSize(Fs));
            Assert.False(Writer.CheckFilesystem(Fs));
        }

        [Fact]
        public void UniversalWriterFallsBackToCopiesWithoutHardlinkBuilder()
        {
            var Builder = new RecordingBuilder();
            BaseFsWriter.Populate(Builder, Tree(WithNestedLink: false));

            Assert.Equal(new[] { "a.txt", "b.txt", "d/n.txt" }, Builder.Files.Select(F => F.Name));
        }

        [Fact]
        public void UniversalWriterUsesHardLinkBuilder()
        {
            var Builder = new RecordingHardlinkBuilder();
            BaseFsWriter.Populate(Builder, Tree());

            Assert.Equal(new[] { "a.txt", "d/n.txt" }, Builder.Files.Select(F => F.Name));
            Assert.Equal(2, Builder.Links.Count);
            Assert.Equal("b.txt", Builder.Links[0].Path);
            Assert.Equal("a.txt", Builder.Links[0].TargetPath);
            Assert.Equal("d/c.txt", Builder.Links[1].Path);
            Assert.Equal("a.txt", Builder.Links[1].TargetPath);
        }

        [Fact]
        public void Ext4_RealImageHardLinks()
        {
            var Image = ReadGzipFixture("hardlink_ext4.img.gz");
            if (Image == null)
                return;

            var Reader = new Ext4FsReader(Image);
            var Root = Reader.ReadDir("/");

            // Fixture: mke2fs -q -t ext4 -O ^metadata_csum,^64bit -d root -b 1024 img 8192
            //   (root = a.txt "shared-content-1234", d/n.txt, solo.txt), then
            //   debugfs -w -R 'link /a.txt /b.txt' and 'link /a.txt /d/c.txt'; e2fsprogs 1.47.2
            //   does not bump i_links_count from debugfs, so the image was finalised with
            //   e2fsck -fy and checked with e2fsck -fn.
            var A = Find(Root, "a.txt");
            var B = Find(Root, "b.txt");
            var Nested = Find(Reader.ReadDir("/d"), "c.txt");

            Assert.Equal("shared-content-1234", Encoding.ASCII.GetString(Reader.Read("/a.txt")));
            Assert.Equal("shared-content-1234", Encoding.ASCII.GetString(Reader.Read("/b.txt")));
            Assert.Equal("shared-content-1234", Encoding.ASCII.GetString(Reader.Read("/d/c.txt")));

            Assert.NotNull(A.InodeId);
            Assert.Equal(A.InodeId, B.InodeId);
            Assert.Equal(A.InodeId, Nested.InodeId);
            Assert.Equal(3u, A.LinkCount);

            // Load -> universal model: the three names must end up in one link group, and the
            // unrelated file must stay a normal single-link entry.
            var Fs = new LinuxFilesystem();
            new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Ext4, new Ext4FsReader(Image)).ReadToFs(Fs);

            var Items = Fs.Fs.Root.Items;
            var ItemA = Items.Single(I => I.Filename == "a.txt");
            var ItemB = Items.Single(I => I.Filename == "b.txt");
            var ItemSolo = Items.Single(I => I.Filename == "solo.txt");
            var ItemNested = ((FDir)Items.Single(I => I.Filename == "d")).Items
                .Single(I => I.Filename == "d/c.txt");

            Assert.NotNull(ItemA.HardlinkId);
            Assert.Equal(ItemA.HardlinkId, ItemB.HardlinkId);
            Assert.Equal(ItemA.HardlinkId, ItemNested.HardlinkId);
            Assert.Null(ItemSolo.HardlinkId);

            // Store again and re-read: one inode, nlink 3, both names readable.
            var Stored = Build(new Ext4FsBuilder(8u << 20), Fs);
            var ReReader = new Ext4FsReader(Stored);
            var ReRoot = ReReader.ReadDir("/");
            var ReA = Find(ReRoot, "a.txt");
            var ReB = Find(ReRoot, "b.txt");
            var ReNested = Find(ReReader.ReadDir("/d"), "c.txt");

            Assert.Equal("shared-content-1234", Encoding.ASCII.GetString(ReReader.Read("/a.txt")));
            Assert.Equal("shared-content-1234", Encoding.ASCII.GetString(ReReader.Read("/b.txt")));
            Assert.Equal("shared-content-1234", Encoding.ASCII.GetString(ReReader.Read("/d/c.txt")));
            Assert.Equal(ReA.InodeId, ReB.InodeId);
            Assert.Equal(ReA.InodeId, ReNested.InodeId);
            Assert.Equal(3u, ReA.LinkCount);
            Assert.Equal(1u, Find(ReRoot, "solo.txt").LinkCount);
        }

        private static Ext2FsBuilder NewExtBuilder(string Format)
        {
            switch (Format)
            {
                case "ext2": return new Ext2FsBuilder(8u << 20);
                case "ext3": return new Ext3FsBuilder(8u << 20);
                default: return new Ext4FsBuilder(8u << 20);
            }
        }

        // ------------------------------------------------------------------ UFS

        private const long UfsSize = 32L << 20;

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        public void Ufs_WriterCreatesHardLinks(int Version)
        {
            var Data = Content();
            var Image = Build(new UfsFsBuilder(UfsSize, "NYAHL", Version), Tree(Data));

            var Reader = new UfsReader(Image);
            var (A, B, Nested) = AssertUfsLinks(Reader, Data);
            Assert.Equal(Version, Reader.Version);

            // A plain neighbour keeps its own inode and a single link.
            Assert.NotEqual(A.InodeId, Find(Reader.ReadDir("/"), "d").InodeId);
            Assert.Equal(1u, Find(Reader.ReadDir("/d"), "n.txt").LinkCount);
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        public void Ufs_HardLinkAllocatesNoData(int Version)
        {
            var Data = UniquePayload();
            var Single = Build(new UfsFsBuilder(UfsSize, "NYAHL", Version),
                Tree(Data, WithNestedLink: false, WithSecondLink: false));
            var Linked = Build(new UfsFsBuilder(UfsSize, "NYAHL", Version),
                Tree(Data, WithNestedLink: false));

            // fs_cstotal: free blocks + free fragments must not move for a name that
            // reuses an inode and the already allocated root directory block.
            Assert.Equal(UfsFree(Single, Version), UfsFree(Linked, Version));

            // The content pattern itself exists exactly once in the image.
            Assert.Equal(1, CountOccurrences(Linked, Marker(Data)));
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        public void Ufs_BuilderImageLoadStoreRoundTrip(int Version)
        {
            var Data = Content();
            var Image = Build(new UfsFsBuilder(UfsSize, "NYAHL", Version), Tree(Data));

            var Fs = new LinuxFilesystem();
            new BaseFsReader(Version == 2 ? NyaFs.ImageFormat.Types.FsType.Ufs2
                                          : NyaFs.ImageFormat.Types.FsType.Ufs,
                new UfsReader(Image)).ReadToFs(Fs);

            var ItemA = Fs.Fs.Root.Items.Single(I => I.Filename == "a.txt");
            var ItemB = Fs.Fs.Root.Items.Single(I => I.Filename == "b.txt");
            var ItemNested = ((FDir)Fs.Fs.Root.Items.Single(I => I.Filename == "d")).Items
                .Single(I => I.Filename == "d/c.txt");
            Assert.NotNull(ItemA.HardlinkId);
            Assert.Equal(ItemA.HardlinkId, ItemB.HardlinkId);
            Assert.Equal(ItemA.HardlinkId, ItemNested.HardlinkId);
            Assert.Null(Fs.Fs.Root.Items.Single(I => I.Filename == "d").HardlinkId);

            // Store the imported tree again: one inode, nlink 3, same content.
            var Stored = Build(new UfsFsBuilder(UfsSize, "NYAHL", Version), Fs);
            var ReReader = new UfsReader(Stored);
            AssertUfsLinks(ReReader, Data);
        }

        [Fact]
        public void Ufs1_RealImageLoadStore()
        {
            var Image = ReadGzipFixture("ufs", "ufs-32m.img.gz");
            if (Image == null)
                return;

            var Fs = new LinuxFilesystem();
            var UfsImageReader = new UfsReader(Image);
            new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Ufs, UfsImageReader).ReadToFs(Fs);

            // The reader reports real inode numbers and link counts on a genuine
            // makefs image as well (directories always have at least "." and "..").
            var RootEntries = UfsImageReader.ReadDir("/");
            Assert.NotEmpty(RootEntries);
            Assert.All(RootEntries, E => Assert.NotNull(E.InodeId));
            Assert.All(RootEntries.Where(E => E.NodeType == FilesystemItemType.Directory),
                E => Assert.True(E.LinkCount >= 2));

            var Stored = Build(new UfsFsBuilder(UfsSize, "NYAHL", 1), Fs);
            var Reader = new UfsReader(Stored);
            Assert.True(Reader.IsComplete);
            Assert.NotEmpty(Reader.ReadDir("/"));
        }

        private static (FilesystemEntry A, FilesystemEntry B, FilesystemEntry Nested)
            AssertUfsLinks(UfsReader Reader, byte[] Data)
        {
            Assert.Equal(Data, Reader.Read("/a.txt"));
            Assert.Equal(Data, Reader.Read("/b.txt"));
            Assert.Equal(Data, Reader.Read("/d/c.txt"));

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
            return (A, B, Nested);
        }

        private static long UfsFree(byte[] Image, int Version)
        {
            int Sb = (Version == 2) ? 65536 : 8192;
            return (long)Le64(Image, Sb + 0x3F0 + 8) + (long)Le64(Image, Sb + 0x3F0 + 24);
        }

        // ------------------------------------------------------------- ReiserFS

        private const long ReiserfsSize = 64L << 20;

        [Fact]
        public void Reiserfs_WriterCreatesHardLinks()
        {
            var Data = Content();
            var Image = Build(new ReiserfsFsBuilder(ReiserfsSize), Tree(Data));
            var Reader = new ReiserfsReader(Image);

            Assert.Equal(Data, Reader.Read("/a.txt"));
            Assert.Equal(Data, Reader.Read("/b.txt"));
            Assert.Equal(Data, Reader.Read("/d/c.txt"));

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

            Assert.NotEqual(A.InodeId, Find(Root, "d").InodeId);
            Assert.Equal(1u, Find(Reader.ReadDir("/d"), "n.txt").LinkCount);
        }

        [Fact]
        public void Reiserfs_HardLinkAllocatesNoData()
        {
            var Data = UniquePayload();
            var Single = Build(new ReiserfsFsBuilder(ReiserfsSize),
                Tree(Data, WithNestedLink: false, WithSecondLink: false));
            var Linked = Build(new ReiserfsFsBuilder(ReiserfsSize),
                Tree(Data, WithNestedLink: false));

            // s_free_blocks lives at superblock offset 4 (block 16).
            Assert.Equal(Le32(Single, 16 * 4096 + 4), Le32(Linked, 16 * 4096 + 4));
            Assert.Equal(1, CountOccurrences(Linked, Marker(Data)));
        }

        [Fact]
        public void Reiserfs_BuilderImageLoadStoreRoundTrip()
        {
            var Data = Content();
            var Image = Build(new ReiserfsFsBuilder(ReiserfsSize), Tree(Data));

            var Fs = new LinuxFilesystem();
            new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Reiserfs,
                new ReiserfsReader(Image)).ReadToFs(Fs);

            var Items = Fs.Fs.Root.Items;
            var ItemA = Items.Single(I => I.Filename == "a.txt");
            var ItemB = Items.Single(I => I.Filename == "b.txt");
            var ItemNested = ((FDir)Items.Single(I => I.Filename == "d")).Items
                .Single(I => I.Filename == "d/c.txt");
            Assert.NotNull(ItemA.HardlinkId);
            Assert.Equal(ItemA.HardlinkId, ItemB.HardlinkId);
            Assert.Equal(ItemA.HardlinkId, ItemNested.HardlinkId);

            var Stored = Build(new ReiserfsFsBuilder(ReiserfsSize), Fs);
            var ReReader = new ReiserfsReader(Stored);
            Assert.Equal(Data, ReReader.Read("/b.txt"));
            var ReRoot = ReReader.ReadDir("/");
            Assert.Equal(Find(ReRoot, "a.txt").InodeId, Find(ReRoot, "b.txt").InodeId);
            Assert.Equal(3u, Find(ReRoot, "b.txt").LinkCount);
            Assert.Equal(3u, Find(ReReader.ReadDir("/d"), "c.txt").LinkCount);
        }

        [Fact]
        public void Reiserfs_RealImageLoadStore()
        {
            var Image = ReadGzipFixture("reiserfs", "reiserfs-populated.img.gz");
            if (Image == null)
                return;

            var Fs = new LinuxFilesystem();
            var ReImageReader = new ReiserfsReader(Image);
            new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Reiserfs, ReImageReader).ReadToFs(Fs);

            var RootEntries = ReImageReader.ReadDir("/");
            Assert.NotEmpty(RootEntries);
            Assert.All(RootEntries, E => Assert.NotNull(E.InodeId));
            Assert.All(RootEntries.Where(E => E.NodeType == FilesystemItemType.Directory),
                E => Assert.True(E.LinkCount >= 2));

            var Stored = Build(new ReiserfsFsBuilder(ReiserfsSize), Fs);
            var Reader = new ReiserfsReader(Stored);
            Assert.True(Reader.IsComplete);
            Assert.NotNull(Reader.ReadDir("/"));
        }

        // ----------------------------------------------------------------- GFS2

        private const long Gfs2Size = 32L << 20;

        [Fact]
        public void Gfs2_WriterCreatesHardLinks()
        {
            var Data = Content();
            var Image = Build(new Gfs2FsBuilder(Gfs2Size), Tree(Data));
            var Reader = new Gfs2Reader(Image);

            Assert.Equal(Data, Reader.Read("/a.txt"));
            Assert.Equal(Data, Reader.Read("/b.txt"));
            Assert.Equal(Data, Reader.Read("/d/c.txt"));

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

            Assert.NotEqual(A.InodeId, Find(Root, "d").InodeId);
            Assert.Equal(1u, Find(Reader.ReadDir("/d"), "n.txt").LinkCount);
        }

        [Fact]
        public void Gfs2_HardLinkAllocatesNoData()
        {
            var Data = UniquePayload();
            var Single = Build(new Gfs2FsBuilder(Gfs2Size),
                Tree(Data, WithNestedLink: false, WithSecondLink: false));
            var Linked = Build(new Gfs2FsBuilder(Gfs2Size),
                Tree(Data, WithNestedLink: false));

            // rg_free of every resource group must be identical: a second directory
            // entry does not allocate a dinode or data blocks.
            var SingleReader = new Gfs2Reader(Single);
            var LinkedReader = new Gfs2Reader(Linked);
            Assert.Equal(Gfs2Free(Single, SingleReader), Gfs2Free(Linked, LinkedReader));
            Assert.Equal(1, CountOccurrences(Linked, Marker(Data)));
        }

        [Fact]
        public void Gfs2_BuilderImageLoadStoreRoundTrip()
        {
            var Data = Content();
            var Image = Build(new Gfs2FsBuilder(Gfs2Size), Tree(Data));

            var Fs = new LinuxFilesystem();
            new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Gfs2,
                new Gfs2Reader(Image)).ReadToFs(Fs);

            var Items = Fs.Fs.Root.Items;
            var ItemA = Items.Single(I => I.Filename == "a.txt");
            var ItemB = Items.Single(I => I.Filename == "b.txt");
            var ItemNested = ((FDir)Items.Single(I => I.Filename == "d")).Items
                .Single(I => I.Filename == "d/c.txt");
            Assert.Equal(ItemA.HardlinkId, ItemB.HardlinkId);
            Assert.Equal(ItemA.HardlinkId, ItemNested.HardlinkId);

            var Stored = Build(new Gfs2FsBuilder(Gfs2Size), Fs);
            var ReReader = new Gfs2Reader(Stored);
            Assert.Equal(Data, ReReader.Read("/d/c.txt"));
            var ReRoot = ReReader.ReadDir("/");
            Assert.Equal(Find(ReRoot, "a.txt").InodeId, Find(ReRoot, "b.txt").InodeId);
            Assert.Equal(3u, Find(ReRoot, "a.txt").LinkCount);
        }

        [Fact]
        public void Gfs2_RealImageLoadStore()
        {
            var Image = ReadGzipFixture("gfs2", "gfs2-32m.img.gz");
            if (Image == null)
                return;

            var Fs = new LinuxFilesystem();
            var GfsImageReader = new Gfs2Reader(Image);
            new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Gfs2, GfsImageReader).ReadToFs(Fs);

            // The mkfs fixture has an empty root, so there may be nothing to inspect.
            var RootEntries = GfsImageReader.ReadDir("/");
            Assert.NotNull(RootEntries);
            Assert.All(RootEntries, E => Assert.NotNull(E.InodeId));
            Assert.All(RootEntries.Where(E => E.NodeType == FilesystemItemType.Directory),
                E => Assert.True(E.LinkCount >= 2));

            var Stored = Build(new Gfs2FsBuilder(Gfs2Size), Fs);
            var Reader = new Gfs2Reader(Stored);
            Assert.True(Reader.IsComplete);
            Assert.NotNull(Reader.ReadDir("/"));
        }

        private static long Gfs2Free(byte[] Image, Gfs2Reader Reader)
        {
            long Free = 0;
            foreach (var Rg in Reader.ResourceGroups)
                Free += Be32(Image, (int)Rg.Addr * 4096 + 28);   // rg_free
            return Free;
        }

        // ---------------------------------------------------------------- OCFS2

        private const long Ocfs2Size = 16L << 20;

        [Fact]
        public void Ocfs2_WriterCreatesHardLinks()
        {
            var Data = Content();
            var Image = Build(new Ocfs2FsBuilder(Ocfs2Size), Tree(Data));
            var Reader = new Ocfs2Reader(Image);

            Assert.Equal(Data, Reader.Read("/a.txt"));
            Assert.Equal(Data, Reader.Read("/b.txt"));
            Assert.Equal(Data, Reader.Read("/d/c.txt"));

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

            Assert.NotEqual(A.InodeId, Find(Root, "d").InodeId);
            Assert.Equal(1u, Find(Reader.ReadDir("/d"), "n.txt").LinkCount);
        }

        [Fact]
        public void Ocfs2_HardLinkAllocatesNoData()
        {
            var Data = UniquePayload();
            var Single = Build(new Ocfs2FsBuilder(Ocfs2Size),
                Tree(Data, WithNestedLink: false, WithSecondLink: false));
            var Linked = Build(new Ocfs2FsBuilder(Ocfs2Size),
                Tree(Data, WithNestedLink: false));

            // The shared dinode keeps its block and cluster count, and the payload
            // appears only once in the image.
            var SingleReader = new Ocfs2Reader(Single);
            var LinkedReader = new Ocfs2Reader(Linked);
            ulong SingleIno = SingleReader.GetInodeBlkno("/a.txt");
            ulong LinkedIno = LinkedReader.GetInodeBlkno("/a.txt");
            Assert.Equal(Le32(Single, (int)SingleIno * 4096 + 0x14),
                         Le32(Linked, (int)LinkedIno * 4096 + 0x14));
            Assert.Equal(1, CountOccurrences(Linked, Marker(Data)));
        }

        [Fact]
        public void Ocfs2_BuilderImageLoadStoreRoundTrip()
        {
            var Data = Content();
            var Image = Build(new Ocfs2FsBuilder(Ocfs2Size), Tree(Data));

            var Fs = new LinuxFilesystem();
            new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Ocfs2,
                new Ocfs2Reader(Image)).ReadToFs(Fs);

            var Items = Fs.Fs.Root.Items;
            var ItemA = Items.Single(I => I.Filename == "a.txt");
            var ItemB = Items.Single(I => I.Filename == "b.txt");
            var ItemNested = ((FDir)Items.Single(I => I.Filename == "d")).Items
                .Single(I => I.Filename == "d/c.txt");
            Assert.Equal(ItemA.HardlinkId, ItemB.HardlinkId);
            Assert.Equal(ItemA.HardlinkId, ItemNested.HardlinkId);

            var Stored = Build(new Ocfs2FsBuilder(Ocfs2Size), Fs);
            var ReReader = new Ocfs2Reader(Stored);
            Assert.Equal(Data, ReReader.Read("/d/c.txt"));
            var ReRoot = ReReader.ReadDir("/");
            Assert.Equal(Find(ReRoot, "a.txt").InodeId, Find(ReRoot, "b.txt").InodeId);
            Assert.Equal(3u, Find(ReRoot, "a.txt").LinkCount);
        }

        [Fact]
        public void Ocfs2_RealImageLoadStore()
        {
            var Image = ReadGzipFixture("ocfs2", "ocfs2-compat.img.gz");
            if (Image == null)
                return;

            var Fs = new LinuxFilesystem();
            var OcfsImageReader = new Ocfs2Reader(Image);
            new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Ocfs2, OcfsImageReader).ReadToFs(Fs);

            var RootEntries = OcfsImageReader.ReadDir("/");
            Assert.NotEmpty(RootEntries);
            Assert.All(RootEntries, E => Assert.NotNull(E.InodeId));
            Assert.All(RootEntries.Where(E => E.NodeType == FilesystemItemType.Directory),
                E => Assert.True(E.LinkCount >= 2));

            var Stored = Build(new Ocfs2FsBuilder(Ocfs2Size), Fs);
            var Reader = new Ocfs2Reader(Stored);
            Assert.True(Reader.IsComplete);
            Assert.NotNull(Reader.ReadDir("/"));
        }

        // ------------------------------------------------------------------ JFS

        [Fact]
        public void Jfs_WriterCreatesHardLinks()
        {
            var Data = Content();
            var Image = Build(new JfsFsBuilder(0), Tree(Data));
            var Reader = new JfsReader(Image);

            Assert.Equal(Data, Reader.Read("/a.txt"));
            Assert.Equal(Data, Reader.Read("/b.txt"));
            Assert.Equal(Data, Reader.Read("/d/c.txt"));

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

            Assert.NotEqual(A.InodeId, Find(Root, "d").InodeId);
            Assert.Equal(1u, Find(Reader.ReadDir("/d"), "n.txt").LinkCount);
        }

        [Fact]
        public void Jfs_HardLinkAllocatesNoData()
        {
            var Data = UniquePayload();
            var Single = Build(new JfsFsBuilder(0L),
                Tree(Data, WithNestedLink: false, WithSecondLink: false));
            var Linked = Build(new JfsFsBuilder(0L),
                Tree(Data, WithNestedLink: false));

            // The aggregate size is derived from the last used block, so a duplicate
            // copy of the payload would also make the image bigger.
            Assert.Equal(Single.Length, Linked.Length);
            Assert.Equal(1, CountOccurrences(Linked, Marker(Data)));
        }

        [Fact]
        public void Jfs_BuilderImageLoadStoreRoundTrip()
        {
            var Data = Content();
            var Image = Build(new JfsFsBuilder(0), Tree(Data));

            var Fs = new LinuxFilesystem();
            new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Jfs,
                new JfsReader(Image)).ReadToFs(Fs);

            var Items = Fs.Fs.Root.Items;
            var ItemA = Items.Single(I => I.Filename == "a.txt");
            var ItemB = Items.Single(I => I.Filename == "b.txt");
            var ItemNested = ((FDir)Items.Single(I => I.Filename == "d")).Items
                .Single(I => I.Filename == "d/c.txt");
            Assert.Equal(ItemA.HardlinkId, ItemB.HardlinkId);
            Assert.Equal(ItemA.HardlinkId, ItemNested.HardlinkId);

            var Stored = Build(new JfsFsBuilder(0), Fs);
            var ReReader = new JfsReader(Stored);
            Assert.Equal(Data, ReReader.Read("/d/c.txt"));
            var ReRoot = ReReader.ReadDir("/");
            Assert.Equal(Find(ReRoot, "a.txt").InodeId, Find(ReRoot, "b.txt").InodeId);
            Assert.Equal(3u, Find(ReRoot, "a.txt").LinkCount);
        }

        [Fact]
        public void Jfs_RealImageLoadStore()
        {
            var Image = ReadGzipFixture("jfs", "jfs_populated.img.gz");
            if (Image == null)
                return;

            var Fs = new LinuxFilesystem();
            var JfsImageReader = new JfsReader(Image);
            new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Jfs, JfsImageReader).ReadToFs(Fs);

            var RootEntries = JfsImageReader.ReadDir("/");
            Assert.NotEmpty(RootEntries);
            Assert.All(RootEntries, E => Assert.NotNull(E.InodeId));
            Assert.All(RootEntries.Where(E => E.NodeType == FilesystemItemType.Directory),
                E => Assert.True(E.LinkCount >= 2));

            var Stored = Build(new JfsFsBuilder(0), Fs);
            var Reader = new JfsReader(Stored);
            Assert.NotNull(Reader.ReadDir("/"));
        }

        // ------------------------------------------------------- builder contracts

        [Theory]
        [InlineData("ufs1")]
        [InlineData("ufs2")]
        [InlineData("reiserfs")]
        [InlineData("gfs2")]
        [InlineData("ocfs2")]
        [InlineData("jfs")]
        public void HardLinkBuilderRejectsInvalidTargets(string Format)
        {
            var Builder = NewFsBuilder(Format);
            var Hl = (IFilesystemHardlinkBuilder)Builder;
            var Data = Content();

            Builder.Directory("/", 0, 0, 0x1ED);
            Builder.File("a.txt", Data, 0, 0, 0x1A4);
            Builder.File("c.txt", Data, 0, 0, 0x1A4);
            Builder.Directory("d", 0, 0, 0x1ED);

            Assert.Throws<ArgumentException>(() => Hl.HardLink("b.txt", "missing.txt", 0, 0, 0x1A4));
            Assert.Throws<ArgumentException>(() => Hl.HardLink("x", "d", 0, 0, 0x1ED));

            // A second name that already exists must not silently retarget the entry.
            Hl.HardLink("b.txt", "a.txt", 0, 0, 0x1A4);
            Assert.Throws<ArgumentException>(() => Hl.HardLink("b.txt", "c.txt", 0, 0, 0x1A4));
        }

        [Theory]
        [InlineData("ufs1")]
        [InlineData("ufs2")]
        [InlineData("reiserfs")]
        [InlineData("gfs2")]
        [InlineData("ocfs2")]
        [InlineData("jfs")]
        public void HardLinkBuilderSharesSymlinkAndDeviceInodes(string Format)
        {
            var Builder = NewFsBuilder(Format);
            var Hl = (IFilesystemHardlinkBuilder)Builder;

            Builder.Directory("/", 0, 0, 0x1ED);
            Builder.SymLink("s", "target", 0, 0, 0x1FF);
            Builder.Char("c", 1, 3, 0, 0, 0x1B6);
            Builder.Fifo("p", 0, 0, 0x1A4);
            Builder.Socket("k", 0, 0, 0x1A0);
            Hl.HardLink("s2", "s", 0, 0, 0x1FF);
            Hl.HardLink("c2", "c", 0, 0, 0x1B6);
            Hl.HardLink("p2", "p", 0, 0, 0x1A4);
            Hl.HardLink("k2", "k", 0, 0, 0x1A0);

            var Image = Builder.GetFilesystemImage();
            var Root = NewFsReader(Format, Image).ReadDir("/");

            Assert.Equal(Find(Root, "s").InodeId, Find(Root, "s2").InodeId);
            Assert.Equal(2u, Find(Root, "s2").LinkCount);
            Assert.Equal(Find(Root, "c").InodeId, Find(Root, "c2").InodeId);
            Assert.Equal(2u, Find(Root, "c2").LinkCount);
            Assert.Equal(Find(Root, "p").InodeId, Find(Root, "p2").InodeId);
            Assert.Equal(2u, Find(Root, "p2").LinkCount);
            Assert.Equal(Find(Root, "k").InodeId, Find(Root, "k2").InodeId);
            Assert.Equal(2u, Find(Root, "k2").LinkCount);
        }

        [Theory]
        [InlineData("ufs1")]
        [InlineData("ufs2")]
        [InlineData("reiserfs")]
        [InlineData("gfs2")]
        [InlineData("ocfs2")]
        [InlineData("jfs")]
        public void HardLinkBuilderSupportsNestedFirstTarget(string Format)
        {
            var Data = Content();
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Mode = 0x1ED;

            // The nested name is written first, so the root-level name has to add a
            // link whose target lives in a subdirectory.
            var Dir = new FDir("d", 0, 0, 0x1ED);
            Dir.Items.Add(new FFile("d/c.txt", 0, 0, 0x1A4, Data) { HardlinkId = LinkId });
            Fs.Fs.Root.Items.Add(Dir);
            Fs.Fs.Root.Items.Add(new FFile("b.txt", 0, 0, 0x1A4, Data) { HardlinkId = LinkId });

            var Image = Build(NewFsBuilder(Format), Fs);
            var Reader = NewFsReader(Format, Image);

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
        public void HardLinkPayloadMarkerDetectsDuplicateCopies()
        {
            // Sanity check for the "stored once" assertions: two independent inodes
            // carrying the same payload must show two copies of the marker.
            var Data = UniquePayload();
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Items.Add(new FFile("a.txt", 0, 0, 0x1A4, Data));
            Fs.Fs.Root.Items.Add(new FFile("c.txt", 0, 0, 0x1A4, Data));

            var Image = Build(new UfsFsBuilder(UfsSize, "NYAHL", 1), Fs);
            Assert.Equal(2, CountOccurrences(Image, Marker(Data)));
        }

        private static IFilesystemBuilder NewFsBuilder(string Format)
        {            switch (Format)
            {
                case "ufs1": return new UfsFsBuilder(UfsSize, "NYAHL", 1);
                case "ufs2": return new UfsFsBuilder(UfsSize, "NYAHL", 2);
                case "reiserfs": return new ReiserfsFsBuilder(ReiserfsSize);
                case "gfs2": return new Gfs2FsBuilder(Gfs2Size);
                case "ocfs2": return new Ocfs2FsBuilder(Ocfs2Size);
                default: return new JfsFsBuilder(0);
            }
        }

        private static IFilesystemReader NewFsReader(string Format, byte[] Image)
        {
            switch (Format)
            {
                case "ufs1":
                case "ufs2": return new UfsReader(Image);
                case "reiserfs": return new ReiserfsReader(Image);
                case "gfs2": return new Gfs2Reader(Image);
                case "ocfs2": return new Ocfs2Reader(Image);
                default: return new JfsReader(Image);
            }
        }

        // ------------------------------------------------------------- helpers

        /// <summary>A 32-byte slice of the payload that appears exactly once per copy.</summary>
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

        private static ulong Le64(byte[] Data, int Offset) =>
            Le32(Data, Offset) | ((ulong)Le32(Data, Offset + 4) << 32);

        private static uint Be32(byte[] Data, int Offset) =>
            (uint)((Data[Offset] << 24) | (Data[Offset + 1] << 16) | (Data[Offset + 2] << 8) | Data[Offset + 3]);

        private static byte[] ReadGzipFixture(string Directory, string Name)
        {
            var Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", Directory, Name);
            if (!File.Exists(Path))
                return null;

            using (var Stream = File.OpenRead(Path))
            using (var Gzip = new GZipStream(Stream, CompressionMode.Decompress))
            using (var Output = new MemoryStream())
            {
                Gzip.CopyTo(Output);
                return Output.ToArray();
            }
        }

        private static Ext2FsReader NewExtReader(string Format, byte[] Image)
        {
            switch (Format)
            {
                case "ext2": return new Ext2FsReader(Image);
                case "ext3": return new Ext3FsReader(Image);
                default: return new Ext4FsReader(Image);
            }
        }

        private sealed class RecordingBuilder : IFilesystemBuilder
        {
            public readonly List<(string Name, byte[] Content)> Files = new List<(string, byte[])>();

            public byte[] GetFilesystemImage() => Array.Empty<byte>();
            public void Block(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) { }
            public void Char(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) { }
            public void Directory(string Path, uint User, uint Group, uint Mode) { }
            public void File(string Path, byte[] Content, uint User, uint Group, uint Mode) =>
                Files.Add((Path, Content));
            public void Fifo(string Path, uint User, uint Group, uint Mode) { }
            public void Socket(string Path, uint User, uint Group, uint Mode) { }
            public void SymLink(string Path, string Target, uint User, uint Group, uint Mode) { }
        }

        private sealed class RecordingHardlinkBuilder : IFilesystemBuilder, IFilesystemHardlinkBuilder
        {
            public readonly List<(string Name, byte[] Content)> Files = new List<(string, byte[])>();
            public readonly List<(string Path, string TargetPath)> Links = new List<(string, string)>();

            public byte[] GetFilesystemImage() => Array.Empty<byte>();
            public void Block(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) { }
            public void Char(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) { }
            public void Directory(string Path, uint User, uint Group, uint Mode) { }
            public void File(string Path, byte[] Content, uint User, uint Group, uint Mode) =>
                Files.Add((Path, Content));
            public void Fifo(string Path, uint User, uint Group, uint Mode) { }
            public void Socket(string Path, uint User, uint Group, uint Mode) { }
            public void SymLink(string Path, string Target, uint User, uint Group, uint Mode) { }
            public void HardLink(string Path, string TargetPath, uint User, uint Group, uint Mode) =>
                Links.Add((Path, TargetPath));
        }
    }
}
