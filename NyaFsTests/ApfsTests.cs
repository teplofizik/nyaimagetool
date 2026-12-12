using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.Filesystem.Apfs;
using NyaFs.ImageFormat.Elements.Fs;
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
using FChar = NyaFs.Filesystem.Universal.Items.Char;
using FBlock = NyaFs.Filesystem.Universal.Items.Block;
using FFifo = NyaFs.Filesystem.Universal.Items.Fifo;
using FSocket = NyaFs.Filesystem.Universal.Items.Socket;

namespace NyaFsTests
{
    public class ApfsTests
    {
        private const long TestSize = 1L << 20;

        private static byte[] ReadFixture(string Name)
        {
            var Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "apfs", Name);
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

        /// <summary>Optionally dump generated images for external apfsck runs.</summary>
        private static void MaybeDump(byte[] Data, string Name)
        {
            var Dir = Environment.GetEnvironmentVariable("NYA_APFS_DUMP");
            if (string.IsNullOrEmpty(Dir))
                return;

            Directory.CreateDirectory(Dir);
            File.WriteAllBytes(System.IO.Path.Combine(Dir, Name), Data);
        }

        private static byte[] Build(LinuxFilesystem Fs, string Label = "NYATEST")
        {
            var Builder = new ApfsFsBuilder(Fs.FsSize, Label);
            return Builder.GetFilesystemImage();
        }

        private static byte[] BuildPopulated(LinuxFilesystem Fs, string Label = "NYATEST",
            int MaxExtentBlocks = 0)
        {
            var Builder = new ApfsFsBuilder(Fs.FsSize, Label, MaxExtentBlocks);
            BaseFsWriter.Populate(Builder, Fs);
            return Builder.GetFilesystemImage();
        }

        private static byte[] BuildSplit(LinuxFilesystem Fs, string Label = "",
            int MaxExtentBlocks = 0)
        {
            var Builder = new ApfsFsBuilder(Fs.FsSize, Label, MaxExtentBlocks, true);
            BaseFsWriter.Populate(Builder, Fs);
            return Builder.GetFilesystemImage();
        }

        private static byte[] Pattern(int Length, int Seed)
        {
            var Data = new byte[Length];
            uint State = (uint)(Seed * 2654435761u + 1);
            for (int I = 0; I < Length; I++)
            {
                State = State * 1664525u + 1013904223u;
                Data[I] = (byte)(State >> 24);
            }
            return Data;
        }

        private static FilesystemEntry Entry(FilesystemEntry[] Entries, string Name) =>
            Entries.FirstOrDefault(E =>
            {
                int Pos = E.Path.LastIndexOf('/');
                return ((Pos >= 0) ? E.Path.Substring(Pos + 1) : E.Path) == Name;
            });

        private static NyaFs.ImageFormat.Plugins.Base.FilesystemPlugin CreatePlugin() =>
            new NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins.ApfsFilesystemPlugin();

        // ------------------------------------------------------------- fixtures

        [Fact]
        public void Apfs_ReadMkapfsFixture1M()
        {
            var Data = ReadFixture("apfs-empty-1m.img.gz");
            if (Data == null)
                return;

            Assert.True(ApfsReader.IsApfs(Data));
            var Reader = new ApfsReader(Data);
            Assert.Equal(4096, Reader.BlockSizeValue);
            Assert.Equal(256UL, Reader.BlockCountValue);
            Assert.Equal("NYATEST", Reader.VolumeName);
            Assert.Equal(2UL, Reader.RootInode);
            Assert.Equal(3UL, Reader.PrivateDirInode);
            Assert.True(Reader.HasPrivateDir);
            Assert.Equal(2, Reader.InodeCount);
            Assert.Equal(2, Reader.DirectoryEntryCount);

            var Root = Reader.ReadDir("/");
            Assert.Contains(Root, E => (E.Path == "/root") && (E.NodeType == FilesystemItemType.Directory));
            Assert.Contains(Root, E => (E.Path == "/private-dir") && (E.NodeType == FilesystemItemType.Directory));
            Assert.Empty(Reader.ReadDir("/root"));
            Assert.Empty(Reader.ReadDir("/private-dir"));
            Assert.Null(Reader.Read("/root"));
            Assert.Null(Reader.ReadLink("/root"));

            Assert.True(Reader.TryGetRootFsItem(out uint User, out uint Group, out uint Mode));
            Assert.Equal(0u, User);
            Assert.Equal(0u, Group);
            Assert.Equal(0x1EDu, Mode);
            Assert.Equal("apfs:2", Reader.GetDirectoryIdentity("/"));
            Assert.True(Reader.IsComplete);
        }

        [Fact]
        public void Apfs_ReadMkapfsFixture4M()
        {
            var Data = ReadFixture("apfs-empty-4m.img.gz");
            if (Data == null)
                return;

            Assert.True(ApfsReader.IsApfs(Data));
            var Reader = new ApfsReader(Data);
            Assert.Equal(1024UL, Reader.BlockCountValue);
            Assert.Equal("APFS4M", Reader.VolumeName);
            Assert.Equal(2, Reader.ReadDir("/").Length);
            Assert.Equal(2, Reader.InodeCount);
            Assert.True(Reader.IsComplete);
        }

        // --------------------------------------------------------------- writer

        [Fact]
        public void Apfs_WriterEmptyContainer()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = ApfsFsBuilder.MinimumBytes;

            var Builder = new ApfsFsBuilder(Fs.FsSize, "TESTVOL");
            Assert.True(Builder.CheckFilesystem(Fs));

            var Data = Build(Fs, "TESTVOL");
            MaybeDump(Data, "empty.img");
            Assert.Equal(ApfsFsBuilder.MinimumBytes, Data.LongLength);
            Assert.True(ApfsReader.IsApfs(Data));
            Assert.Equal("NXSB", Encoding.ASCII.GetString(Data, 0x20, 4));
            Assert.Equal("APSB", Encoding.ASCII.GetString(Data, 63 * 4096 + 0x20, 4));

            var Reader = new ApfsReader(Data);
            Assert.Equal(4096, Reader.BlockSizeValue);
            Assert.Equal(128UL, Reader.BlockCountValue);
            Assert.Equal("TESTVOL", Reader.VolumeName);
            Assert.True(Reader.HasPrivateDir);
            Assert.Equal(2, Reader.InodeCount);
            Assert.Equal(2, Reader.ReadDir("/").Length);
            Assert.True(Reader.TryGetRootFsItem(out uint User, out uint Group, out uint Mode));
            Assert.Equal(0u, User);
            Assert.Equal(0u, Group);
            Assert.Equal(0x1EDu, Mode);
            Assert.True(Reader.IsComplete);
        }

        [Fact]
        public void Apfs_WriterAutoSize()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 0;

            var Data = Build(Fs, "AUTO");
            Assert.True(Data.LongLength >= ApfsFsBuilder.MinimumBytes);
            Assert.Equal(0, Data.LongLength % 4096);
            Assert.True(ApfsReader.IsApfs(Data));
            Assert.Equal("AUTO", new ApfsReader(Data).VolumeName);
        }

        [Fact]
        public void Apfs_WriterLargerContainer()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 4L << 20;

            var Data = Build(Fs, "FOUR");
            MaybeDump(Data, "four.img");
            Assert.Equal(4L << 20, Data.LongLength);
            var Reader = new ApfsReader(Data);
            Assert.Equal(1024UL, Reader.BlockCountValue);
            Assert.Equal("FOUR", Reader.VolumeName);
            Assert.Equal(2, Reader.ReadDir("/").Length);
            Assert.True(Reader.IsComplete);
        }

        // ----------------------------------------------------------- rejections

        [Fact]
        public void Apfs_WriterRejectsTooSmall()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 256 * 1024;
            Assert.False(new ApfsFsBuilder(Fs.FsSize, "SMALL").CheckFilesystem(Fs));

            var Plugin = CreatePlugin();
            Fs.FsSize = 300 * 1024;
            Assert.False(Plugin.CheckFilesystem(Fs));
        }

        [Fact]
        public void Apfs_WriterRejectsBadLabel()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = TestSize;

            Assert.False(new ApfsFsBuilder(Fs.FsSize, new string('L', 256)).CheckFilesystem(Fs));
            Assert.False(new ApfsFsBuilder(Fs.FsSize, "bad\0label").CheckFilesystem(Fs));
        }

        [Fact]
        public void Apfs_WriterRejectsInvalidContent()
        {
            // Missing parent directory.
            var Orphan = new LinuxFilesystem();
            Orphan.FsSize = TestSize;
            Orphan.Fs.Root.Items.Add(new FFile("/missing/file.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("x")));
            Assert.False(new ApfsFsBuilder(Orphan.FsSize, "VOL").CheckFilesystem(Orphan));

            // Extended attribute names are limited to 255 bytes.
            var LongXattr = new LinuxFilesystem();
            LongXattr.FsSize = TestSize;
            var Named = new FFile("/named.bin", 0, 0, 0x1A4, new byte[4]);
            Named.Xattrs[new string('x', 256)] = new byte[4];
            LongXattr.Fs.Root.Items.Add(Named);
            Assert.False(new ApfsFsBuilder(LongXattr.FsSize, "VOL").CheckFilesystem(LongXattr));

            // Names are limited to 255 bytes.
            var LongName = new LinuxFilesystem();
            LongName.FsSize = TestSize;
            LongName.Fs.Root.Items.Add(new FFile("/" + new string('n', 256), 0, 0, 0x1A4,
                new byte[0]));
            Assert.False(new ApfsFsBuilder(LongName.FsSize, "VOL").CheckFilesystem(LongName));

            // An extended attribute larger than the container cannot be stored.
            var HugeXattr = new LinuxFilesystem();
            HugeXattr.FsSize = TestSize;
            var Huge = new FFile("/huge-xattr.bin", 0, 0, 0x1A4, new byte[4]);
            Huge.Xattrs["user.huge"] = new byte[4 << 20];
            HugeXattr.Fs.Root.Items.Add(Huge);
            Assert.False(new ApfsFsBuilder(HugeXattr.FsSize, "VOL").CheckFilesystem(HugeXattr));

            // The container must be large enough for the content.
            var TooSmall = new LinuxFilesystem();
            TooSmall.FsSize = ApfsFsBuilder.MinimumBytes;
            TooSmall.Fs.Root.Items.Add(new FFile("/huge.bin", 0, 0, 0x1A4, new byte[2 << 20]));
            Assert.False(new ApfsFsBuilder(TooSmall.FsSize, "VOL").CheckFilesystem(TooSmall));
        }

        [Fact]
        public void Apfs_WriterPopulatedRoundTrip()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 8L << 20;

            var Hello = Encoding.ASCII.GetBytes("Hello, APFS!\n");
            var Data = Pattern(20000, 7);
            var Empty = new byte[0];

            Fs.Fs.Root.Items.Add(new FFile("/hello.txt", 123, 456, 0x1A4, Hello));
            Fs.Fs.Root.Items.Add(new FFile("/empty", 0, 0, 0x1A4, Empty));
            Fs.Fs.Root.Items.Add(new FFile("/тест-é.txt", 0, 0, 0x1A4,
                Encoding.UTF8.GetBytes("unicode name")));

            var Sub = new FDir("/sub", 10, 20, 0x1ED);
            Sub.Items.Add(new FFile("/sub/data.bin", 1, 2, 0x180, Data));
            var Nested = new FDir("/sub/nested", 0, 0, 0x1ED);
            Nested.Items.Add(new FFile("/sub/nested/deep.txt", 3, 4, 0x1A4,
                Encoding.ASCII.GetBytes("deep")));
            Sub.Items.Add(Nested);
            Fs.Fs.Root.Items.Add(Sub);

            Fs.Fs.Root.Items.Add(new FLink("/link", 0, 0, 0x1FF, "hello.txt"));

            var Char = new FChar("/null", 0, 0, 0x1B6) { Major = 1, Minor = 3 };
            var Block = new FBlock("/sda", 0, 0, 0x1B6) { Major = 8, Minor = 1 };
            Fs.Fs.Root.Items.Add(Char);
            Fs.Fs.Root.Items.Add(Block);
            Fs.Fs.Root.Items.Add(new FFifo("/fifo", 0, 0, 0x1A4));

            var Image = BuildPopulated(Fs, "POPULATED");
            MaybeDump(Image, "populated.img");

            var Reader = new ApfsReader(Image);
            Assert.True(Reader.IsComplete);
            Assert.Equal("POPULATED", Reader.VolumeName);

            Assert.Equal(Hello, Reader.Read("/hello.txt"));
            Assert.Empty(Reader.Read("/empty"));
            Assert.Equal(Encoding.UTF8.GetBytes("unicode name"), Reader.Read("/тест-é.txt"));
            Assert.Equal(Data, Reader.Read("/sub/data.bin"));
            Assert.Equal(Encoding.ASCII.GetBytes("deep"), Reader.Read("/sub/nested/deep.txt"));

            Assert.Equal("hello.txt", Reader.ReadLink("/link"));
            Assert.Null(Reader.Read("/link"));

            var CharDev = Reader.ReadDevice("/null");
            Assert.NotNull(CharDev);
            Assert.Equal(1u, CharDev.Major);
            Assert.Equal(3u, CharDev.Minor);
            var BlockDev = Reader.ReadDevice("/sda");
            Assert.NotNull(BlockDev);
            Assert.Equal(8u, BlockDev.Major);
            Assert.Equal(1u, BlockDev.Minor);

            var Root = Reader.ReadDir("/");
            Assert.Equal(FilesystemItemType.File, Entry(Root, "hello.txt").NodeType);
            Assert.Equal(FilesystemItemType.Directory, Entry(Root, "sub").NodeType);
            Assert.Equal(FilesystemItemType.SymLink, Entry(Root, "link").NodeType);
            Assert.Equal(FilesystemItemType.Character, Entry(Root, "null").NodeType);
            Assert.Equal(FilesystemItemType.Block, Entry(Root, "sda").NodeType);
            Assert.Equal(FilesystemItemType.Fifo, Entry(Root, "fifo").NodeType);

            var HelloEntry = Entry(Root, "hello.txt");
            Assert.Equal(123u, HelloEntry.User);
            Assert.Equal(456u, HelloEntry.Group);
            Assert.Equal(0x1A4u, HelloEntry.HexMode);

            var SubEntries = Reader.ReadDir("/sub");
            Assert.Equal(2, SubEntries.Length);
            Assert.Equal(FilesystemItemType.Directory, Entry(SubEntries, "nested").NodeType);

            // Reader -> universal model -> builder round trip.
            var Plugin = CreatePlugin();
            var Reloaded = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Image).ReadToFs(Reloaded);
            Assert.Equal(FsType.Apfs, Reloaded.FilesystemType);
            var Rebuilt = BuildPopulated(Reloaded, "POPULATED");
            var ReReader = new ApfsReader(Rebuilt);
            Assert.Equal(Hello, ReReader.Read("/hello.txt"));
            Assert.Equal(Data, ReReader.Read("/sub/data.bin"));
            Assert.Equal("hello.txt", ReReader.ReadLink("/link"));
            Assert.NotNull(ReReader.ReadDevice("/null"));
            Assert.True(ReReader.IsComplete);
        }

        [Fact]
        public void Apfs_WriterLargeDirectory()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 32L << 20;

            var Dir = new FDir("/dir", 0, 0, 0x1ED);
            for (int I = 0; I < 300; I++)
                Dir.Items.Add(new FFile($"/dir/file{I:D3}.txt", (uint)I, (uint)I, 0x1A4,
                    Encoding.ASCII.GetBytes($"content {I}")));
            Fs.Fs.Root.Items.Add(Dir);

            var Image = BuildPopulated(Fs, "MANY", 4);
            MaybeDump(Image, "many.img");

            var Reader = new ApfsReader(Image);
            Assert.True(Reader.IsComplete);
            var Entries = Reader.ReadDir("/dir");
            Assert.Equal(300, Entries.Length);
            for (int I = 0; I < 300; I += 37)
                Assert.Equal(Encoding.ASCII.GetBytes($"content {I}"),
                    Reader.Read($"/dir/file{I:D3}.txt"));
        }

        [Fact]
        public void Apfs_WriterMultiExtentFile()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 32L << 20;

            var Content = Pattern(6 << 20, 11);
            Fs.Fs.Root.Items.Add(new FFile("/big.bin", 0, 0, 0x1A4, Content));

            // 16 blocks (64 KiB) per extent means ~96 extents.
            var Image = BuildPopulated(Fs, "EXTENTS", 16);
            MaybeDump(Image, "extents.img");

            var Reader = new ApfsReader(Image);
            Assert.True(Reader.IsComplete);
            Assert.Equal(Content, Reader.Read("/big.bin"));
        }

        [Fact]
        public void Apfs_WriterSymlinksDevicesXattrs()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 8L << 20;

            var ShortTarget = "a";
            var LongTarget = "/very/long/" + new string('p', 300);

            var File = new FFile("/file.bin", 1000, 2000, 0x1E8, Pattern(5000, 3));
            File.Xattrs["user.note"] = Encoding.ASCII.GetBytes("note-value");
            File.Xattrs["user.binary"] = new byte[] { 1, 2, 3, 4, 5, 0, 255 };
            Fs.Fs.Root.Items.Add(File);

            var Dir = new FDir("/xdir", 5, 6, 0x1E9);
            Dir.Xattrs["user.dir"] = Encoding.ASCII.GetBytes("dir-xattr");
            Dir.Items.Add(new FFile("/xdir/inner", 7, 8, 0x1A4, new byte[0]));
            Fs.Fs.Root.Items.Add(Dir);

            Fs.Fs.Root.Items.Add(new FLink("/short", 0, 0, 0x1FF, ShortTarget));
            Fs.Fs.Root.Items.Add(new FLink("/long", 0, 0, 0x1FF, LongTarget));

            Fs.Fs.Root.Items.Add(new FChar("/char", 0, 0, 0x1B6) { Major = 1, Minor = 3 });
            Fs.Fs.Root.Items.Add(new FBlock("/block", 0, 0, 0x1B6) { Major = 8, Minor = 1 });
            Fs.Fs.Root.Items.Add(new FFifo("/fifo", 0, 0, 0x1A4));
            Fs.Fs.Root.Items.Add(new FSocket("/socket", 0, 0, 0x1A4));

            Fs.Fs.Root.Xattrs["user.root"] = Encoding.ASCII.GetBytes("root-xattr");

            var Builder = new ApfsFsBuilder(Fs.FsSize, "XATTR");
            BaseFsWriter.Populate(Builder, Fs);

            // Sockets are not part of the universal writer walk.
            Builder.Socket("/socket", 0, 0, 0x1A4);

            var Image = Builder.GetFilesystemImage();
            MaybeDump(Image, "xattrs.img");

            var Reader = new ApfsReader(Image);
            Assert.True(Reader.IsComplete);
            Assert.Equal(ShortTarget, Reader.ReadLink("/short"));
            Assert.Equal(LongTarget, Reader.ReadLink("/long"));

            var CharDev = Reader.ReadDevice("/char");
            Assert.Equal(1u, CharDev.Major);
            Assert.Equal(3u, CharDev.Minor);
            var BlockDev = Reader.ReadDevice("/block");
            Assert.Equal(8u, BlockDev.Major);
            Assert.Equal(1u, BlockDev.Minor);

            var Root = Reader.ReadDir("/");
            Assert.Equal(FilesystemItemType.Socket, Entry(Root, "socket").NodeType);
            Assert.Equal(FilesystemItemType.Fifo, Entry(Root, "fifo").NodeType);

            var RootXattrs = Reader.GetRootXattrs();
            Assert.True(RootXattrs.ContainsKey("user.root"));
            Assert.Equal(Encoding.ASCII.GetBytes("root-xattr"), RootXattrs["user.root"]);

            // The reader reports inline xattrs through the universal model.
            var Loaded = new LinuxFilesystem();
            CreatePlugin().GetFilesystemReader(Image).ReadToFs(Loaded);
            var LoadedFile = Loaded.Fs.Root.Items.OfType<FFile>()
                .First(I => I.ShortFilename == "file.bin");
            Assert.Equal(Encoding.ASCII.GetBytes("note-value"), LoadedFile.Xattrs["user.note"]);
        }


        [Fact]
        public void Apfs_WriterLargeXattrs()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 16L << 20;

            var FileContent = Pattern(9000, 31);
            var FileLarge = Pattern(1 << 20, 41);
            var FileSmall = Pattern(10 << 10, 42);
            var DirValue = Pattern(10 << 10, 43);
            var LinkValue = Pattern(10 << 10, 44);
            var RootValue = Pattern(10 << 10, 45);

            var File = new FFile("/big.bin", 1, 2, 0x1A4, FileContent);
            File.Xattrs["user.large"] = FileLarge;
            File.Xattrs["user.note"] = Encoding.ASCII.GetBytes("inline-note");
            File.Xattrs["user.tenk"] = FileSmall;
            Fs.Fs.Root.Items.Add(File);

            var Dir = new FDir("/xdir", 3, 4, 0x1ED);
            Dir.Xattrs["user.tenk"] = DirValue;
            Dir.Items.Add(new FFile("/xdir/inner.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("inner")));
            Fs.Fs.Root.Items.Add(Dir);

            var Link = new FLink("/xlink", 0, 0, 0x1FF, "big.bin");
            Link.Xattrs["user.tenk"] = LinkValue;
            Fs.Fs.Root.Items.Add(Link);

            Fs.Fs.Root.Xattrs["user.tenk"] = RootValue;

            var Builder = new ApfsFsBuilder(Fs.FsSize, "BIGXATTR", 8);
            BaseFsWriter.Populate(Builder, Fs);

            var Image = Builder.GetFilesystemImage();
            MaybeDump(Image, "xattrs-large.img");

            var Reader = new ApfsReader(Image);
            Assert.True(Reader.IsComplete);
            Assert.Equal(FileContent, Reader.Read("/big.bin"));
            Assert.Equal("big.bin", Reader.ReadLink("/xlink"));

            var Root = Reader.ReadDir("/");
            Assert.Equal(FileLarge, Entry(Root, "big.bin").Xattrs["user.large"]);
            Assert.Equal(FileSmall, Entry(Root, "big.bin").Xattrs["user.tenk"]);
            Assert.Equal(Encoding.ASCII.GetBytes("inline-note"),
                Entry(Root, "big.bin").Xattrs["user.note"]);

            Assert.Equal(DirValue, Entry(Root, "xdir").Xattrs["user.tenk"]);
            Assert.Equal("inner", Encoding.ASCII.GetString(Reader.Read("/xdir/inner.txt")));

            var LinkEntry = Entry(Root, "xlink");
            Assert.Equal(LinkValue, LinkEntry.Xattrs["user.tenk"]);
            Assert.False(LinkEntry.Xattrs.ContainsKey("com.apple.fs.symlink"));

            var RootXattrs = Reader.GetRootXattrs();
            Assert.Equal(RootValue, RootXattrs["user.tenk"]);

            // Reader -> universal model -> builder round trip keeps the streams.
            var Reloaded = new LinuxFilesystem();
            CreatePlugin().GetFilesystemReader(Image).ReadToFs(Reloaded);
            Reloaded.FsSize = Fs.FsSize;
            var Rebuilt = BuildPopulated(Reloaded, "BIGXATTR", 8);
            var ReReader = new ApfsReader(Rebuilt);
            Assert.True(ReReader.IsComplete);
            var ReRoot = ReReader.ReadDir("/");
            Assert.Equal(FileLarge, Entry(ReRoot, "big.bin").Xattrs["user.large"]);
            Assert.Equal(FileSmall, Entry(ReRoot, "big.bin").Xattrs["user.tenk"]);
            Assert.Equal(DirValue, Entry(ReRoot, "xdir").Xattrs["user.tenk"]);
            Assert.Equal(LinkValue, Entry(ReRoot, "xlink").Xattrs["user.tenk"]);
            Assert.Equal(RootValue, ReReader.GetRootXattrs()["user.tenk"]);
        }

        [Fact]
        public void Apfs_PluginStorePipelineLargeXattr()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 0;                          // auto-size, xattrs included

            var Content = Pattern(12000, 71);
            var Blob = Pattern(256 << 10, 72);
            var DirBlob = Pattern(12 << 10, 73);
            var LinkBlob = Pattern(10 << 10, 74);

            var File = new FFile("/payload.bin", 10, 20, 0x1A4, Content);
            File.Xattrs["user.blob"] = Blob;
            Fs.Fs.Root.Items.Add(File);

            var Dir = new FDir("/cfg", 0, 0, 0x1ED);
            Dir.Xattrs["user.blob"] = DirBlob;
            Fs.Fs.Root.Items.Add(Dir);

            var Link = new FLink("/plink", 0, 0, 0x1FF, "payload.bin");
            Link.Xattrs["user.blob"] = LinkBlob;
            Fs.Fs.Root.Items.Add(Link);

            var Plugin = CreatePlugin();
            Assert.True(Plugin.TryApplyOption(Fs, "name", "STOREX", out string Error));
            Assert.True(Plugin.TryApplyOption(Fs, "extent-blocks", "16", out Error));
            Assert.True(Plugin.CheckFilesystem(Fs));

            var Writer = Plugin.GetFilesystemWriter(Fs);
            Writer.WriteFs(Fs);
            var Image = Writer.RawStream;
            Assert.NotNull(Image);
            MaybeDump(Image, "plugin-large-xattr.img");

            var Reader = new ApfsReader(Image);
            Assert.True(Reader.IsComplete);
            Assert.Equal("STOREX", Reader.VolumeName);
            Assert.Equal(Content, Reader.Read("/payload.bin"));
            Assert.Equal("payload.bin", Reader.ReadLink("/plink"));

            var Root = Reader.ReadDir("/");
            Assert.Equal(Blob, Entry(Root, "payload.bin").Xattrs["user.blob"]);
            Assert.Equal(DirBlob, Entry(Root, "cfg").Xattrs["user.blob"]);
            Assert.Equal(LinkBlob, Entry(Root, "plink").Xattrs["user.blob"]);

            var Loaded = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Image).ReadToFs(Loaded);
            var LoadedFile = Loaded.Fs.Root.Items.OfType<FFile>()
                .First(I => I.ShortFilename == "payload.bin");
            Assert.Equal(Blob, LoadedFile.Xattrs["user.blob"]);
            var LoadedDir = Loaded.Fs.Root.Items.OfType<FDir>()
                .First(I => I.ShortFilename == "cfg");
            Assert.Equal(DirBlob, LoadedDir.Xattrs["user.blob"]);
        }


        [Fact]
        public void Apfs_WriterManyStreamXattrs()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 16L << 20;

            for (int I = 0; I < 12; I++)
            {
                var Dir = new FDir($"/d{I:D2}", 0, 0, 0x1ED);
                Dir.Xattrs["user.dir"] = Pattern(10 << 10, I);
                var File = new FFile($"/d{I:D2}/f{I:D2}.bin", 0, 0, 0x1A4,
                    Pattern(100, I));
                File.Xattrs["user.a"] = Pattern(10 << 10, 100 + I);
                File.Xattrs["user.b"] = Pattern(40 << 10, 200 + I);
                Dir.Items.Add(File);
                Fs.Fs.Root.Items.Add(Dir);
            }

            // One block per extent stresses the extent records of the streams.
            var Builder = new ApfsFsBuilder(Fs.FsSize, "STRESS", 1);
            BaseFsWriter.Populate(Builder, Fs);
            var Image = Builder.GetFilesystemImage();
            MaybeDump(Image, "xattrs-stress.img");

            var Reader = new ApfsReader(Image);
            Assert.True(Reader.IsComplete);
            var Root = Reader.ReadDir("/");
            for (int I = 0; I < 12; I++)
            {
                var DirEntry = Array.Find(Root, E => E.Path.EndsWith($"/d{I:D2}"));
                Assert.Equal(Pattern(10 << 10, I), DirEntry.Xattrs["user.dir"]);

                var Entries = Reader.ReadDir($"/d{I:D2}");
                Assert.Single(Entries);
                Assert.Equal(Pattern(10 << 10, 100 + I), Entries[0].Xattrs["user.a"]);
                Assert.Equal(Pattern(40 << 10, 200 + I), Entries[0].Xattrs["user.b"]);
            }
        }


        // ------------------------------------------------------------- plugins

        [Fact]
        public void Apfs_PluginStorePipelinePopulated()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 8L << 20;

            var Content = Pattern(300000, 21);
            Fs.Fs.Root.Items.Add(new FFile("/payload.bin", 12, 34, 0x1A4, Content));
            Fs.Fs.Root.Items.Add(new FLink("/plink", 0, 0, 0x1FF, "payload.bin"));
            var Dir = new FDir("/cfg", 0, 0, 0x1ED);
            Dir.Items.Add(new FFile("/cfg/a.conf", 0, 0, 0x180,
                Encoding.ASCII.GetBytes("key=value\n")));
            Fs.Fs.Root.Items.Add(Dir);

            var Plugin = CreatePlugin();
            Assert.True(Plugin.TryApplyOption(Fs, "name", "STORED", out string Error));
            Assert.True(Plugin.TryApplyOption(Fs, "extent-blocks", "32", out Error));
            Assert.Equal("32", Fs.GetFilesystemOption("apfs", "extent-blocks"));
            Assert.True(Plugin.CheckFilesystem(Fs));

            var Writer = Plugin.GetFilesystemWriter(Fs);
            Writer.WriteFs(Fs);
            var Image = Writer.RawStream;
            Assert.NotNull(Image);
            MaybeDump(Image, "plugin-populated.img");

            var Reader = new ApfsReader(Image);
            Assert.Equal("STORED", Reader.VolumeName);
            Assert.Equal(Content, Reader.Read("/payload.bin"));
            Assert.Equal("payload.bin", Reader.ReadLink("/plink"));
            Assert.Equal(Encoding.ASCII.GetBytes("key=value\n"), Reader.Read("/cfg/a.conf"));
            Assert.True(Reader.IsComplete);
        }

        /// <summary>
        /// Full acceptance images (32/64/128 MiB) for external apfsck/content
        /// checks.  Only built when <c>NYA_APFS_LARGE</c> is set, since they are
        /// far too large for the regular fast test run.
        /// </summary>
        [Fact]
        public void Apfs_WriterAcceptanceImages()
        {
            if (Environment.GetEnvironmentVariable("NYA_APFS_LARGE") == null)
                return;

            foreach (long Size in new[] { 32L, 64L, 128L })
            {
                var Fs = new LinuxFilesystem();
                Fs.FsSize = Size << 20;

                var Big = Pattern(8 << 20, (int)Size);
                Fs.Fs.Root.Items.Add(new FFile("/big.bin", 1, 2, 0x1A4, Big));

                var Many = new FDir("/many", 0, 0, 0x1ED);
                for (int I = 0; I < 300; I++)
                    Many.Items.Add(new FFile($"/many/entry{I:D3}.dat", 100, 200, 0x1A4,
                        Pattern(1000 + I, I)));
                Fs.Fs.Root.Items.Add(Many);

                Fs.Fs.Root.Items.Add(new FLink("/short.link", 0, 0, 0x1FF, "big.bin"));
                Fs.Fs.Root.Items.Add(new FLink("/long.link", 0, 0, 0x1FF,
                    "/" + new string('x', 350)));
                Fs.Fs.Root.Items.Add(new FChar("/char1", 0, 0, 0x1B6) { Major = 1, Minor = 3 });
                Fs.Fs.Root.Items.Add(new FBlock("/block8", 0, 0, 0x1B6) { Major = 8, Minor = 1 });
                Fs.Fs.Root.Items.Add(new FFifo("/pipe", 0, 0, 0x1A4));
                Fs.Fs.Root.Items.Add(new FSocket("/sock", 0, 0, 0x1A4));

                var XFile = new FFile("/xattr.bin", 7, 8, 0x1A4, Pattern(4096, 5));
                XFile.Xattrs["user.test"] = Encoding.ASCII.GetBytes("xattr-value");
                XFile.Xattrs["user.tenk"] = Pattern(10 << 10, 91);
                XFile.Xattrs["user.mega"] = Pattern(1 << 20, 92);
                Fs.Fs.Root.Items.Add(XFile);

                var XDir = new FDir("/xattr-dir", 0, 0, 0x1ED);
                XDir.Xattrs["user.tenk"] = Pattern(10 << 10, 93);
                XDir.Xattrs["user.mega"] = Pattern(1 << 20, 94);
                XDir.Items.Add(new FFile("/xattr-dir/inner", 0, 0, 0x1A4, new byte[0]));
                Fs.Fs.Root.Items.Add(XDir);

                var XLink = new FLink("/xattr.link", 0, 0, 0x1FF, "big.bin");
                XLink.Xattrs["user.tenk"] = Pattern(10 << 10, 95);
                XLink.Xattrs["user.mega"] = Pattern(1 << 20, 96);
                Fs.Fs.Root.Items.Add(XLink);

                Fs.Fs.Root.Xattrs["user.tenk"] = Pattern(10 << 10, 97);
                Fs.Fs.Root.Xattrs["user.mega"] = Pattern(1 << 20, 98);

                var Builder = new ApfsFsBuilder(Fs.FsSize, $"ACC{Size}", 4);
                BaseFsWriter.Populate(Builder, Fs);
                Builder.Socket("/sock", 0, 0, 0x1A4);

                var Image = Builder.GetFilesystemImage();
                MaybeDump(Image, $"acc{Size}.img");

                var Reader = new ApfsReader(Image);
                Assert.True(Reader.IsComplete);
                Assert.Equal(Big, Reader.Read("/big.bin"));
                Assert.Equal(300, Reader.ReadDir("/many").Length);
                Assert.Equal("big.bin", Reader.ReadLink("/short.link"));
                Assert.Equal(1u, Reader.ReadDevice("/char1").Major);
                Assert.Equal(3u, Reader.ReadDevice("/char1").Minor);
                Assert.Equal(8u, Reader.ReadDevice("/block8").Major);
                Assert.Equal(1u, Reader.ReadDevice("/block8").Minor);
                Assert.Equal(FilesystemItemType.Socket, Entry(Reader.ReadDir("/"), "sock").NodeType);

                var Entries = Reader.ReadDir("/");
                Assert.Equal(Pattern(10 << 10, 91), Entry(Entries, "xattr.bin").Xattrs["user.tenk"]);
                Assert.Equal(Pattern(1 << 20, 92), Entry(Entries, "xattr.bin").Xattrs["user.mega"]);
                Assert.Equal(Pattern(10 << 10, 93), Entry(Entries, "xattr-dir").Xattrs["user.tenk"]);
                Assert.Equal(Pattern(1 << 20, 94), Entry(Entries, "xattr-dir").Xattrs["user.mega"]);
                Assert.Equal(Pattern(10 << 10, 95), Entry(Entries, "xattr.link").Xattrs["user.tenk"]);
                Assert.Equal(Pattern(1 << 20, 96), Entry(Entries, "xattr.link").Xattrs["user.mega"]);
                Assert.Equal(Pattern(10 << 10, 97), Reader.GetRootXattrs()["user.tenk"]);
                Assert.Equal(Pattern(1 << 20, 98), Reader.GetRootXattrs()["user.mega"]);
            }
        }

        [Fact]
        public void Apfs_PluginStorePipeline()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = TestSize;

            var Plugin = CreatePlugin();
            Assert.Equal(FsType.Apfs, Plugin.FsType);
            Assert.Equal("apfs", Plugin.Format);
            Assert.Equal("APFS", Plugin.DisplayName);
            Assert.Contains("apple-apfs", Plugin.Aliases);
            Assert.True(Plugin.SupportRead);
            Assert.True(Plugin.SupportWrite);
            Assert.True(Plugin.CheckFilesystem(Fs));

            Assert.True(Plugin.TryApplyOption(Fs, "name", "MYVOL", out string Error));
            Assert.Equal("MYVOL", Fs.GetFilesystemOption("apfs", "name"));
            Assert.False(Plugin.TryApplyOption(Fs, "bogus", "x", out Error));
            Assert.Contains("bogus", Error);

            var Writer = Plugin.GetFilesystemWriter(Fs);
            Assert.NotNull(Writer);
            Writer.WriteFs(Fs);

            var Image = Writer.RawStream;
            Assert.NotNull(Image);
            MaybeDump(Image, "store.img");
            Assert.True(ApfsReader.IsApfs(Image));
            Assert.Equal("MYVOL", new ApfsReader(Image).VolumeName);

            var Reader = Plugin.GetFilesystemReader(Image);
            var Loaded = new LinuxFilesystem();
            Reader.ReadToFs(Loaded);
            Assert.Equal(FsType.Apfs, Loaded.FilesystemType);
        }

        [Fact]
        public void Apfs_SplitVolumesRoundTrip()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 16L << 20;

            var Note = Pattern(12000, 3);

            var VolA = new FDir("/VolA", 1, 2, 0x1ED);
            VolA.Xattrs["user.volume"] = Encoding.ASCII.GetBytes("root-a");
            var AFile = new FFile("/VolA/hello.txt", 10, 20, 0x1A4,
                Encoding.ASCII.GetBytes("hello from A"));
            AFile.Xattrs["user.note"] = Note;
            VolA.Items.Add(AFile);
            var ASub = new FDir("/VolA/sub", 0, 0, 0x1F5);
            ASub.Items.Add(new FFile("/VolA/sub/deep.bin", 0, 0, 0x1A4, Pattern(7000, 9)));
            VolA.Items.Add(ASub);
            VolA.Items.Add(new FLink("/VolA/link", 0, 0, 0x1FF, "hello.txt"));
            VolA.Items.Add(new FChar("/VolA/null", 0, 0, 0x1B6) { Major = 1, Minor = 3 });
            Fs.Fs.Root.Items.Add(VolA);

            var VolB = new FDir("/VolB", 3, 4, 0x1ED);
            VolB.Items.Add(new FFile("/VolB/other.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("hello from B")));
            Fs.Fs.Root.Items.Add(VolB);

            var Builder = new ApfsFsBuilder(Fs.FsSize, "", 4, true);
            BaseFsWriter.Populate(Builder, Fs);
            Builder.Socket("/VolA/sock", 0, 0, 0x1A4);

            var Image = Builder.GetFilesystemImage();
            MaybeDump(Image, "split-two.img");

            var Reader = new ApfsReader(Image);
            Assert.True(Reader.IsComplete);
            Assert.Equal(2, Reader.VolumeCount);
            Assert.Equal(new[] { "VolA", "VolB" }, Reader.VolumeNames);

            var Root = Reader.ReadDir("/");
            Assert.Equal(2, Root.Length);
            Assert.All(Root, E => Assert.Equal(FilesystemItemType.Directory, E.NodeType));
            Assert.Equal("/VolA", Entry(Root, "VolA").Path);
            Assert.Equal("/VolB", Entry(Root, "VolB").Path);
            Assert.Equal(Encoding.ASCII.GetBytes("root-a"),
                Entry(Root, "VolA").Xattrs["user.volume"]);

            Assert.Equal(Encoding.ASCII.GetBytes("hello from A"), Reader.Read("/VolA/hello.txt"));
            Assert.Equal(Pattern(7000, 9), Reader.Read("/VolA/sub/deep.bin"));
            Assert.Equal(Encoding.ASCII.GetBytes("hello from B"), Reader.Read("/VolB/other.txt"));
            Assert.Equal("hello.txt", Reader.ReadLink("/VolA/link"));

            var CharDev = Reader.ReadDevice("/VolA/null");
            Assert.NotNull(CharDev);
            Assert.Equal(1u, CharDev.Major);
            Assert.Equal(3u, CharDev.Minor);

            var AEntries = Reader.ReadDir("/VolA");
            Assert.Equal(Encoding.ASCII.GetBytes("hello from A"),
                Reader.Read(Entry(AEntries, "hello.txt").Path));
            Assert.Equal(Note, Entry(AEntries, "hello.txt").Xattrs["user.note"]);
            Assert.Equal(FilesystemItemType.Socket, Entry(AEntries, "sock").NodeType);
            Assert.Equal(5, AEntries.Length);

            Assert.Single(Reader.ReadDir("/VolB"));

            // Synthetic container root is mode 0755.
            Assert.True(Reader.TryGetRootFsItem(out uint User, out uint Group, out uint Mode));
            Assert.Equal(0u, User);
            Assert.Equal(0u, Group);
            Assert.Equal(0x1EDu, Mode);
            Assert.Equal("apfs:container", Reader.GetDirectoryIdentity("/"));
            Assert.NotEqual(Reader.GetDirectoryIdentity("/VolA"),
                Reader.GetDirectoryIdentity("/VolB"));

            // Reader -> universal model -> split builder round trip.
            var Plugin = CreatePlugin();
            var Reloaded = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Image).ReadToFs(Reloaded);
            Assert.Equal(FilesystemItemType.Directory,
                Reloaded.Fs.Root.Items.First(I => I.ShortFilename == "VolA").ItemType);
            Reloaded.FsSize = Fs.FsSize;
            var Rebuilt = BuildSplit(Reloaded, "", 4);
            var ReReader = new ApfsReader(Rebuilt);
            Assert.True(ReReader.IsComplete);
            Assert.Equal(2, ReReader.VolumeCount);
            Assert.Equal(Encoding.ASCII.GetBytes("hello from A"), ReReader.Read("/VolA/hello.txt"));
            Assert.Equal(Pattern(7000, 9), ReReader.Read("/VolA/sub/deep.bin"));
            Assert.Equal("hello.txt", ReReader.ReadLink("/VolA/link"));
            Assert.Equal(Note, Entry(ReReader.ReadDir("/VolA"), "hello.txt").Xattrs["user.note"]);
            Assert.Equal(Encoding.ASCII.GetBytes("root-a"),
                Entry(ReReader.ReadDir("/"), "VolA").Xattrs["user.volume"]);
        }

        [Fact]
        public void Apfs_SplitVolumesThreeVolumes()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 32L << 20;

            for (int I = 0; I < 3; I++)
            {
                var Dir = new FDir($"/Vol{I}", (uint)I, (uint)I, 0x1ED);
                for (int J = 0; J < 20; J++)
                    Dir.Items.Add(new FFile($"/Vol{I}/file{J:D2}.dat", 0, 0, 0x1A4,
                        Pattern(1000 + J, I * 31 + J)));
                Fs.Fs.Root.Items.Add(Dir);
            }

            var Image = BuildSplit(Fs, "", 8);
            MaybeDump(Image, "split-three.img");

            var Reader = new ApfsReader(Image);
            Assert.True(Reader.IsComplete);
            Assert.Equal(3, Reader.VolumeCount);
            Assert.Equal(new[] { "Vol0", "Vol1", "Vol2" }, Reader.VolumeNames);
            Assert.Equal(3, Reader.ReadDir("/").Length);

            for (int I = 0; I < 3; I++)
            {
                Assert.Equal(20, Reader.ReadDir($"/Vol{I}").Length);
                for (int J = 0; J < 20; J += 7)
                    Assert.Equal(Pattern(1000 + J, I * 31 + J),
                        Reader.Read($"/Vol{I}/file{J:D2}.dat"));
            }
        }

        [Fact]
        public void Apfs_SplitVolumesEmptyVolume()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 4L << 20;

            var Full = new FDir("/Full", 0, 0, 0x1ED);
            Full.Items.Add(new FFile("/Full/a.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("a")));
            Fs.Fs.Root.Items.Add(Full);
            Fs.Fs.Root.Items.Add(new FDir("/Empty", 0, 0, 0x1ED));

            var Image = BuildSplit(Fs);
            MaybeDump(Image, "split-empty.img");
            var Reader = new ApfsReader(Image);
            Assert.True(Reader.IsComplete);
            Assert.Equal(2, Reader.VolumeCount);
            Assert.Single(Reader.ReadDir("/Full"));
            Assert.Equal(Encoding.ASCII.GetBytes("a"), Reader.Read("/Full/a.txt"));

            // An empty volume still exposes its synthetic root/private-dir
            // records, just like an empty single-volume container.
            var Empty = Reader.ReadDir("/Empty");
            Assert.NotNull(Empty);
            Assert.Contains(Empty, E => E.Path == "/Empty/root");
            Assert.Contains(Empty, E => E.Path == "/Empty/private-dir");
            Assert.Null(Reader.Read("/Empty/root"));
        }

        [Fact]
        public void Apfs_SplitVolumesLabels()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 8L << 20;

            // A 256-byte directory name is truncated to a 255-byte label; the
            // following 255-byte name then collides and falls back to volumeN.
            string Long = new string('X', 255);
            string Longer = new string('X', 256);
            Fs.Fs.Root.Items.Add(new FDir("/" + Long, 0, 0, 0x1ED));
            Fs.Fs.Root.Items.Add(new FDir("/" + Longer, 0, 0, 0x1ED));

            var Image = BuildSplit(Fs);
            var Reader = new ApfsReader(Image);
            Assert.True(Reader.IsComplete);
            Assert.Equal(2, Reader.VolumeCount);
            Assert.Equal(Long, Reader.VolumeNames[0]);
            Assert.Equal(255, Encoding.UTF8.GetByteCount(Reader.VolumeNames[0]));
            Assert.Equal("volume2", Reader.VolumeNames[1]);

            // A blank directory name falls back to volumeN as well.
            var Blank = new LinuxFilesystem();
            Blank.FsSize = 4L << 20;
            Blank.Fs.Root.Items.Add(new FDir("/   ", 0, 0, 0x1ED));
            Blank.Fs.Root.Items.Add(new FDir("/Data", 0, 0, 0x1ED));

            var BlankImage = BuildSplit(Blank);
            var BlankReader = new ApfsReader(BlankImage);
            Assert.Equal(2, BlankReader.VolumeCount);
            Assert.Equal(new[] { "volume1", "Data" }, BlankReader.VolumeNames);
        }

        [Fact]
        public void Apfs_SplitVolumesRejectsRootFiles()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 4L << 20;
            Fs.Fs.Root.Items.Add(new FDir("/VolA", 0, 0, 0x1ED));
            Fs.Fs.Root.Items.Add(new FFile("/stray.bin", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("stray")));

            Assert.False(new ApfsFsBuilder(Fs.FsSize, "", 0, true).CheckFilesystem(Fs));

            var Plugin = CreatePlugin();
            Assert.True(Plugin.TryApplyOption(Fs, "split-volumes", "true", out string Error));
            Assert.False(Plugin.CheckFilesystem(Fs));

            // A symlink/device at the container root is rejected the same way.
            var Link = new LinuxFilesystem();
            Link.FsSize = 4L << 20;
            Link.Fs.Root.Items.Add(new FDir("/VolA", 0, 0, 0x1ED));
            Link.Fs.Root.Items.Add(new FLink("/stray.link", 0, 0, 0x1FF, "VolA"));
            Assert.False(new ApfsFsBuilder(Link.FsSize, "", 0, true).CheckFilesystem(Link));
        }

        [Fact]
        public void Apfs_SplitVolumesDisabledByDefault()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 4L << 20;
            var Dir = new FDir("/data", 0, 0, 0x1ED);
            Dir.Items.Add(new FFile("/data/file.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("content")));
            Fs.Fs.Root.Items.Add(Dir);

            var Image = BuildPopulated(Fs, "SINGLE");
            var Reader = new ApfsReader(Image);
            Assert.Equal(1, Reader.VolumeCount);
            Assert.Equal("SINGLE", Reader.VolumeName);
            Assert.Equal(Encoding.ASCII.GetBytes("content"), Reader.Read("/data/file.txt"));
            Assert.Equal(FilesystemItemType.Directory, Entry(Reader.ReadDir("/"), "data").NodeType);

            // The plugin option defaults to false and keeps a single volume.
            var Plugin = CreatePlugin();
            Assert.False(Plugin.TryApplyOption(Fs, "split-volumes", "maybe", out _));
            Assert.True(Plugin.TryApplyOption(Fs, "split-volumes", "false", out _));
            Assert.True(Plugin.CheckFilesystem(Fs));
            var Writer = Plugin.GetFilesystemWriter(Fs);
            Writer.WriteFs(Fs);
            Assert.Equal(1, new ApfsReader(Writer.RawStream).VolumeCount);
        }

        [Fact]
        public void Apfs_PluginStoreSplitVolumes()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 8L << 20;

            var System = new FDir("/System", 0, 0, 0x1ED);
            System.Items.Add(new FFile("/System/os.img", 0, 0, 0x1A4, Pattern(200000, 1)));
            System.Items.Add(new FLink("/System/current", 0, 0, 0x1FF, "os.img"));
            Fs.Fs.Root.Items.Add(System);

            var Data = new FDir("/Data", 0, 0, 0x1ED);
            var Blob = new FFile("/Data/blob.bin", 0, 0, 0x1A4, Pattern(3000, 2));
            Blob.Xattrs["user.blob"] = Pattern(9000, 3);
            Data.Items.Add(Blob);
            Fs.Fs.Root.Items.Add(Data);

            var Plugin = CreatePlugin();
            Assert.True(Plugin.TryApplyOption(Fs, "split-volumes", "true", out string Error));
            Assert.Equal("true", Fs.GetFilesystemOption("apfs", "split-volumes"));
            Assert.True(Plugin.CheckFilesystem(Fs));

            var Writer = Plugin.GetFilesystemWriter(Fs);
            Writer.WriteFs(Fs);
            var Image = Writer.RawStream;
            Assert.NotNull(Image);
            MaybeDump(Image, "plugin-split.img");

            var Reader = new ApfsReader(Image);
            Assert.True(Reader.IsComplete);
            Assert.Equal(2, Reader.VolumeCount);
            Assert.Equal(new[] { "System", "Data" }, Reader.VolumeNames);
            Assert.Equal(Pattern(200000, 1), Reader.Read("/System/os.img"));
            Assert.Equal("os.img", Reader.ReadLink("/System/current"));
            Assert.Equal(Pattern(3000, 2), Reader.Read("/Data/blob.bin"));
            Assert.Equal(Pattern(9000, 3),
                Entry(Reader.ReadDir("/Data"), "blob.bin").Xattrs["user.blob"]);

            // Universal model round trip through the plugin.
            var Loaded = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Image).ReadToFs(Loaded);
            Assert.Equal(2, Loaded.Fs.Root.Items.Count(I => I.ItemType == FilesystemItemType.Directory));

            // Auto-sized split container (FsSize = 0) reserves per-volume metadata.
            var Auto = new LinuxFilesystem();
            Auto.FsSize = 0;
            for (int I = 0; I < 3; I++)
            {
                var Dir = new FDir($"/V{I}", 0, 0, 0x1ED);
                Dir.Items.Add(new FFile($"/V{I}/f.txt", 0, 0, 0x1A4,
                    Encoding.ASCII.GetBytes($"v{I}")));
                Auto.Fs.Root.Items.Add(Dir);
            }

            Assert.True(Plugin.TryApplyOption(Auto, "split-volumes", "true", out Error));
            Assert.True(Plugin.CheckFilesystem(Auto));
            var AutoWriter = Plugin.GetFilesystemWriter(Auto);
            AutoWriter.WriteFs(Auto);
            var AutoReader = new ApfsReader(AutoWriter.RawStream);
            Assert.Equal(3, AutoReader.VolumeCount);
            for (int I = 0; I < 3; I++)
                Assert.Equal(Encoding.ASCII.GetBytes($"v{I}"), AutoReader.Read($"/V{I}/f.txt"));
        }

        [Fact]
        public void Apfs_StoreViaPipelineSplitVolumes()
        {
            var Previous = NyaFs.ImageFormat.Plugins.PluginHost.Current;
            var Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "nyafs_apfs_split_pipeline.img");
            try
            {
                var Fs = new LinuxFilesystem();
                Fs.FsSize = 8L << 20;

                var A = new FDir("/VolA", 0, 0, 0x1ED);
                A.Items.Add(new FFile("/VolA/a.txt", 0, 0, 0x1A4,
                    Encoding.ASCII.GetBytes("pipeline A")));
                Fs.Fs.Root.Items.Add(A);

                var B = new FDir("/VolB", 0, 0, 0x1ED);
                B.Items.Add(new FLink("/VolB/link", 0, 0, 0x1FF, "a.txt"));
                B.Items.Add(new FFile("/VolB/b.bin", 0, 0, 0x1A4, Pattern(4096, 5)));
                Fs.Fs.Root.Items.Add(B);

                var Parser = new NyaFs.Processor.Scripting.ScriptParser(
                    new NyaFs.Processor.Scripting.ScriptBaseAll());
                var Proc = new NyaFs.Processor.ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(
                    new NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins.ApfsFilesystemPlugin());
                Proc.SetFs(Fs);

                Proc.Process(Parser.ParseScript("t", new[]
                {
                    "set ramfs apfs.split-volumes true",
                    "store \"" + Path + "\" ramfs apfs"
                }));

                var Data = File.ReadAllBytes(Path);
                var Reader = new ApfsReader(Data);
                Assert.True(Reader.IsComplete);
                Assert.Equal(2, Reader.VolumeCount);
                Assert.Equal(Encoding.ASCII.GetBytes("pipeline A"), Reader.Read("/VolA/a.txt"));
                Assert.Equal(Pattern(4096, 5), Reader.Read("/VolB/b.bin"));
            }
            finally
            {
                NyaFs.ImageFormat.Plugins.PluginHost.SetCurrent(Previous);
                if (File.Exists(Path))
                    File.Delete(Path);
            }
        }

        /// <summary>
        /// Multi-volume acceptance images for external apfsck/content checks.
        /// Only built when <c>NYA_APFS_LARGE</c> is set.
        /// </summary>
        [Fact]
        public void Apfs_WriterMultiVolumeAcceptanceImages()
        {
            if (Environment.GetEnvironmentVariable("NYA_APFS_LARGE") == null)
                return;

            foreach (long Size in new[] { 32L, 64L, 128L })
            {
                var Fs = new LinuxFilesystem();
                Fs.FsSize = Size << 20;

                for (int V = 0; V < 2; V++)
                {
                    var Dir = new FDir($"/Vol{V}", (uint)V, (uint)V, 0x1ED);
                    Dir.Xattrs["user.vol"] = Encoding.ASCII.GetBytes($"vol-{V}");

                    Dir.Items.Add(new FFile($"/Vol{V}/big.bin", 1, 2, 0x1A4,
                        Pattern(4 << 20, V + 1)));
                    Dir.Items.Add(new FLink($"/Vol{V}/link", 0, 0, 0x1FF, "big.bin"));
                    Dir.Items.Add(new FChar($"/Vol{V}/char", 0, 0, 0x1B6) { Major = 1, Minor = 3 });
                    Dir.Items.Add(new FFifo($"/Vol{V}/fifo", 0, 0, 0x1A4));

                    var Many = new FDir($"/Vol{V}/many", 0, 0, 0x1ED);
                    for (int I = 0; I < 200; I++)
                        Many.Items.Add(new FFile($"/Vol{V}/many/e{I:D3}.dat", 0, 0, 0x1A4,
                            Pattern(500 + I, V * 1000 + I)));
                    Dir.Items.Add(Many);

                    var X = new FFile($"/Vol{V}/xattr.bin", 0, 0, 0x1A4, Pattern(2000, V + 7));
                    X.Xattrs["user.small"] = Encoding.ASCII.GetBytes("value");
                    X.Xattrs["user.large"] = Pattern(300 << 10, V + 9);
                    Dir.Items.Add(X);

                    Fs.Fs.Root.Items.Add(Dir);
                }

                var Builder = new ApfsFsBuilder(Fs.FsSize, "", 4, true);
                BaseFsWriter.Populate(Builder, Fs);
                var Image = Builder.GetFilesystemImage();
                MaybeDump(Image, $"split-{Size}.img");

                var Reader = new ApfsReader(Image);
                Assert.True(Reader.IsComplete);
                Assert.Equal(2, Reader.VolumeCount);
                for (int V = 0; V < 2; V++)
                {
                    Assert.Equal(Pattern(4 << 20, V + 1), Reader.Read($"/Vol{V}/big.bin"));
                    Assert.Equal(200, Reader.ReadDir($"/Vol{V}/many").Length);
                    Assert.Equal("big.bin", Reader.ReadLink($"/Vol{V}/link"));
                    Assert.Equal(1u, Reader.ReadDevice($"/Vol{V}/char").Major);
                    Assert.Equal(Pattern(300 << 10, V + 9),
                        Entry(Reader.ReadDir($"/Vol{V}"), "xattr.bin").Xattrs["user.large"]);
                }
            }
        }

        /// <summary>
        /// A three-volume container for apfsck.  apfsck enforces
        /// <c>nx_max_file_systems = ceil(size / 512 MiB)</c> and rejects volume
        /// indices above it, so three volumes need a container larger than
        /// 512 MiB (32/64/128 MiB containers may only hold two).
        /// Only built when <c>NYA_APFS_LARGE</c> is set.
        /// </summary>
        [Fact]
        public void Apfs_WriterThreeVolumeAcceptanceImage()
        {
            if (Environment.GetEnvironmentVariable("NYA_APFS_LARGE") == null)
                return;

            var Fs = new LinuxFilesystem();
            Fs.FsSize = 520L << 20;

            for (int V = 0; V < 3; V++)
            {
                var Dir = new FDir($"/Vol{V}", (uint)V, (uint)V, 0x1ED);
                Dir.Xattrs["user.vol"] = Encoding.ASCII.GetBytes($"vol-{V}");

                var Files = new FDir($"/Vol{V}/files", 0, 0, 0x1ED);
                for (int I = 0; I < 50; I++)
                    Files.Items.Add(new FFile($"/Vol{V}/files/f{I:D2}.bin", 0, 0, 0x1A4,
                        Pattern(2000 + I, V * 100 + I)));
                Dir.Items.Add(Files);
                Dir.Items.Add(new FLink($"/Vol{V}/link", 0, 0, 0x1FF, "files/f00.bin"));

                var X = new FFile($"/Vol{V}/x.bin", 0, 0, 0x1A4, Pattern(1000, V + 3));
                X.Xattrs["user.tenk"] = Pattern(10 << 10, V + 5);
                Dir.Items.Add(X);

                Fs.Fs.Root.Items.Add(Dir);
            }

            var Builder = new ApfsFsBuilder(Fs.FsSize, "", 4, true);
            BaseFsWriter.Populate(Builder, Fs);
            var Image = Builder.GetFilesystemImage();
            MaybeDump(Image, "split3-520.img");

            var Reader = new ApfsReader(Image);
            Assert.True(Reader.IsComplete);
            Assert.Equal(3, Reader.VolumeCount);
            for (int V = 0; V < 3; V++)
            {
                Assert.Equal(50, Reader.ReadDir($"/Vol{V}/files").Length);
                Assert.Equal("files/f00.bin", Reader.ReadLink($"/Vol{V}/link"));
                Assert.Equal(Pattern(10 << 10, V + 5),
                    Entry(Reader.ReadDir($"/Vol{V}"), "x.bin").Xattrs["user.tenk"]);
            }
        }

        [Fact]
        public void Apfs_PluginDetectFromFixture()
        {
            var Data = ReadFixture("apfs-empty-1m.img.gz");
            if (Data == null)
                return;

            var Plugin = FilesystemDetector.DetectFilesystemPlugin(Data);
            Assert.NotNull(Plugin);
            Assert.Equal(FsType.Apfs, Plugin.FsType);
            Assert.Equal("APFS", FilesystemDetector.GetFilesystemType(FsType.Apfs));

            var Loaded = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Data).ReadToFs(Loaded);
            Assert.Equal(FsType.Apfs, Loaded.FilesystemType);
            Assert.Contains(Loaded.Fs.Root.Items, I => I.ShortFilename == "private-dir");
        }
    }
}
