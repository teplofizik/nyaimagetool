using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.Filesystem.Reiserfs;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Types;
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Xunit;
using FBlock = NyaFs.Filesystem.Universal.Items.Block;
using FChar = NyaFs.Filesystem.Universal.Items.Char;
using FDir = NyaFs.Filesystem.Universal.Items.Dir;
using FFile = NyaFs.Filesystem.Universal.Items.File;
using FFifo = NyaFs.Filesystem.Universal.Items.Fifo;
using FLink = NyaFs.Filesystem.Universal.Items.SymLink;
using FSocket = NyaFs.Filesystem.Universal.Items.Socket;

namespace NyaFsTests
{
    public class ReiserfsTests
    {
        private const long TestSize = 64L << 20;

        private static byte[] ReadFixture(string Name)
        {
            var Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "reiserfs", Name);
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

        /// <summary>Optionally dump generated images for external reiserfsck runs.</summary>
        private static void MaybeDump(byte[] Data, string Name)
        {
            var Dir = Environment.GetEnvironmentVariable("NYA_REISERFS_DUMP");
            if (string.IsNullOrEmpty(Dir))
                return;

            Directory.CreateDirectory(Dir);
            File.WriteAllBytes(System.IO.Path.Combine(Dir, Name), Data);
        }

        private static byte[] Pattern(int Length) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * 37 + 13) & 0xFF)).ToArray();

        private static byte[] Pattern64(long Length)
        {
            var Res = new byte[Length];
            for (long I = 0; I < Length; I++)
                Res[I] = (byte)((I * 37 + 13) & 0xFF);

            return Res;
        }

        /// <summary>
        /// Populate the builder directly so every supported item type (including
        /// sockets, which BaseFsWriter does not forward) is exercised.
        /// </summary>
        private static void Populate(ReiserfsFsBuilder Builder, NyaFs.Filesystem.Universal.Items.Dir Dir)
        {
            Builder.Directory(Dir.Filename, Dir.User, Dir.Group, Dir.Mode);

            foreach (var Item in Dir.Items)
            {
                switch (Item.ItemType)
                {
                    case FilesystemItemType.Directory:
                        Populate(Builder, (FDir)Item);
                        break;
                    case FilesystemItemType.File:
                        Builder.File(Item.Filename, ((FFile)Item).Content, Item.User, Item.Group, Item.Mode);
                        break;
                    case FilesystemItemType.SymLink:
                        Builder.SymLink(Item.Filename, ((FLink)Item).Target, Item.User, Item.Group, Item.Mode);
                        break;
                    case FilesystemItemType.Character:
                        Builder.Char(Item.Filename, ((FChar)Item).Major, ((FChar)Item).Minor,
                            Item.User, Item.Group, Item.Mode);
                        break;
                    case FilesystemItemType.Block:
                        Builder.Block(Item.Filename, ((FBlock)Item).Major, ((FBlock)Item).Minor,
                            Item.User, Item.Group, Item.Mode);
                        break;
                    case FilesystemItemType.Fifo:
                        Builder.Fifo(Item.Filename, Item.User, Item.Group, Item.Mode);
                        break;
                    case FilesystemItemType.Socket:
                        Builder.Socket(Item.Filename, Item.User, Item.Group, Item.Mode);
                        break;
                }
            }
        }

        private static byte[] Build(LinuxFilesystem Fs, string Label = "NYATEST")
        {
            var Builder = new ReiserfsFsBuilder(Fs.FsSize, Label);
            Populate(Builder, Fs.Fs.Root);
            return Builder.GetFilesystemImage();
        }

        private static byte[] BuildViaBaseWriter(LinuxFilesystem Fs, string Label = "NYATEST")
        {
            var Writer = new NyaFs.ImageFormat.Elements.Fs.Writer.BaseFsWriter(
                new ReiserfsFsBuilder(Fs.FsSize, Label));
            Writer.WriteFs(Fs);
            return Writer.RawStream;
        }

        private static LinuxFilesystem Tree()
        {
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Mode = 0x1ED;

            Fs.Fs.Root.Items.Add(new FFile("hello.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("hello reiserfs")));
            Fs.Fs.Root.Items.Add(new FFile("empty.txt", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(new FFile("one.bin", 7, 9, 0x1A4, new byte[] { 0x42 }));
            Fs.Fs.Root.Items.Add(new FFile("block.bin", 0, 0, 0x1A4, Pattern(4096)));
            Fs.Fs.Root.Items.Add(new FFile("big.bin", 0, 0, 0x1A4, Pattern64(3 * 1024 * 1024 + 17)));

            var Dir = new FDir("dir", 0, 0, 0x1ED);
            Dir.Items.Add(new FFile("dir/a.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("aaa")));
            Dir.Items.Add(new FFile("dir/b.txt", 1000, 1000, 0x1E8, Encoding.ASCII.GetBytes("bbb")));
            Fs.Fs.Root.Items.Add(Dir);

            var Nested = new FDir("dir/nested", 0, 0, 0x1ED);
            Nested.Items.Add(new FFile("dir/nested/deep.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("deep")));
            Dir.Items.Add(Nested);

            Fs.Fs.Root.Items.Add(new FDir("emptydir", 0, 0, 0x1ED));
            Fs.Fs.Root.Items.Add(new FFile(new string('n', 200), 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("long")));

            Fs.Fs.Root.Items.Add(new FLink("link", 0, 0, 0x1FF, "hello.txt"));
            Fs.Fs.Root.Items.Add(new FLink("longlink", 0, 0, 0x1FF,
                string.Join("/", Enumerable.Repeat("target-segment", 40))));

            var Char = new FChar("console", 0, 0, 0x1B6) { Major = 1, Minor = 3 };
            Fs.Fs.Root.Items.Add(Char);
            var Block = new FBlock("disk", 0, 0, 0x1B6) { Major = 8, Minor = 1 };
            Fs.Fs.Root.Items.Add(Block);
            Fs.Fs.Root.Items.Add(new FFifo("fifo", 0, 0, 0x1A4));
            Fs.Fs.Root.Items.Add(new FSocket("sock", 0, 0, 0x1A4));

            var Many = new FDir("many", 0, 0, 0x1ED);
            for (int I = 0; I < 320; I++)
                Many.Items.Add(new FFile("many/file-" + I.ToString("D3") + ".txt", 0, 0, 0x1A4,
                    Encoding.ASCII.GetBytes("payload " + I)));
            Fs.Fs.Root.Items.Add(Many);

            return Fs;
        }

        private static void CheckTree(ReiserfsReader Reader, bool ExpectSocket = true)
        {
            Assert.Equal("hello reiserfs", Encoding.ASCII.GetString(Reader.Read("/hello.txt")));
            Assert.Empty(Reader.Read("/empty.txt"));
            Assert.Equal(new byte[] { 0x42 }, Reader.Read("/one.bin"));
            Assert.Equal(Pattern(4096), Reader.Read("/block.bin"));
            Assert.Equal(Pattern64(3 * 1024 * 1024 + 17), Reader.Read("/big.bin"));
            Assert.Equal("aaa", Encoding.ASCII.GetString(Reader.Read("/dir/a.txt")));
            Assert.Equal("bbb", Encoding.ASCII.GetString(Reader.Read("/dir/b.txt")));
            Assert.Equal("deep", Encoding.ASCII.GetString(Reader.Read("/dir/nested/deep.txt")));
            Assert.Equal("long", Encoding.ASCII.GetString(
                Reader.Read("/" + new string('n', 200))));

            Assert.Equal("hello.txt", Reader.ReadLink("/link"));
            Assert.Equal(string.Join("/", Enumerable.Repeat("target-segment", 40)),
                Reader.ReadLink("/longlink"));

            var Char = Reader.ReadDevice("/console");
            Assert.Equal(1u, Char.Major);
            Assert.Equal(3u, Char.Minor);
            var Block = Reader.ReadDevice("/disk");
            Assert.Equal(8u, Block.Major);
            Assert.Equal(1u, Block.Minor);

            Assert.Equal(FilesystemItemType.Fifo,
                Reader.ReadDir("/").Single(E => E.Path == "/fifo").NodeType);
            if (ExpectSocket)
                Assert.Equal(FilesystemItemType.Socket,
                    Reader.ReadDir("/").Single(E => E.Path == "/sock").NodeType);
            else
                Assert.DoesNotContain(Reader.ReadDir("/"), E => E.Path == "/sock");

            Assert.Equal(320, Reader.ReadDir("/many").Length);
            Assert.Equal("payload 319",
                Encoding.ASCII.GetString(Reader.Read("/many/file-319.txt")));

            var Root = Reader.ReadDir("/");
            Assert.Contains(Root, E => E.Path == "/dir" && E.NodeType == FilesystemItemType.Directory);
            Assert.Equal(3, Reader.ReadDir("/dir").Length);
            Assert.Empty(Reader.ReadDir("/emptydir"));

            var One = Root.Single(E => E.Path == "/one.bin");
            Assert.Equal(7u, One.User);
            Assert.Equal(9u, One.Group);
            Assert.Equal(0x1A4u, One.Mode);

            Assert.True(Reader.TryGetRootFsItem(out uint RootUser, out uint RootGroup, out uint RootMode));
            Assert.Equal(0u, RootUser);
            Assert.Equal(0x1EDu, RootMode);

            Assert.True(Reader.IsComplete);
        }

        // ------------------------------------------------------------- writer

        [Fact]
        public void Reiserfs_WriterRoundTrip()
        {
            var Fs = Tree();
            Fs.FsSize = TestSize;

            var Builder = new ReiserfsFsBuilder(Fs.FsSize, "NYATEST");
            Assert.True(Builder.CheckFilesystem(Fs));

            var Data = Build(Fs);
            MaybeDump(Data, "roundtrip.img");
            Assert.Equal(TestSize, Data.LongLength);
            Assert.True(ReiserfsReader.IsReiserfs(Data));
            Assert.Equal("ReIsEr2Fs", Encoding.ASCII.GetString(Data, 64 * 1024 + 52, 9));

            var Reader = new ReiserfsReader(Data);
            Assert.Equal("NYATEST", Reader.VolumeName);
            Assert.Equal(4096, Reader.BlockSizeValue);
            Assert.Equal(TestSize / 4096, Reader.BlockCount);
            CheckTree(Reader);
        }

        [Fact]
        public void Reiserfs_WriterEmptyFilesystem()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = ReiserfsFsBuilder.MinimumBytes;

            var Builder = new ReiserfsFsBuilder(Fs.FsSize, "EMPTY");
            Assert.True(Builder.CheckFilesystem(Fs));
            var Data = Build(Fs, "EMPTY");
            MaybeDump(Data, "empty.img");

            Assert.Equal(ReiserfsFsBuilder.MinimumBytes, Data.LongLength);
            var Reader = new ReiserfsReader(Data);
            Assert.Equal("EMPTY", Reader.VolumeName);
            Assert.Empty(Reader.ReadDir("/"));
            Assert.Equal(2, Reader.TreeHeightValue);
            Assert.True(Reader.IsComplete);
        }

        [Fact]
        public void Reiserfs_WriterMinimumSize()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 0;

            var Data = Build(Fs, "AUTO");
            Assert.True(Data.LongLength >= ReiserfsFsBuilder.MinimumBytes);
            Assert.Equal(0, Data.LongLength % 4096);
            Assert.True(ReiserfsReader.IsReiserfs(Data));
            Assert.Equal("AUTO", new ReiserfsReader(Data).VolumeName);
        }

        [Fact]
        public void Reiserfs_WriterNestedDirectories()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = TestSize;

            FDir Parent = Fs.Fs.Root;
            string BasePath = "";
            for (int Depth = 0; Depth < 12; Depth++)
            {
                BasePath = (BasePath.Length == 0 ? "" : BasePath + "/") + "level" + Depth;
                var Dir = new FDir(BasePath, 0, 0, 0x1ED);
                Parent.Items.Add(Dir);
                Parent = Dir;
            }

            Parent.Items.Add(new FFile(BasePath + "/" + new string('x', 30), 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("bottom")));

            var Data = Build(Fs, "NESTED");
            var Reader = new ReiserfsReader(Data);

            string Path = "/" + string.Join("/", Enumerable.Range(0, 12).Select(I => "level" + I));
            Assert.Equal("bottom", Encoding.ASCII.GetString(Reader.Read(Path + "/" + new string('x', 30))));
            Assert.Equal(12, CountDepth(Reader, "/"));
            Assert.True(Reader.IsComplete);
        }

        private static int CountDepth(ReiserfsReader Reader, string Path)
        {
            var Entries = Reader.ReadDir(Path);
            if (Entries == null)
                return 0;

            int Best = 0;
            foreach (var E in Entries)
                if (E.NodeType == FilesystemItemType.Directory)
                    Best = Math.Max(Best, 1 + CountDepth(Reader, E.Path));

            return Best;
        }

        [Fact]
        public void Reiserfs_WriterLargeDirectory()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = TestSize;

            var Many = new FDir("many", 0, 0, 0x1ED);
            for (int I = 0; I < 777; I++)
                Many.Items.Add(new FFile("many/entry-" + I.ToString("D4"), 0, 0, 0x1A4,
                    Encoding.ASCII.GetBytes("v" + I)));
            Fs.Fs.Root.Items.Add(Many);

            var Data = Build(Fs, "MANY");
            MaybeDump(Data, "many.img");
            var Reader = new ReiserfsReader(Data);

            Assert.Equal(777, Reader.ReadDir("/many").Length);
            Assert.Equal("v776", Encoding.ASCII.GetString(Reader.Read("/many/entry-0776")));
            Assert.True(Reader.IsComplete);
        }

        [Fact]
        public void Reiserfs_WriterMultiMegabyteFile()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 128L << 20;

            var Huge = Pattern64(11L * 1024 * 1024 + 123);
            Fs.Fs.Root.Items.Add(new FFile("huge.bin", 0, 0, 0x1A4, Huge));

            var Data = Build(Fs, "HUGE");
            MaybeDump(Data, "huge.img");
            var Reader = new ReiserfsReader(Data);

            Assert.Equal(Huge, Reader.Read("/huge.bin"));
            Assert.True(Reader.IsComplete);
        }

        [Fact]
        public void Reiserfs_WriterSymlinksDevices()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = TestSize;

            Fs.Fs.Root.Items.Add(new FLink("short", 0, 0, 0x1FF, "target"));
            Fs.Fs.Root.Items.Add(new FLink("long", 0, 0, 0x1FF,
                string.Join("/", Enumerable.Repeat("segment", 120))));
            Fs.Fs.Root.Items.Add(new FChar("chr", 0, 0, 0x1B6) { Major = 1, Minor = 3 });
            Fs.Fs.Root.Items.Add(new FBlock("blk", 0, 0, 0x1B6) { Major = 8, Minor = 1 });
            Fs.Fs.Root.Items.Add(new FFifo("fifo", 0, 0, 0x1A4));

            var Data = Build(Fs, "SPECIAL");
            var Reader = new ReiserfsReader(Data);

            Assert.Equal("target", Reader.ReadLink("/short"));
            Assert.Equal(string.Join("/", Enumerable.Repeat("segment", 120)), Reader.ReadLink("/long"));
            Assert.Equal(1u, Reader.ReadDevice("/chr").Major);
            Assert.Equal(3u, Reader.ReadDevice("/chr").Minor);
            Assert.Equal(8u, Reader.ReadDevice("/blk").Major);
            Assert.Equal(1u, Reader.ReadDevice("/blk").Minor);
            Assert.Equal(FilesystemItemType.Fifo,
                Reader.ReadDir("/").Single(E => E.Path == "/fifo").NodeType);
            Assert.True(Reader.IsComplete);
        }

        [Fact]
        public void Reiserfs_WriterRejectsUnsupported()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = TestSize;
            Fs.Fs.Root.Items.Add(new FDir(new string('d', 300), 0, 0, 0x1ED));
            Assert.False(new ReiserfsFsBuilder(Fs.FsSize, "BAD").CheckFilesystem(Fs));

            var Fs2 = new LinuxFilesystem();
            Fs2.FsSize = TestSize;
            Fs2.Fs.Root.Items.Add(new FChar("dev", 0, 0, 0x1B6) { Major = 0x2000, Minor = 1 });
            Assert.False(new ReiserfsFsBuilder(Fs2.FsSize, "BAD").CheckFilesystem(Fs2));

            var Fs3 = new LinuxFilesystem();
            Fs3.FsSize = TestSize;
            Fs3.Fs.Root.Items.Add(new FLink("link", 0, 0, 0x1FF, new string('t', 5000)));
            Assert.False(new ReiserfsFsBuilder(Fs3.FsSize, "BAD").CheckFilesystem(Fs3));

            var Fs4 = new LinuxFilesystem();
            Fs4.FsSize = TestSize;
            Fs4.Fs.Root.Items.Add(new FLink("empty", 0, 0, 0x1FF, ""));
            Assert.False(new ReiserfsFsBuilder(Fs4.FsSize, "BAD").CheckFilesystem(Fs4));
        }

        [Fact]
        public void Reiserfs_WriterRejectsDuplicateNames()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = TestSize;

            Fs.Fs.Root.Items.Add(new FFile("same.txt", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(new FFile("same.txt", 0, 0, 0x1A4, Array.Empty<byte>()));

            Assert.False(new ReiserfsFsBuilder(Fs.FsSize, "DUP").CheckFilesystem(Fs));
        }

        [Fact]
        public void Reiserfs_WriterRejectsTooSmall()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 16L << 20;
            Assert.False(new ReiserfsFsBuilder(Fs.FsSize, "SMALL").CheckFilesystem(Fs));
        }

        [Fact]
        public void Reiserfs_WriterGrowsLargerThanRequested()
        {
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Items.Add(new FFile("data.bin", 0, 0, 0x1A4, Pattern64(40L << 20)));
            Fs.FsSize = 0;

            var Data = Build(Fs, "GROW");
            Assert.True(Data.LongLength >= ReiserfsFsBuilder.MinimumBytes);
            Assert.Equal(Pattern64(40L << 20), new ReiserfsReader(Data).Read("/data.bin"));
        }

        // ------------------------------------------------------------- reader

        [Fact]
        public void Reiserfs_ReadEmptyFixture()
        {
            var Data = ReadFixture("reiserfs-empty.img.gz");
            if (Data == null)
                return;

            Assert.True(ReiserfsReader.IsReiserfs(Data));
            var Reader = new ReiserfsReader(Data);
            Assert.Equal("", Reader.VolumeName);
            Assert.Equal(64L << 20, Reader.BlockCount * 4096);
            Assert.Empty(Reader.ReadDir("/"));
            Assert.True(Reader.TryGetRootFsItem(out uint User, out uint Group, out uint Mode));
            Assert.Equal(0u, User);
            Assert.Equal(0u, Group);
            Assert.Equal(0x1EDu, Mode);
            Assert.Equal(2, Reader.TreeHeightValue);
            Assert.True(Reader.IsComplete);
        }

        [Fact]
        public void Reiserfs_ReadPopulatedFixture()
        {
            var Data = ReadFixture("reiserfs-populated.img.gz");
            if (Data == null)
                return;

            Assert.True(ReiserfsReader.IsReiserfs(Data));
            var Reader = new ReiserfsReader(Data);

            Assert.Equal(Enumerable.Range(0, 100).Select(I => (byte)I).ToArray(),
                Reader.Read("/f1.bin"));
            Assert.Equal(Enumerable.Range(0, 5000).Select(I => (byte)((I * 7 + 3) & 0xFF)).ToArray(),
                Reader.Read("/f2.bin"));
            Assert.Equal(Enumerable.Range(0, 20000).Select(I => (byte)((I * 11 + 5) & 0xFF)).ToArray(),
                Reader.Read("/f3.bin"));
            Assert.Equal("abc", Encoding.ASCII.GetString(Reader.Read("/dir/c.txt")));
            Assert.Equal("target1", Reader.ReadLink("/link"));
            Assert.Equal(1u, Reader.ReadDevice("/dev").Major);
            Assert.Equal(3u, Reader.ReadDevice("/dev").Minor);
            Assert.Equal(0x180u, Reader.ReadDir("/dir").Single(E => E.Path == "/dir/c.txt").Mode);

            Assert.Equal(8, Reader.ObjectCount);
            Assert.True(Reader.IsComplete);
        }

        // ------------------------------------------------------------- plugins

        [Fact]
        public void Reiserfs_PluginStorePipeline()
        {
            var Fs = Tree();
            Fs.FsSize = TestSize;

            var Plugin = CreatePlugin();
            Assert.Equal(FsType.Reiserfs, Plugin.FsType);
            Assert.Equal("reiserfs", Plugin.Format);
            Assert.Contains("reiserfs3", Plugin.Aliases);
            Assert.Contains("reiserfs-3.6", Plugin.Aliases);
            Assert.True(Plugin.SupportRead);
            Assert.True(Plugin.SupportWrite);
            Assert.True(Plugin.CheckFilesystem(Fs));

            var Writer = Plugin.GetFilesystemWriter(Fs);
            Assert.NotNull(Writer);
            Writer.WriteFs(Fs);

            var Image = Writer.RawStream;
            Assert.NotNull(Image);
            Assert.True(ReiserfsReader.IsReiserfs(Image));

            var Reader = Plugin.GetFilesystemReader(Image);
            var Loaded = new LinuxFilesystem();
            Reader.ReadToFs(Loaded);
            Assert.Equal(FsType.Reiserfs, Loaded.FilesystemType);
            Assert.Equal("hello reiserfs",
                Encoding.ASCII.GetString((Loaded.Fs.Root.Items
                    .First(I => I.ShortFilename == "hello.txt") as FFile).Content));
            Assert.Equal(320, (Loaded.Fs.Root.Items
                .First(I => I.ShortFilename == "many") as FDir).Items.Count);
            Assert.Contains(Loaded.Fs.Root.Items, I => I.ShortFilename == "fifo");
        }

        [Fact]
        public void Reiserfs_PluginWriterRoundTripFromFixture()
        {
            var Data = ReadFixture("reiserfs-populated.img.gz");
            if (Data == null)
                return;

            var Plugin = FilesystemDetector.DetectFilesystemPlugin(Data);
            Assert.NotNull(Plugin);
            Assert.Equal(FsType.Reiserfs, Plugin.FsType);

            var Fs = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Data).ReadToFs(Fs);

            var Writer = Plugin.GetFilesystemWriter(Fs);
            Assert.NotNull(Writer);
            Writer.WriteFs(Fs);

            var Image = Writer.RawStream;
            Assert.NotNull(Image);
            MaybeDump(Image, "from-fixture.img");
            Assert.True(ReiserfsReader.IsReiserfs(Image));

            var Reader = new ReiserfsReader(Image);
            Assert.Equal(Enumerable.Range(0, 5000).Select(I => (byte)((I * 7 + 3) & 0xFF)).ToArray(),
                Reader.Read("/f2.bin"));
            Assert.Equal("target1", Reader.ReadLink("/link"));
        }

        [Fact]
        public void Reiserfs_PluginOptionValidation()
        {
            var Plugin = CreatePlugin();

            var Fs = new LinuxFilesystem();
            Assert.True(Plugin.TryApplyOption(Fs, "name", "MYVOL", out string Error));
            Assert.Equal("MYVOL", Fs.GetFilesystemOption("reiserfs", "name"));
            Assert.False(Plugin.TryApplyOption(Fs, "bogus", "x", out Error));
            Assert.Contains("bogus", Error);

            Fs.FsSize = TestSize;
            var Writer = Plugin.GetFilesystemWriter(Fs);
            Writer.WriteFs(Fs);
            var Image = Writer.RawStream;

            Assert.Equal("MYVOL", new ReiserfsReader(Image).VolumeName);
        }

        [Fact]
        public void Reiserfs_BaseFsWriterPipeline()
        {
            var Fs = Tree();
            Fs.FsSize = TestSize;

            var Image = BuildViaBaseWriter(Fs);
            Assert.True(ReiserfsReader.IsReiserfs(Image));

            var Reader = new ReiserfsReader(Image);
            Assert.Equal("hello reiserfs", Encoding.ASCII.GetString(Reader.Read("/hello.txt")));
            Assert.Equal("deep", Encoding.ASCII.GetString(Reader.Read("/dir/nested/deep.txt")));
            Assert.Null(Reader.ReadDir("/").SingleOrDefault(E => E.Path == "/sock"));
        }

        [Fact]
        public void Reiserfs_StoreViaPipeline()
        {
            var Previous = NyaFs.ImageFormat.Plugins.PluginHost.Current;
            var Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "nyafs_reiserfs_pipeline.img");
            try
            {
                var Parser = new NyaFs.Processor.Scripting.ScriptParser(
                    new NyaFs.Processor.Scripting.ScriptBaseAll());
                var Proc = new NyaFs.Processor.ImageProcessor(Parser, new string[0]);
                var Fs = Tree();
                Fs.FsSize = TestSize;
                Proc.SetFs(Fs);

                Proc.Process(Parser.ParseScript("t", new[]
                {
                    "set ramfs reiserfs.name PIPELINE",
                    "store \"" + Path + "\" ramfs reiserfs"
                }));

                var Data = File.ReadAllBytes(Path);
                MaybeDump(Data, "store-pipeline.img");
                Assert.True(ReiserfsReader.IsReiserfs(Data));

                var Reader = new ReiserfsReader(Data);
                Assert.Equal("PIPELINE", Reader.VolumeName);
                Assert.Equal("hello reiserfs", Encoding.ASCII.GetString(Reader.Read("/hello.txt")));
                Assert.Equal(320, Reader.ReadDir("/many").Length);
            }
            finally
            {
                NyaFs.ImageFormat.Plugins.PluginHost.SetCurrent(Previous);
                if (File.Exists(Path))
                    File.Delete(Path);
            }
        }

        private static NyaFs.ImageFormat.Plugins.Base.FilesystemPlugin CreatePlugin() =>
            new NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins.ReiserfsFilesystemPlugin();

        // --------------------------------------------------------------- heavy

        /// <summary>
        /// 128 MiB volume with a big directory and a multi-MiB file, exercising
        /// multiple leaves and an internal node.
        /// </summary>
        [Fact]
        [Trait("Category", "Heavy")]
        public void Reiserfs_WriterLargeVolumeTree()
        {
            const long Size = 128L << 20;

            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Mode = 0x1ED;

            var Many = new FDir("many", 0, 0, 0x1ED);
            for (int I = 0; I < 300; I++)
                Many.Items.Add(new FFile("many/file-" + I.ToString("D3") + ".txt", 0, 0, 0x1A4,
                    Encoding.ASCII.GetBytes("payload " + I)));
            Fs.Fs.Root.Items.Add(Many);

            var Huge = Pattern64(12L * 1024 * 1024 + 4095);
            Fs.Fs.Root.Items.Add(new FFile("huge.bin", 0, 0, 0x1A4, Huge));
            Fs.Fs.Root.Items.Add(new FLink("link", 0, 0, 0x1FF,
                string.Join("/", Enumerable.Repeat("long-target", 200))));
            Fs.Fs.Root.Items.Add(new FChar("chr", 0, 0, 0x1B6) { Major = 1, Minor = 3 });
            Fs.Fs.Root.Items.Add(new FBlock("blk", 0, 0, 0x1B6) { Major = 8, Minor = 1 });
            Fs.Fs.Root.Items.Add(new FFifo("fifo", 0, 0, 0x1A4));
            Fs.Fs.Root.Items.Add(new FSocket("sock", 0, 0, 0x1A4));
            Fs.FsSize = Size;

            var Data = Build(Fs, "BIGVOL");
            MaybeDump(Data, "bigvol.img");
            Assert.Equal(Size, Data.LongLength);

            var Reader = new ReiserfsReader(Data);
            Assert.Equal(300, Reader.ReadDir("/many").Length);
            Assert.Equal(Huge, Reader.Read("/huge.bin"));
            Assert.Equal(3u, Reader.ReadDevice("/chr").Minor);
            Assert.True(Reader.TreeHeightValue >= 3);
            Assert.True(Reader.IsComplete);
        }
        /// <summary>
        /// 160 MiB volume: needs a second spread bitmap block at block 32768,
        /// which must be skipped by the block allocator.
        /// </summary>
        [Fact]
        [Trait("Category", "Heavy")]
        public void Reiserfs_WriterMultipleBitmaps()
        {
            const long Size = 160L << 20;

            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Items.Add(new FFile("small.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("two bitmaps")));
            Fs.Fs.Root.Items.Add(new FFile("mid.bin", 0, 0, 0x1A4, Pattern64(1L << 20)));
            Fs.FsSize = Size;

            var Data = Build(Fs, "TWOBM");
            MaybeDump(Data, "twobitmaps.img");
            Assert.Equal(Size, Data.LongLength);

            var Reader = new ReiserfsReader(Data);
            Assert.Equal("two bitmaps", Encoding.ASCII.GetString(Reader.Read("/small.txt")));
            Assert.Equal(Pattern64(1L << 20), Reader.Read("/mid.bin"));
            Assert.True(Reader.IsComplete);
        }

        /// <summary>
        /// ~600 leaves force a three level tree (root internal node at level 3).
        /// </summary>
        [Fact]
        [Trait("Category", "Heavy")]
        public void Reiserfs_WriterDeepTree()
        {
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Mode = 0x1ED;

            var Many = new FDir("many", 0, 0, 0x1ED);
            for (int I = 0; I < 25000; I++)
                Many.Items.Add(new FFile("many/e" + I.ToString("D5"), 0, 0, 0x1A4,
                    Encoding.ASCII.GetBytes("v" + I)));
            Fs.Fs.Root.Items.Add(Many);
            Fs.FsSize = 64L << 20;

            var Data = Build(Fs, "DEEP");
            MaybeDump(Data, "deeptree.img");

            var Reader = new ReiserfsReader(Data);
            Assert.Equal(25000, Reader.ReadDir("/many").Length);
            Assert.Equal("v24999", Encoding.ASCII.GetString(Reader.Read("/many/e24999")));
            Assert.True(Reader.TreeHeightValue >= 4);
            Assert.True(Reader.IsComplete);
        }
    }
}
