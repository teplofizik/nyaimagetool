using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.Filesystem.Gfs2;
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
    public class Gfs2Tests
    {
        private const long TestSize = 64L << 20;

        private static byte[] ReadFixture(string Name)
        {
            var Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "gfs2", Name);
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

        private static byte[] Pattern(int Length) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * 37 + 13) & 0xFF)).ToArray();

        private static byte[] Pattern64(long Length, int Mul = 37, int Add = 13)
        {
            var Res = new byte[Length];
            for (long I = 0; I < Length; I++)
                Res[I] = (byte)((I * Mul + Add) & 0xFF);

            return Res;
        }

        /// <summary>
        /// Populate the builder directly so every supported item type (including
        /// sockets, which BaseFsWriter does not forward) is exercised.
        /// </summary>
        private static void Populate(Gfs2FsBuilder Builder, NyaFs.Filesystem.Universal.Items.Dir Dir)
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

        private static byte[] Build(LinuxFilesystem Fs, string Label = "NYAGFS2")
        {
            var Builder = new Gfs2FsBuilder(Fs.FsSize, Label);
            Populate(Builder, Fs.Fs.Root);
            return Builder.GetFilesystemImage();
        }

        private static byte[] BuildViaBaseWriter(LinuxFilesystem Fs, string Label = "NYAGFS2")
        {
            var Writer = new NyaFs.ImageFormat.Elements.Fs.Writer.BaseFsWriter(
                new Gfs2FsBuilder(Fs.FsSize, Label));
            Writer.WriteFs(Fs);
            return Writer.RawStream;
        }

        private static LinuxFilesystem Tree()
        {
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Mode = 0x1ED;

            Fs.Fs.Root.Items.Add(new FFile("hello.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("hello gfs2")));
            Fs.Fs.Root.Items.Add(new FFile("empty.txt", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(new FFile("one.bin", 7, 9, 0x1A4, new byte[] { 0x42 }));
            Fs.Fs.Root.Items.Add(new FFile("block.bin", 0, 0, 0x1A4, Pattern(4096)));
            Fs.Fs.Root.Items.Add(new FFile("big.bin", 0, 0, 0x1A4, Pattern64(3L * 1024 * 1024 + 17)));
            Fs.Fs.Root.Items.Add(new FFile("fit.bin", 0, 0, 0x1A4, Pattern(3864)));
            Fs.Fs.Root.Items.Add(new FFile("over.bin", 0, 0, 0x1A4, Pattern(3865)));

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
            Fs.Fs.Root.Items.Add(new FLink("hugelink", 0, 0, 0x1FF,
                string.Join("/", Enumerable.Repeat("tgt", 500))));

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

        private static void CheckTree(Gfs2Reader Reader, bool ExpectSocket = true)
        {
            Assert.Equal("hello gfs2", Encoding.ASCII.GetString(Reader.Read("/hello.txt")));
            Assert.Empty(Reader.Read("/empty.txt"));
            Assert.Equal(new byte[] { 0x42 }, Reader.Read("/one.bin"));
            Assert.Equal(Pattern(4096), Reader.Read("/block.bin"));
            Assert.Equal(Pattern64(3L * 1024 * 1024 + 17), Reader.Read("/big.bin"));
            Assert.Equal(Pattern(3864), Reader.Read("/fit.bin"));
            Assert.Equal(Pattern(3865), Reader.Read("/over.bin"));
            Assert.Equal("aaa", Encoding.ASCII.GetString(Reader.Read("/dir/a.txt")));
            Assert.Equal("bbb", Encoding.ASCII.GetString(Reader.Read("/dir/b.txt")));
            Assert.Equal("deep", Encoding.ASCII.GetString(Reader.Read("/dir/nested/deep.txt")));
            Assert.Equal("long", Encoding.ASCII.GetString(
                Reader.Read("/" + new string('n', 200))));

            Assert.Equal("hello.txt", Reader.ReadLink("/link"));
            Assert.Equal(string.Join("/", Enumerable.Repeat("target-segment", 40)),
                Reader.ReadLink("/longlink"));
            Assert.Equal(string.Join("/", Enumerable.Repeat("tgt", 500)),
                Reader.ReadLink("/hugelink"));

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
        public void Gfs2_WriterRoundTrip()
        {
            var Fs = Tree();
            Fs.FsSize = TestSize;

            var Builder = new Gfs2FsBuilder(Fs.FsSize, "NYATEST");
            Assert.True(Builder.CheckFilesystem(Fs));

            var Data = Build(Fs, "NYATEST");
            Assert.Equal(TestSize, Data.LongLength);
            Assert.True(Gfs2Reader.IsGfs2(Data));

            var Reader = new Gfs2Reader(Data);
            Assert.Equal("NYATEST", Reader.VolumeName);
            Assert.Equal(8, Reader.ResourceGroups.Length);
            CheckTree(Reader);
        }

        [Fact]
        public void Gfs2_WriterEmptyFilesystem()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = Gfs2FsBuilder.MinimumBytes;

            var Builder = new Gfs2FsBuilder(Fs.FsSize, "EMPTY");
            Assert.True(Builder.CheckFilesystem(Fs));
            var Data = Build(Fs, "EMPTY");

            Assert.Equal(Gfs2FsBuilder.MinimumBytes, Data.LongLength);
            var Reader = new Gfs2Reader(Data);
            Assert.Empty(Reader.ReadDir("/"));
            Assert.True(Reader.TryGetRootFsItem(out uint User, out uint Group, out uint Mode));
            Assert.Equal(0x1EDu, Mode);
        }

        [Fact]
        public void Gfs2_WriterMinimumSize()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 0;

            var Data = Build(Fs, "AUTO");
            Assert.True(Data.LongLength >= Gfs2FsBuilder.MinimumBytes);
            Assert.Equal(0, Data.LongLength % 4096);
            Assert.True(Gfs2Reader.IsGfs2(Data));
            Assert.Equal("AUTO", new Gfs2Reader(Data).VolumeName);
        }

        [Fact]
        public void Gfs2_WriterLargeVolume()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 128L << 20;
            Fs.Fs.Root.Items.Add(new FFile("hello.bin", 0, 0, 0x1A4, Pattern64(1024)));

            var Data = Build(Fs, "NYA128");
            Assert.Equal(128L << 20, Data.LongLength);

            var Reader = new Gfs2Reader(Data);
            Assert.True(Reader.ResourceGroups.Length >= 8);
            Assert.Equal(Pattern64(1024), Reader.Read("/hello.bin"));
        }

        [Fact]
        public void Gfs2_WriterRejectsUnsupported()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = TestSize;
            Fs.Fs.Root.Items.Add(new FDir(new string('d', 300), 0, 0, 0x1ED));
            Assert.False(new Gfs2FsBuilder(Fs.FsSize, "BAD").CheckFilesystem(Fs));

            var Fs2 = new LinuxFilesystem();
            Fs2.FsSize = TestSize;
            Fs2.Fs.Root.Items.Add(new FChar("dev", 0, 0, 0x1B6) { Major = 0x20000, Minor = 1 });
            Assert.False(new Gfs2FsBuilder(Fs2.FsSize, "BAD").CheckFilesystem(Fs2));

            var Fs3 = new LinuxFilesystem();
            Fs3.FsSize = TestSize;
            var File = new FFile("x.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("x"));
            File.Xattrs["user.k"] = Encoding.ASCII.GetBytes("v");
            Fs3.Fs.Root.Items.Add(File);
            Assert.False(new Gfs2FsBuilder(Fs3.FsSize, "BAD").CheckFilesystem(Fs3));
        }

        /// <summary>
        /// A directory that no longer fits in the dinode but still fits in one leaf:
        /// the hash table has two slots and a depth-0 leaf, which fsck accepts.
        /// </summary>
        [Fact]
        public void Gfs2_WriterSingleLeafExhashDirectory()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = TestSize;

            var Dir = new FDir("mid", 0, 0, 0x1ED);
            for (int I = 0; I < 69; I++)
                Dir.Items.Add(new FFile("mid/f" + I.ToString("D8"), 0, 0, 0x1A4,
                    Encoding.ASCII.GetBytes("x" + I)));
            Fs.Fs.Root.Items.Add(Dir);

            var Data = Build(Fs, "SINGLE");
            var Reader = new Gfs2Reader(Data);

            Assert.Equal(69, Reader.ReadDir("/mid").Length);
            Assert.Equal("x68", Encoding.ASCII.GetString(Reader.Read("/mid/f00000068")));
            Assert.True(Reader.IsComplete);
        }

        [Fact]
        public void Gfs2_WriterRejectsDuplicateNames()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = TestSize;

            Fs.Fs.Root.Items.Add(new FFile("same.txt", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(new FFile("same.txt", 0, 0, 0x1A4, Array.Empty<byte>()));

            Assert.False(new Gfs2FsBuilder(Fs.FsSize, "DUP").CheckFilesystem(Fs));
        }

        [Fact]
        public void Gfs2_WriterGrowsLargerThanRequested()
        {
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Items.Add(new FFile("data.bin", 0, 0, 0x1A4, Pattern64(8L << 20)));
            Fs.FsSize = 0;

            var Data = Build(Fs, "GROW");
            Assert.True(Data.LongLength >= (8L << 20));
            Assert.Equal(Pattern64(8L << 20), new Gfs2Reader(Data).Read("/data.bin"));
        }

        /// <summary>
        /// A 20 MB file does not fit in one 8 MiB resource group: its dinode must
        /// describe several runs (the Python oracle reports three extents).  The
        /// reader must still return the exact content.
        /// </summary>
        [Fact]
        public void Gfs2_WriterMultiExtentFile()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = TestSize;
            Fs.Fs.Root.Items.Add(new FFile("huge.bin", 0, 0, 0x1A4, Pattern64(20L << 20, 11, 7)));
            Fs.Fs.Root.Items.Add(new FFile("tail.bin", 0, 0, 0x1A4, Pattern64(2L << 20, 3, 1)));

            var Data = Build(Fs, "EXTENTS");
            var Reader = new Gfs2Reader(Data);
            Assert.Equal(Pattern64(20L << 20, 11, 7), Reader.Read("/huge.bin"));
            Assert.Equal(Pattern64(2L << 20, 3, 1), Reader.Read("/tail.bin"));
        }

        // ------------------------------------------------------------- reader

        [Theory]
        [InlineData("gfs2-32m.img.gz", 32L << 20)]
        [InlineData("gfs2-48m.img.gz", 48L << 20)]
        [InlineData("gfs2-64m.img.gz", 64L << 20)]
        public void Gfs2_ReadMkfsFixtures(string Fixture, long Size)
        {
            var Data = ReadFixture(Fixture);
            if (Data == null)
                return;

            Assert.Equal(Size, Data.LongLength);
            Assert.True(Gfs2Reader.IsGfs2(Data));

            var Reader = new Gfs2Reader(Data);
            Assert.Equal("nya:t", Reader.VolumeName);
            Assert.Equal(2, Reader.ResourceGroups.Length);
            Assert.Empty(Reader.ReadDir("/"));

            Assert.True(Reader.TryGetRootFsItem(out uint User, out uint Group, out uint Mode));
            Assert.Equal(0u, User);
            Assert.Equal(0u, Group);
            Assert.Equal(0x1EDu, Mode);
            Assert.True(Reader.IsComplete);
        }

        // ------------------------------------------------------------- plugins

        [Fact]
        public void Gfs2_PluginStorePipeline()
        {
            var Fs = Tree();
            Fs.FsSize = Gfs2FsBuilder.MinimumBytes * 2;

            var Plugin = CreatePlugin();
            Assert.Equal(FsType.Gfs2, Plugin.FsType);
            Assert.Equal("gfs2", Plugin.Format);
            Assert.Contains("redhat-gfs2", Plugin.Aliases);
            Assert.True(Plugin.SupportRead);
            Assert.True(Plugin.SupportWrite);
            Assert.True(Plugin.CheckFilesystem(Fs));

            var Writer = Plugin.GetFilesystemWriter(Fs);
            Assert.NotNull(Writer);
            Writer.WriteFs(Fs);

            var Image = Writer.RawStream;
            Assert.NotNull(Image);
            Assert.True(Gfs2Reader.IsGfs2(Image));

            // BaseFsWriter (used by the plugin) does not forward sockets; every
            // other item type must survive the pipeline.
            var Reader = Plugin.GetFilesystemReader(Image);
            var Loaded = new LinuxFilesystem();
            Reader.ReadToFs(Loaded);
            Assert.Equal(FsType.Gfs2, Loaded.FilesystemType);
            Assert.Equal("hello gfs2",
                Encoding.ASCII.GetString((Loaded.Fs.Root.Items
                    .First(I => I.ShortFilename == "hello.txt") as FFile).Content));
            Assert.Equal(320, (Loaded.Fs.Root.Items
                .First(I => I.ShortFilename == "many") as FDir).Items.Count);
            Assert.Contains(Loaded.Fs.Root.Items, I => I.ShortFilename == "fifo");
            Assert.DoesNotContain(Loaded.Fs.Root.Items, I => I.ShortFilename == "sock");
        }

        [Fact]
        public void Gfs2_PluginWriterRoundTripFromFixture()
        {
            var Data = ReadFixture("gfs2-64m.img.gz");
            if (Data == null)
                return;

            var Plugin = FilesystemDetector.DetectFilesystemPlugin(Data);
            Assert.NotNull(Plugin);
            Assert.Equal(FsType.Gfs2, Plugin.FsType);

            var Fs = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Data).ReadToFs(Fs);

            var Writer = Plugin.GetFilesystemWriter(Fs);
            Assert.NotNull(Writer);
            Writer.WriteFs(Fs);

            var Image = Writer.RawStream;
            Assert.NotNull(Image);
            Assert.True(Gfs2Reader.IsGfs2(Image));
            Assert.Empty(new Gfs2Reader(Image).ReadDir("/"));
        }

        [Fact]
        public void Gfs2_PluginOptionValidation()
        {
            var Plugin = CreatePlugin();

            var Fs = new LinuxFilesystem();
            Assert.True(Plugin.TryApplyOption(Fs, "name", "MYVOL", out string Error));
            Assert.Equal("MYVOL", Fs.GetFilesystemOption("gfs2", "name"));
            Assert.False(Plugin.TryApplyOption(Fs, "bogus", "x", out Error));
            Assert.Contains("bogus", Error);

            Fs.FsSize = Gfs2FsBuilder.MinimumBytes;
            var Writer = Plugin.GetFilesystemWriter(Fs);
            Writer.WriteFs(Fs);
            var Image = Writer.RawStream;

            Assert.Equal("MYVOL", new Gfs2Reader(Image).VolumeName);
        }

        [Fact]
        public void Gfs2_PluginRejectsSmallVolume()
        {
            var Plugin = CreatePlugin();
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 16L << 20;

            Assert.False(Plugin.CheckFilesystem(Fs));
        }

        [Fact]
        public void Gfs2_BaseFsWriterPipeline()
        {
            var Fs = Tree();
            Fs.FsSize = Gfs2FsBuilder.MinimumBytes * 2;

            var Image = BuildViaBaseWriter(Fs);
            Assert.True(Gfs2Reader.IsGfs2(Image));

            var Reader = new Gfs2Reader(Image);
            Assert.Equal("hello gfs2", Encoding.ASCII.GetString(Reader.Read("/hello.txt")));
            Assert.Equal("deep", Encoding.ASCII.GetString(Reader.Read("/dir/nested/deep.txt")));
            Assert.Null(Reader.ReadDir("/").SingleOrDefault(E => E.Path == "/sock"));
        }

        private static NyaFs.ImageFormat.Plugins.Base.FilesystemPlugin CreatePlugin() =>
            new NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins.Gfs2FilesystemPlugin();
    }
}
