using NyaFs.Filesystem.Ext2;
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

        private static byte[] Build(IFilesystemBuilder Builder, LinuxFilesystem Fs)
        {
            BaseFsWriter.Populate(Builder, Fs);
            return Builder.GetFilesystemImage();
        }

        private static FilesystemEntry Find(FilesystemEntry[] Entries, string Name) =>
            Entries.Single(E => E.ShortName == Name);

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
