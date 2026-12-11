using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.Filesystem.Ocfs2;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Types;
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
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
    public class Ocfs2Tests
    {
        private const long TestSize = 64L << 20;

        private static byte[] ReadFixture(string Name)
        {
            var Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "ocfs2", Name);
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
        private static void Populate(Ocfs2FsBuilder Builder, NyaFs.Filesystem.Universal.Items.Dir Dir)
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

        private static byte[] Build(LinuxFilesystem Fs, string Label = "NYATEST", bool Local = false)
        {
            var Builder = new Ocfs2FsBuilder(Fs.FsSize, Label, Local);
            Populate(Builder, Fs.Fs.Root);
            return Builder.GetFilesystemImage();
        }

        private static byte[] BuildViaBaseWriter(LinuxFilesystem Fs, string Label = "NYATEST")
        {
            var Writer = new NyaFs.ImageFormat.Elements.Fs.Writer.BaseFsWriter(
                new Ocfs2FsBuilder(Fs.FsSize, Label));
            Writer.WriteFs(Fs);
            return Writer.RawStream;
        }

        private static LinuxFilesystem Tree()
        {
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Mode = 0x1ED;

            Fs.Fs.Root.Items.Add(new FFile("hello.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("hello ocfs2")));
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

        private static void CheckTree(Ocfs2Reader Reader, bool ExpectSocket = true)
        {
            Assert.Equal("hello ocfs2", Encoding.ASCII.GetString(Reader.Read("/hello.txt")));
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
            Assert.Contains(Root, E => E.Path == "/lost+found" &&
                                       E.NodeType == FilesystemItemType.Directory);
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
        public void Ocfs2_WriterRoundTrip()
        {
            var Fs = Tree();
            Fs.FsSize = TestSize;

            var Builder = new Ocfs2FsBuilder(Fs.FsSize, "NYATEST");
            Assert.True(Builder.CheckFilesystem(Fs));

            var Data = Build(Fs);
            Assert.Equal(TestSize, Data.LongLength);
            Assert.True(Ocfs2Reader.IsOcfs2(Data));

            var Reader = new Ocfs2Reader(Data);
            Assert.Equal("NYATEST", Reader.Label);
            Assert.Equal(0u, ReadU32(Data, 0x2000 + 0xC0 + 0x20)); // Feature Incompat
            CheckTree(Reader);
        }

        [Fact]
        public void Ocfs2_WriterEmptyFilesystem()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = Ocfs2FsBuilder.MinimumBytes;

            var Builder = new Ocfs2FsBuilder(Fs.FsSize, "EMPTY");
            Assert.True(Builder.CheckFilesystem(Fs));
            var Data = Build(Fs, "EMPTY");

            Assert.Equal(Ocfs2FsBuilder.MinimumBytes, Data.LongLength);
            var Reader = new Ocfs2Reader(Data);
            Assert.DoesNotContain(Reader.ReadDir("/"), E => E.Path != "/lost+found");
            Assert.Empty(Reader.ReadDir("/lost+found"));
        }

        [Fact]
        public void Ocfs2_WriterMinimumSize()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 0;

            var Data = Build(Fs, "AUTO");
            Assert.True(Data.LongLength >= Ocfs2FsBuilder.MinimumBytes);
            Assert.Equal(0, Data.LongLength % 4096);
            Assert.True(Ocfs2Reader.IsOcfs2(Data));
            Assert.Equal("AUTO", new Ocfs2Reader(Data).Label);
        }

        [Fact]
        public void Ocfs2_WriterLocalMountFlag()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = Ocfs2FsBuilder.MinimumBytes;

            var Data = Build(Fs, "LOCAL", true);
            Assert.Equal(0x8u, ReadU32(Data, 0x2000 + 0xC0 + 0x20));

            var Data2 = Build(Fs, "CLUSTER", false);
            Assert.Equal(0u, ReadU32(Data2, 0x2000 + 0xC0 + 0x20));
        }

        [Fact]
        public void Ocfs2_WriterRejectsUnsupported()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = TestSize;
            Fs.Fs.Root.Items.Add(new FDir(new string('d', 300), 0, 0, 0x1ED));
            Assert.False(new Ocfs2FsBuilder(Fs.FsSize, "BAD").CheckFilesystem(Fs));

            var Fs2 = new LinuxFilesystem();
            Fs2.FsSize = TestSize;
            Fs2.Fs.Root.Items.Add(new FChar("dev", 0, 0, 0x1B6) { Major = 0x2000, Minor = 1 });
            Assert.False(new Ocfs2FsBuilder(Fs2.FsSize, "BAD").CheckFilesystem(Fs2));
        }

        [Fact]
        public void Ocfs2_WriterRejectsDuplicateNames()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = TestSize;

            Fs.Fs.Root.Items.Add(new FFile("same.txt", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(new FFile("same.txt", 0, 0, 0x1A4, Array.Empty<byte>()));

            Assert.False(new Ocfs2FsBuilder(Fs.FsSize, "DUP").CheckFilesystem(Fs));
        }

        [Fact]
        public void Ocfs2_WriterRejectsLostFoundName()
        {
            // A file cannot occupy the reserved lost+found slot ...
            var File = new LinuxFilesystem();
            File.FsSize = TestSize;
            File.Fs.Root.Items.Add(new FFile("lost+found", 0, 0, 0x1A4, Array.Empty<byte>()));
            Assert.False(new Ocfs2FsBuilder(File.FsSize, "RESERVED").CheckFilesystem(File));

            // ... while a directory re-uses the slot (this is how a loaded volume,
            // which exposes its own lost+found, is written back).
            var Dir = new LinuxFilesystem();
            Dir.FsSize = Ocfs2FsBuilder.MinimumBytes;
            Dir.Fs.Root.Items.Add(new FDir("lost+found", 0, 0, 0x1E8));
            var Data = Build(Dir, "REUSE");

            var Reader = new Ocfs2Reader(Data);
            Assert.Single(Reader.ReadDir("/"));
            Assert.Equal("/lost+found", Reader.ReadDir("/")[0].Path);
            Assert.Equal(0x1E8u, Reader.ReadDir("/")[0].Mode);
        }

        [Fact]
        public void Ocfs2_WriterGrowsLargerThanRequested()
        {
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Items.Add(new FFile("data.bin", 0, 0, 0x1A4, Pattern64(8L << 20)));
            Fs.FsSize = 0;

            var Data = Build(Fs, "GROW");
            Assert.True(Data.LongLength >= (8L << 20));
            Assert.Equal(Pattern64(8L << 20), new Ocfs2Reader(Data).Read("/data.bin"));
        }

        // ------------------------------------------------------------- reader

        [Fact]
        public void Ocfs2_ReadCompatFixture()
        {
            var Data = ReadFixture("ocfs2-compat.img.gz");
            if (Data == null)
                return;

            Assert.True(Ocfs2Reader.IsOcfs2(Data));
            var Reader = new Ocfs2Reader(Data);
            Assert.Equal("NYATEST", Reader.Label);
            CheckTree(Reader);
        }

        [Fact]
        public void Ocfs2_ReadExtentTreeFixture()
        {
            var Data = ReadFixture("ocfs2-tree.img.gz");
            if (Data == null)
                return;

            Assert.True(Ocfs2Reader.IsOcfs2(Data));
            var Reader = new Ocfs2Reader(Data);

            // big.bin is stored through an extent block (tree depth 1); the middle
            // 256 clusters are an unwritten extent and must read back as zeroes.
            var Expected = Pattern64(3 * 1024 * 1024 + 17);
            for (long I = 256L * 4096; I < 512L * 4096; I++)
                Expected[I] = 0;

            Assert.Equal(Expected, Reader.Read("/big.bin"));
            Assert.True(Reader.IsComplete);
        }

        [Theory]
        [InlineData("ocfs2-default.img.gz", "B4096", 4096)]
        [InlineData("ocfs2-default-b1024.img.gz", "B1024", 1024)]
        [InlineData("ocfs2-default-b2048.img.gz", "B2048", 2048)]
        public void Ocfs2_ReadDefaultMkfsFixtures(string Fixture, string Label, int BlockSize)
        {
            var Data = ReadFixture(Fixture);
            if (Data == null)
                return;

            Assert.True(Ocfs2Reader.IsOcfs2(Data));
            var Reader = new Ocfs2Reader(Data);
            Assert.Equal(Label, Reader.Label);

            // Real mkfs volumes: inline-data root directory with a single
            // lost+found entry, META_ECC block trailers on 1/2/4 KiB blocks.
            var Root = Reader.ReadDir("/");
            Assert.Single(Root);
            Assert.Equal("/lost+found", Root[0].Path);
            Assert.Equal(FilesystemItemType.Directory, Root[0].NodeType);
            Assert.Empty(Reader.ReadDir("/lost+found"));

            Assert.True(Reader.TryGetRootFsItem(out uint User, out uint Group, out uint Mode));
            Assert.Equal(0x1EDu, Mode);
            Assert.Equal(0, Data.Length % BlockSize);
        }

        // --------------------------------------------------------------- xattrs

        [Fact]
        public void Ocfs2_ReadInlineXattrFixture()
        {
            var Data = ReadFixture("ocfs2-xattr.img.gz");
            if (Data == null)
                return;

            Assert.True(Ocfs2Reader.IsOcfs2(Data));
            var Reader = new Ocfs2Reader(Data);

            var Hello = Reader.ReadDir("/").Single(E => E.Path == "/hello.txt");
            Assert.NotNull(Hello.Xattrs);
            Assert.Equal(Encoding.ASCII.GetBytes("hello"), Hello.Xattrs["user.test"]);

            // The root directory's own inline xattr is reported through IRootXattrs.
            var RootXattrs = Reader.GetRootXattrs();
            Assert.NotNull(RootXattrs);
            Assert.Equal(Encoding.ASCII.GetBytes("r"), RootXattrs["user.root"]);

            Assert.Equal("hello ocfs2", Encoding.ASCII.GetString(Reader.Read("/hello.txt")));
            Assert.True(Reader.IsComplete);
        }

        [Fact]
        public void Ocfs2_WriterRejectsXattrs()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = Ocfs2FsBuilder.MinimumBytes;

            var File = new FFile("x.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("x"));
            File.Xattrs["user.k"] = Encoding.ASCII.GetBytes("v");
            Fs.Fs.Root.Items.Add(File);

            Assert.False(new Ocfs2FsBuilder(Fs.FsSize, "XATTR").CheckFilesystem(Fs));

            var Fs2 = new LinuxFilesystem();
            Fs2.FsSize = Ocfs2FsBuilder.MinimumBytes;
            Fs2.Fs.Root.Xattrs["user.root"] = Encoding.ASCII.GetBytes("v");
            Assert.False(new Ocfs2FsBuilder(Fs2.FsSize, "XATTR").CheckFilesystem(Fs2));
        }

        // ------------------------------------------------------------- plugins

        [Fact]
        public void Ocfs2_PluginStorePipeline()
        {
            var Fs = Tree();
            Fs.FsSize = Ocfs2FsBuilder.MinimumBytes * 6;

            var Plugin = CreatePlugin();
            Assert.Equal(FsType.Ocfs2, Plugin.FsType);
            Assert.Equal("ocfs2", Plugin.Format);
            Assert.Contains("oracle-ocfs2", Plugin.Aliases);
            Assert.True(Plugin.SupportRead);
            Assert.True(Plugin.SupportWrite);
            Assert.True(Plugin.CheckFilesystem(Fs));

            var Writer = Plugin.GetFilesystemWriter(Fs);
            Assert.NotNull(Writer);
            Writer.WriteFs(Fs);

            var Image = Writer.RawStream;
            Assert.NotNull(Image);
            Assert.True(Ocfs2Reader.IsOcfs2(Image));

            // BaseFsWriter (used by the plugin) does not forward sockets; every
            // other item type must survive the pipeline.
            var Reader = Plugin.GetFilesystemReader(Image);
            var Loaded = new LinuxFilesystem();
            Reader.ReadToFs(Loaded);
            Assert.Equal(FsType.Ocfs2, Loaded.FilesystemType);
            Assert.Equal("hello ocfs2",
                Encoding.ASCII.GetString((Loaded.Fs.Root.Items
                    .First(I => I.ShortFilename == "hello.txt") as FFile).Content));
            Assert.Equal(320, (Loaded.Fs.Root.Items
                .First(I => I.ShortFilename == "many") as FDir).Items.Count);
            Assert.Contains(Loaded.Fs.Root.Items, I => I.ShortFilename == "fifo");
        }

        [Fact]
        public void Ocfs2_PluginWriterRoundTripFromFixture()
        {
            var Data = ReadFixture("ocfs2-compat.img.gz");
            if (Data == null)
                return;

            var Plugin = FilesystemDetector.DetectFilesystemPlugin(Data);
            Assert.NotNull(Plugin);
            Assert.Equal(FsType.Ocfs2, Plugin.FsType);

            var Fs = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Data).ReadToFs(Fs);

            var Writer = Plugin.GetFilesystemWriter(Fs);
            Assert.NotNull(Writer);
            Writer.WriteFs(Fs);

            var Image = Writer.RawStream;
            Assert.NotNull(Image);
            Assert.True(Ocfs2Reader.IsOcfs2(Image));
            CheckTree(new Ocfs2Reader(Image), false);
        }

        [Fact]
        public void Ocfs2_PluginOptionValidation()
        {
            var Plugin = CreatePlugin();

            var Fs = new LinuxFilesystem();
            Assert.True(Plugin.TryApplyOption(Fs, "name", "MYVOL", out string Error));
            Assert.Equal("MYVOL", Fs.GetFilesystemOption("ocfs2", "name"));
            Assert.True(Plugin.TryApplyOption(Fs, "local-mount", "1", out Error));
            Assert.Equal("true", Fs.GetFilesystemOption("ocfs2", "local-mount"));
            Assert.False(Plugin.TryApplyOption(Fs, "bogus", "x", out Error));
            Assert.Contains("bogus", Error);

            Fs.FsSize = Ocfs2FsBuilder.MinimumBytes;
            var Writer = Plugin.GetFilesystemWriter(Fs);
            Writer.WriteFs(Fs);
            var Image = Writer.RawStream;

            Assert.Equal("MYVOL", new Ocfs2Reader(Image).Label);
            Assert.Equal(0x8u, ReadU32(Image, 0x2000 + 0xC0 + 0x20));
        }

        [Fact]
        public void Ocfs2_BaseFsWriterPipeline()
        {
            var Fs = Tree();
            Fs.FsSize = Ocfs2FsBuilder.MinimumBytes * 6;

            var Image = BuildViaBaseWriter(Fs);
            Assert.True(Ocfs2Reader.IsOcfs2(Image));

            var Reader = new Ocfs2Reader(Image);
            Assert.Equal("hello ocfs2", Encoding.ASCII.GetString(Reader.Read("/hello.txt")));
            Assert.Equal("deep", Encoding.ASCII.GetString(Reader.Read("/dir/nested/deep.txt")));
            Assert.Null(Reader.ReadDir("/").SingleOrDefault(E => E.Path == "/sock"));
        }

        private static NyaFs.ImageFormat.Plugins.Base.FilesystemPlugin CreatePlugin() =>
            new NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins.Ocfs2FilesystemPlugin();

        private static uint ReadU32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) |
                   (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));

        // --------------------------------------------------------------- heavy

        /// <summary>
        /// Large volume: two cluster groups and a file crossing the group descriptor
        /// boundary (two extent records), plus a 6 MiB file after it.
        /// </summary>
        [Fact]
        [Trait("Category", "Heavy")]
        public void Ocfs2_WriterLargeMultiExtent()
        {
            const long Size = 160L << 20;

            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Mode = 0x1ED;

            var Huge = Pattern64(130L * 1024 * 1024);
            Fs.Fs.Root.Items.Add(new FFile("huge.bin", 0, 0, 0x1A4, Huge));

            byte[] Tail = new byte[6L * 1024 * 1024];
            for (long I = 0; I < Tail.LongLength; I++)
                Tail[I] = (byte)((I * 11 + 7) & 0xFF);
            Fs.Fs.Root.Items.Add(new FFile("tail.bin", 0, 0, 0x1A4, Tail));

            Fs.FsSize = Size;
            var Data = Build(Fs, "NYALARGE");
            Assert.Equal(Size, Data.LongLength);

            var Reader = new Ocfs2Reader(Data);
            Assert.Equal(Huge, Reader.Read("/huge.bin"));
            Assert.Equal(Tail, Reader.Read("/tail.bin"));

            // 40960 clusters / 32256 per group -> two chain records.
            Assert.Equal(2, Data[11 * 4096 + 0xC6]);
        }
    }
}
