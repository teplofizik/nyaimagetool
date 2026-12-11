using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.Filesystem.Ufs;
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
    public class UfsTests
    {
        private const long TestSize = 64L << 20;

        private static byte[] ReadFixture(string Name)
        {
            var Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "ufs", Name);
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
        private static void Populate(UfsFsBuilder Builder, FDir Dir)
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

        private static byte[] Build(LinuxFilesystem Fs, string Label = "NYAUFS")
        {
            var Builder = new UfsFsBuilder(Fs.FsSize, Label);
            Populate(Builder, Fs.Fs.Root);
            return Builder.GetFilesystemImage();
        }

        private static byte[] BuildViaBaseWriter(LinuxFilesystem Fs, string Label = "NYAUFS")
        {
            var Writer = new NyaFs.ImageFormat.Elements.Fs.Writer.BaseFsWriter(
                new UfsFsBuilder(Fs.FsSize, Label));
            Writer.WriteFs(Fs);
            return Writer.RawStream;
        }

        private static LinuxFilesystem Tree()
        {
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Mode = 0x1ED;

            Fs.Fs.Root.Items.Add(new FFile("hello.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("hello ufs")));
            Fs.Fs.Root.Items.Add(new FFile("empty.txt", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(new FFile("one.bin", 7, 9, 0x1A4, new byte[] { 0x42 }));
            Fs.Fs.Root.Items.Add(new FFile("block.bin", 0, 0, 0x1A4, Pattern64(4096)));
            Fs.Fs.Root.Items.Add(new FFile("big.bin", 0, 0, 0x1A4, Pattern64(3L * 1024 * 1024 + 17)));
            Fs.Fs.Root.Items.Add(new FFile("frag.bin", 0, 0, 0x1A4, Pattern64(5000, 3, 1)));
            Fs.Fs.Root.Items.Add(new FFile("exact.bin", 0, 0, 0x1A4, Pattern64(12 * 8192)));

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
            Fs.Fs.Root.Items.Add(new FLink("link59", 0, 0, 0x1FF, new string('a', 59)));
            Fs.Fs.Root.Items.Add(new FLink("link60", 0, 0, 0x1FF, new string('b', 60)));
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

        private static void CheckTree(UfsReader Reader, bool ExpectSocket = true)
        {
            Assert.Equal("hello ufs", Encoding.ASCII.GetString(Reader.Read("/hello.txt")));
            Assert.Empty(Reader.Read("/empty.txt"));
            Assert.Equal(new byte[] { 0x42 }, Reader.Read("/one.bin"));
            Assert.Equal(Pattern64(4096), Reader.Read("/block.bin"));
            Assert.Equal(Pattern64(3L * 1024 * 1024 + 17), Reader.Read("/big.bin"));
            Assert.Equal(Pattern64(5000, 3, 1), Reader.Read("/frag.bin"));
            Assert.Equal(Pattern64(12 * 8192), Reader.Read("/exact.bin"));
            Assert.Equal("aaa", Encoding.ASCII.GetString(Reader.Read("/dir/a.txt")));
            Assert.Equal("bbb", Encoding.ASCII.GetString(Reader.Read("/dir/b.txt")));
            Assert.Equal("deep", Encoding.ASCII.GetString(Reader.Read("/dir/nested/deep.txt")));
            Assert.Equal("long", Encoding.ASCII.GetString(
                Reader.Read("/" + new string('n', 200))));

            Assert.Equal("hello.txt", Reader.ReadLink("/link"));
            Assert.Equal(new string('a', 59), Reader.ReadLink("/link59"));
            Assert.Equal(new string('b', 60), Reader.ReadLink("/link60"));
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

        // --------------------------------------------------------------- writer

        [Fact]
        public void Ufs_WriterRoundTrip()
        {
            var Fs = Tree();
            Fs.FsSize = TestSize;

            var Builder = new UfsFsBuilder(Fs.FsSize, "NYATEST");
            Assert.True(Builder.CheckFilesystem(Fs));

            var Data = Build(Fs, "NYATEST");
            Assert.Equal(TestSize, Data.LongLength);
            Assert.True(UfsReader.IsUfs1(Data));

            var Reader = new UfsReader(Data);
            Assert.Equal("NYATEST", Reader.VolumeName);
            CheckTree(Reader);
        }

        [Fact]
        public void Ufs_WriterEmptyFilesystem()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = UfsFsBuilder.MinimumBytes;
            Fs.Fs.Root.Mode = 0x1ED;

            var Builder = new UfsFsBuilder(Fs.FsSize, "EMPTY");
            Assert.True(Builder.CheckFilesystem(Fs));
            var Data = Build(Fs, "EMPTY");

            Assert.Equal(UfsFsBuilder.MinimumBytes, Data.LongLength);
            var Reader = new UfsReader(Data);
            Assert.Empty(Reader.ReadDir("/"));
            Assert.True(Reader.TryGetRootFsItem(out uint User, out uint Group, out uint Mode));
            Assert.Equal(0x1EDu, Mode);
            Assert.True(Reader.IsComplete);
        }

        [Fact]
        public void Ufs_WriterAutoSize()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 0;
            Fs.Fs.Root.Items.Add(new FFile("data.bin", 0, 0, 0x1A4, Pattern64(8L << 20)));

            var Data = Build(Fs, "AUTO");
            Assert.True(Data.LongLength >= (8L << 20));
            Assert.True(Data.LongLength >= UfsFsBuilder.MinimumBytes);
            Assert.Equal(0, Data.LongLength % UfsFsBuilder.BlockSize);
            Assert.True(UfsReader.IsUfs1(Data));
            Assert.Equal("AUTO", new UfsReader(Data).VolumeName);
            Assert.Equal(Pattern64(8L << 20), new UfsReader(Data).Read("/data.bin"));
        }

        [Fact]
        public void Ufs_WriterMinimumSize()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 0;

            var Data = Build(Fs, "AUTO");
            Assert.Equal(UfsFsBuilder.MinimumBytes, Data.LongLength);
            Assert.True(UfsReader.IsUfs1(Data));
            Assert.Empty(new UfsReader(Data).ReadDir("/"));
        }

        [Fact]
        public void Ufs_WriterMultipleCylinderGroups()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 128L << 20;

            var Dir = new FDir("files", 0, 0, 0x1ED);
            for (int I = 0; I < 500; I++)
                Dir.Items.Add(new FFile("files/f" + I.ToString("D4"), 0, 0, 0x1A4,
                    Pattern64(1000 + I, I + 1, 3)));
            Fs.Fs.Root.Items.Add(Dir);

            var Data = Build(Fs, "BIG");
            Assert.Equal(128L << 20, Data.LongLength);

            var Reader = new UfsReader(Data);
            Assert.Equal(500, Reader.ReadDir("/files").Length);
            Assert.Equal(Pattern64(1000 + 499, 500, 3), Reader.Read("/files/f0499"));
            Assert.Equal(Pattern64(1000, 1, 3), Reader.Read("/files/f0000"));
            Assert.True(Reader.IsComplete);
        }

        [Fact]
        public void Ufs_WriterMultiExtentFile()
        {
            // 60 MB does not fit into the data area of one cylinder group of a
            // 128 MiB volume, so the file must be described by several runs and
            // by single/double indirect blocks.
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 128L << 20;
            Fs.Fs.Root.Items.Add(new FFile("huge.bin", 0, 0, 0x1A4, Pattern64(60L << 20, 11, 7)));
            Fs.Fs.Root.Items.Add(new FFile("tail.bin", 0, 0, 0x1A4, Pattern64(2L << 20, 3, 1)));

            var Data = Build(Fs, "EXTENTS");
            var Reader = new UfsReader(Data);
            Assert.Equal(Pattern64(60L << 20, 11, 7), Reader.Read("/huge.bin"));
            Assert.Equal(Pattern64(2L << 20, 3, 1), Reader.Read("/tail.bin"));
            Assert.True(Reader.IsComplete);
        }

        [Fact]
        public void Ufs_WriterManyEntriesInOneDirectory()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = UfsFsBuilder.MinimumBytes;

            var Dir = new FDir("big", 0, 0, 0x1ED);
            for (int I = 0; I < 400; I++)
                Dir.Items.Add(new FFile("big/entry-" + I.ToString("D4") + ".txt", 0, 0, 0x1A4,
                    Encoding.ASCII.GetBytes("e" + I)));
            Fs.Fs.Root.Items.Add(Dir);

            var Reader = new UfsReader(Build(Fs, "MANY"));
            Assert.Equal(400, Reader.ReadDir("/big").Length);
            Assert.Equal("e399", Encoding.ASCII.GetString(Reader.Read("/big/entry-0399.txt")));
            Assert.True(Reader.IsComplete);
        }

        [Fact]
        public void Ufs_WriterDeviceNumbers()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = UfsFsBuilder.MinimumBytes;
            Fs.Fs.Root.Items.Add(new FChar("c", 0, 0, 0x1B6) { Major = 0x1234, Minor = 0xFE });
            Fs.Fs.Root.Items.Add(new FBlock("b", 0, 0, 0x1B6) { Major = 259, Minor = 7 });

            var Reader = new UfsReader(Build(Fs, "DEVS"));
            Assert.Equal(0x1234u, Reader.ReadDevice("/c").Major);
            Assert.Equal(0xFEu, Reader.ReadDevice("/c").Minor);
            Assert.Equal(259u, Reader.ReadDevice("/b").Major);
            Assert.Equal(7u, Reader.ReadDevice("/b").Minor);
        }

        [Fact]
        public void Ufs_WriterRejectsUnsupported()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = TestSize;
            Fs.Fs.Root.Items.Add(new FDir(new string('d', 300), 0, 0, 0x1ED));
            Assert.False(new UfsFsBuilder(Fs.FsSize, "BAD").CheckFilesystem(Fs));

            var Fs2 = new LinuxFilesystem();
            Fs2.FsSize = TestSize;
            Fs2.Fs.Root.Items.Add(new FChar("dev", 0, 0, 0x1B6) { Major = 1, Minor = 0x100 });
            Assert.False(new UfsFsBuilder(Fs2.FsSize, "BAD").CheckFilesystem(Fs2));

            var Fs3 = new LinuxFilesystem();
            Fs3.FsSize = TestSize;
            var File = new FFile("x.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("x"));
            File.Xattrs["user.k"] = Encoding.ASCII.GetBytes("v");
            Fs3.Fs.Root.Items.Add(File);
            Assert.False(new UfsFsBuilder(Fs3.FsSize, "BAD").CheckFilesystem(Fs3));

            var Fs4 = new LinuxFilesystem();
            Fs4.FsSize = TestSize;
            Assert.False(new UfsFsBuilder(Fs4.FsSize, new string('v', 33)).CheckFilesystem(Fs4));

            var Fs5 = new LinuxFilesystem();
            Fs5.FsSize = TestSize;
            Fs5.Fs.Root.Items.Add(new FFile("same.txt", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs5.Fs.Root.Items.Add(new FFile("same.txt", 0, 0, 0x1A4, Array.Empty<byte>()));
            Assert.False(new UfsFsBuilder(Fs5.FsSize, "DUP").CheckFilesystem(Fs5));

            var Fs6 = new LinuxFilesystem();
            Fs6.FsSize = TestSize;
            Fs6.Fs.Root.Items.Add(new FFile("", 0, 0, 0x1A4, Array.Empty<byte>()));
            Assert.False(new UfsFsBuilder(Fs6.FsSize, "EMPTYNAME").CheckFilesystem(Fs6));
        }

        [Fact]
        public void Ufs_WriterTooSmallForContent()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = UfsFsBuilder.MinimumBytes;
            Fs.Fs.Root.Items.Add(new FFile("data.bin", 0, 0, 0x1A4, Pattern64(40L << 20)));

            var Builder = new UfsFsBuilder(Fs.FsSize, "SMALL");
            Populate(Builder, Fs.Fs.Root);
            Assert.Throws<InvalidOperationException>(() => Builder.GetFilesystemImage());
        }

        // --------------------------------------------------------------- reader

        [Theory]
        [InlineData("ufs-32m.img.gz")]
        [InlineData("ufs-48m.img.gz")]
        [InlineData("ufs-64m.img.gz")]
        [InlineData("ufs-128m.img.gz")]
        public void Ufs_ReadMakefsFixtures(string Fixture)
        {
            var Data = ReadFixture(Fixture);
            if (Data == null)
                return;

            Assert.True(UfsReader.IsUfs1(Data));

            var Reader = new UfsReader(Data);
            Assert.True(Reader.TryGetRootFsItem(out uint User, out uint Group, out uint Mode));
            Assert.Equal(0u, User);
            Assert.Equal(0x1EDu, Mode);

            Assert.Equal("hello ufs\n", Encoding.ASCII.GetString(Reader.Read("/hello.txt")));
            Assert.Equal("nested\n", Encoding.ASCII.GetString(Reader.Read("/sub/nested.txt")));
            Assert.Equal(Pattern64(3L * 1024 * 1024 + 17), Reader.Read("/big.bin"));

            Assert.Equal(300, Reader.ReadDir("/many").Length);
            Assert.Equal("entry 000\n",
                Encoding.ASCII.GetString(Reader.Read("/many/file-000.txt")));
            Assert.Equal("entry 299\n",
                Encoding.ASCII.GetString(Reader.Read("/many/file-299.txt")));

            var ModeEntry = Reader.ReadDir("/").Single(E => E.Path == "/mode.txt");
            Assert.Equal(1234u, ModeEntry.User);
            Assert.Equal(5678u, ModeEntry.Group);
            Assert.Equal(0x1E9u, ModeEntry.Mode);

            Assert.Equal("hello.txt", Reader.ReadLink("/link"));
            Assert.Equal(string.Join("/", Enumerable.Repeat("tgt", 40)), Reader.ReadLink("/longlink"));

            Assert.Equal(1u, Reader.ReadDevice("/chardev").Major);
            Assert.Equal(3u, Reader.ReadDevice("/chardev").Minor);
            Assert.Equal(8u, Reader.ReadDevice("/blockdev").Major);
            Assert.Equal(1u, Reader.ReadDevice("/blockdev").Minor);

            Assert.Equal(FilesystemItemType.Fifo,
                Reader.ReadDir("/").Single(E => E.Path == "/fifo").NodeType);
            Assert.DoesNotContain(Reader.ReadDir("/"), E => E.Path == "/missing");

            Assert.True(Reader.IsComplete);
        }

        [Fact]
        public void Ufs_ReaderRejectsUfs2AndGarbage()
        {
            var Data = ReadFixture("ufs-32m.img.gz");
            if (Data == null)
                return;

            var Ufs2 = (byte[])Data.Clone();
            UfsFsBuilder.WriteU32(Ufs2, UfsSuperblock.Offset + UfsSuperblock.Magic, 0x19540119);
            Assert.Equal(2, UfsReader.Detect(Ufs2));
            Assert.False(UfsReader.IsUfs1(Ufs2));
            Assert.Throws<InvalidOperationException>(() => new UfsReader(Ufs2));

            Assert.Equal(0, UfsReader.Detect(new byte[0x3000]));
            Assert.False(UfsReader.IsUfs1(new byte[0x3000]));
        }

        [Fact]
        public void Ufs_ReaderRoundTripThroughWriter()
        {
            var Fs = Tree();
            Fs.FsSize = TestSize;
            var Data = Build(Fs, "ROUND");

            var Plugin = CreatePlugin();
            var Reader = Plugin.GetFilesystemReader(Data);
            var Loaded = new LinuxFilesystem();
            Reader.ReadToFs(Loaded);

            Assert.Equal(FsType.Ufs, Loaded.FilesystemType);
            var LoadedRoot = Loaded.Fs.Root;
            Assert.Equal("hello ufs", Encoding.ASCII.GetString(
                (LoadedRoot.Items.First(I => I.ShortFilename == "hello.txt") as FFile).Content));
            Assert.Equal(Pattern64(3L * 1024 * 1024 + 17),
                (LoadedRoot.Items.First(I => I.ShortFilename == "big.bin") as FFile).Content);

            // Rebuild from the imported tree and re-read it.
            Loaded.FsSize = TestSize;
            var Again = Build(Loaded, "ROUND");
            CheckTree(new UfsReader(Again), false);
        }

        // -------------------------------------------------------------- plugins

        [Fact]
        public void Ufs_PluginStorePipeline()
        {
            var Fs = Tree();
            Fs.FsSize = UfsFsBuilder.MinimumBytes * 2;

            var Plugin = CreatePlugin();
            Assert.Equal(FsType.Ufs, Plugin.FsType);
            Assert.Equal("ufs", Plugin.Format);
            Assert.Contains("ufs1", Plugin.Aliases);
            Assert.Contains("ffs", Plugin.Aliases);
            Assert.Contains("freebsd-ufs", Plugin.Aliases);
            Assert.True(Plugin.SupportRead);
            Assert.True(Plugin.SupportWrite);
            Assert.True(Plugin.CheckFilesystem(Fs));

            var Writer = Plugin.GetFilesystemWriter(Fs);
            Assert.NotNull(Writer);
            Writer.WriteFs(Fs);

            var Image = Writer.RawStream;
            Assert.NotNull(Image);
            Assert.True(UfsReader.IsUfs1(Image));

            // BaseFsWriter (used by the plugin) does not forward sockets; every
            // other item type must survive the pipeline.
            var Reader = Plugin.GetFilesystemReader(Image);
            var Loaded = new LinuxFilesystem();
            Reader.ReadToFs(Loaded);
            Assert.Equal(FsType.Ufs, Loaded.FilesystemType);
            Assert.Equal("hello ufs",
                Encoding.ASCII.GetString((Loaded.Fs.Root.Items
                    .First(I => I.ShortFilename == "hello.txt") as FFile).Content));
            Assert.Equal(320, (Loaded.Fs.Root.Items
                .First(I => I.ShortFilename == "many") as FDir).Items.Count);
            Assert.Contains(Loaded.Fs.Root.Items, I => I.ShortFilename == "fifo");
            Assert.DoesNotContain(Loaded.Fs.Root.Items, I => I.ShortFilename == "sock");
        }

        [Fact]
        public void Ufs_PluginWriterRoundTripFromFixture()
        {
            var Data = ReadFixture("ufs-64m.img.gz");
            if (Data == null)
                return;

            var Plugin = FilesystemDetector.DetectFilesystemPlugin(Data);
            Assert.NotNull(Plugin);
            Assert.Equal(FsType.Ufs, Plugin.FsType);

            var Fs = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Data).ReadToFs(Fs);

            var Writer = Plugin.GetFilesystemWriter(Fs);
            Assert.NotNull(Writer);
            Writer.WriteFs(Fs);

            var Image = Writer.RawStream;
            Assert.NotNull(Image);
            Assert.True(UfsReader.IsUfs1(Image));

            var Reader = new UfsReader(Image);
            Assert.Equal(300, Reader.ReadDir("/many").Length);
            Assert.Equal(Pattern64(3L * 1024 * 1024 + 17), Reader.Read("/big.bin"));
            Assert.Equal("hello.txt", Reader.ReadLink("/link"));
            Assert.True(Reader.IsComplete);
        }

        [Fact]
        public void Ufs_PluginOptionValidation()
        {
            var Plugin = CreatePlugin();

            var Fs = new LinuxFilesystem();
            Assert.True(Plugin.TryApplyOption(Fs, "name", "MYVOL", out string Error));
            Assert.Equal("MYVOL", Fs.GetFilesystemOption("ufs", "name"));
            Assert.False(Plugin.TryApplyOption(Fs, "bogus", "x", out Error));
            Assert.Contains("bogus", Error);

            Fs.FsSize = UfsFsBuilder.MinimumBytes;
            var Writer = Plugin.GetFilesystemWriter(Fs);
            Writer.WriteFs(Fs);
            var Image = Writer.RawStream;

            Assert.Equal("MYVOL", new UfsReader(Image).VolumeName);
        }

        [Fact]
        public void Ufs_PluginRejectsSmallVolume()
        {
            var Plugin = CreatePlugin();
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 16L << 20;

            Assert.False(Plugin.CheckFilesystem(Fs));
        }

        [Fact]
        public void Ufs_BaseFsWriterPipeline()
        {
            var Fs = Tree();
            Fs.FsSize = UfsFsBuilder.MinimumBytes * 2;

            var Image = BuildViaBaseWriter(Fs);
            Assert.True(UfsReader.IsUfs1(Image));

            var Reader = new UfsReader(Image);
            Assert.Equal("hello ufs", Encoding.ASCII.GetString(Reader.Read("/hello.txt")));
            Assert.Equal("deep", Encoding.ASCII.GetString(Reader.Read("/dir/nested/deep.txt")));
            Assert.Null(Reader.ReadDir("/").SingleOrDefault(E => E.Path == "/sock"));
        }

        [Fact]
        public void Ufs_ImageSizeSuggestion()
        {
            var Fs = Tree();
            Fs.FsSize = 0;
            long Size = UfsFsBuilder.ImageSize(Fs);

            Assert.True(Size >= UfsFsBuilder.MinimumBytes);
            Assert.True(Size >= (3L << 20));
            Assert.Equal(0, Size % UfsFsBuilder.BlockSize);

            var Data = Build(Fs, "SUGGEST");
            Assert.Equal(Size, Data.LongLength);
            Assert.Equal(Pattern64(3L * 1024 * 1024 + 17), new UfsReader(Data).Read("/big.bin"));
        }

        private static NyaFs.ImageFormat.Plugins.Base.FilesystemPlugin CreatePlugin() =>
            new NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins.UfsFilesystemPlugin();
    }
}
