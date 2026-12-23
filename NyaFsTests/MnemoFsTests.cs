using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFs.Processor.Scripting.Commands;
using NyaFsMcuFs;
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class MnemoFsTests
    {
        private const int ImageSize = 32 * 16 * 512;
        private const int PageSize = 512;
        private const int PagesPerBlock = 16;
        private const string LongName = "nnnnnnnnnnnnnnnnnnnnnnnnnn.txt";
        private const string UtfName = "\u043f\u0440\u0438\u0432\u0435\u0442.txt";

        private static byte[] GzFixture(string Name)
        {
            string Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "mnemofs", Name);
            Assert.True(System.IO.File.Exists(Path), "Missing fixture " + Path);
            using var Stream = System.IO.File.OpenRead(Path);
            using var Gzip = new GZipStream(Stream, CompressionMode.Decompress);
            using var Out = new MemoryStream();
            Gzip.CopyTo(Out);
            return Out.ToArray();
        }

        private static byte[] Fixture() => GzFixture("mnemofs-sample.bin.gz");

        private static byte[] FillPattern(int Length, int Mul, int Add)
        {
            byte[] B = new byte[Length];
            for (int I = 0; I < Length; I++)
                B[I] = (byte)((I * Mul + Add * (I >> 8) + 1) & 255);
            return B;
        }

        private static MnemoFsImage.Entry Find(MnemoFsImage Image, string Path) =>
            Image.Entries.Single(E => E.Path == Path);

        private static string ExpectedMany(int Index)
        {
            if (Index == 0) return "file 000 v3\n";
            if (Index == 1) return "file 001 v2\n";
            return $"file {Index:D3}\n";
        }

        [Fact]
        public void Parses_Original_NuttX_Mnemofs_Fixture()
        {
            byte[] Data = Fixture();
            Assert.Equal(ImageSize, Data.Length);

            var Image = MnemoFsImage.TryParse(Data);
            Assert.NotNull(Image);
            Assert.True(Image.Complete);
            Assert.Equal(PageSize, Image.PageSize);
            Assert.Equal(PagesPerBlock, Image.PagesPerBlock);
            Assert.Equal(32, Image.BlockCount);
            Assert.Equal(512, Image.TotalPages);
            Assert.Equal(8192, Image.EraseSize);
            Assert.Equal(8, Image.EntriesPerPage);
            Assert.Equal(28u, Image.RootDirBlock);
            Assert.Equal((ushort)1, Image.Version);
            Assert.Equal(0x1EDu, Image.RootMode);
            Assert.Equal(29, Image.Entries.Length);
            Assert.Equal(25, Image.Entries.Count(E => !E.IsDirectory));
            Assert.Equal(4, Image.Entries.Count(E => E.IsDirectory));
            Assert.All(Image.Entries, E =>
            {
                if (E.IsDirectory) Assert.Equal(0x1EDu, E.Mode);
                else Assert.Equal(0x1A4u, E.Mode);
                Assert.Equal(DateTime.MinValue, E.Created);
                Assert.Equal(DateTime.MinValue, E.Modified);
            });
            Assert.DoesNotContain(Image.Entries, E => E.Path == "gone.txt");
            Assert.DoesNotContain(Image.Entries, E => E.Path == "tempdir");
            Assert.DoesNotContain(Image.Entries, E => E.Path == "rename_me.txt");

            var Reader = new MnemoFsReader(Data);
            Assert.True(Reader.IsComplete);
            Assert.Equal(ImageSize, Reader.TotalSize);
            Assert.True(Reader.TryGetRootFsItem(out uint U, out uint G, out uint M));
            Assert.Equal(0u, U);
            Assert.Equal(0u, G);
            Assert.Equal(0x1EDu, M);

            Assert.Equal("Hello MNEMOFS v2!\n", Encoding.ASCII.GetString(Reader.Read("hello.txt")));
            Assert.Equal("Hello MNEMOFS v2!\n", Encoding.ASCII.GetString(Reader.Read("/hello.txt")));
            Assert.Empty(Reader.Read("empty.bin"));
            Assert.Equal(new byte[] { 1, 2, 3, 0, 0, 0, 0, 0 }, Reader.Read("trail.bin"));
            Assert.Equal(FillPattern(100, 1, 0), Reader.Read("config.bin"));
            Assert.Equal(FillPattern(5000, 37, 5), Reader.Read("big.bin"));
            Assert.Equal(FillPattern(9000, 11, 3), Reader.Read("huge.bin"));
            Assert.Equal("30-byte name\n", Encoding.ASCII.GetString(Reader.Read(LongName)));
            Assert.Equal("utf8 content\n", Encoding.UTF8.GetString(Reader.Read(UtfName)));
            Assert.Equal("renamed content\n", Encoding.ASCII.GetString(Reader.Read("renamed.txt")));
            Assert.Equal("nested\n", Encoding.ASCII.GetString(Reader.Read("dir1/nested.txt")));
            Assert.Equal(FillPattern(1000, 13, 7), Reader.Read("dir1/deep/leaf.bin"));
            for (int I = 0; I < 14; I++)
                Assert.Equal(ExpectedMany(I),
                    Encoding.ASCII.GetString(Reader.Read($"many/f{I:D3}.txt")));
            Assert.Null(Reader.Read("gone.txt"));
            Assert.Null(Reader.Read("rename_me.txt"));
            Assert.Null(Reader.Read("HELLO.TXT"));
            Assert.Null(Reader.Read("dir1"));
            Assert.Null(Reader.ReadLink("hello.txt"));
            Assert.Null(Reader.ReadDevice("hello.txt"));

            var Root = Reader.ReadDir("/");
            Assert.Equal(12, Root.Length);
            Assert.Contains(Root, E => E.Path == "hello.txt" && E.Size == 18);
            Assert.Contains(Root, E => E.Path == "empty.bin" && E.Size == 0);
            Assert.Contains(Root, E => E.Path == "big.bin" && E.Size == 5000);
            Assert.Contains(Root, E => E.Path == "dir1" && E.NodeType == FilesystemItemType.Directory);
            Assert.Contains(Root, E => E.Path == "empty_dir" && E.NodeType == FilesystemItemType.Directory);
            Assert.Contains(Root, E => E.Path == "many" && E.NodeType == FilesystemItemType.Directory);
            Assert.All(Root, E =>
            {
                Assert.Equal(0u, E.User);
                Assert.Equal(0u, E.Group);
                Assert.Equal(DateTime.MinValue, E.Modified);
            });
            Assert.Equal(2, Reader.ReadDir("dir1").Length);
            Assert.Single(Reader.ReadDir("dir1/deep"));
            Assert.Empty(Reader.ReadDir("empty_dir"));
            Assert.Equal(14, Reader.ReadDir("many").Length);
            Assert.Empty(Reader.ReadDir("hello.txt"));
            Assert.Empty(Reader.ReadDir("missing"));

            var Dir1 = Find(Image, "dir1");
            Assert.True(Dir1.IsDirectory);
            Assert.InRange(Dir1.Location, 1u, 31u);
            var Deep = Find(Image, "dir1/deep");
            Assert.True(Deep.IsDirectory);
            Assert.InRange(Deep.Location, 1u, 31u);
            var Big = Find(Image, "big.bin");
            Assert.False(Big.IsDirectory);
            Assert.InRange(Big.Location, 0u, 511u);
            Assert.Equal(5000u, Big.StoredSize);
            var Empty = Find(Image, "empty.bin");
            Assert.Equal(0u, Empty.StoredSize);
            Assert.InRange(Empty.Location, 1u, 511u);

            var Plugin = new MnemoFsFilesystemPlugin();
            Assert.Equal("mnemofs", Plugin.Format);
            Assert.True(Plugin.SupportRead);
            Assert.True(Plugin.SupportWrite);
            Assert.Contains("mnemofs", Plugin.Aliases);
            Assert.Contains("nuttx-mnemofs", Plugin.Aliases);
            Assert.False(string.IsNullOrWhiteSpace(Plugin.Description));
            Assert.Equal(3, Plugin.Options.Length);
            Assert.True(Plugin.DetectFilesystem(new ImageData(Data)));
            Assert.False(Plugin.DetectFilesystem(new ImageData(new byte[1024])));
            Assert.False(Plugin.DetectFilesystem(new ImageData(Encoding.ASCII.GetBytes("MNEMOFS"))));
        }

        [Fact]
        public void Checksums_Namehash_And_Ctz_Vectors()
        {
            byte[] RootMeta = { 0xC5, 0x1C, 0x00, 0x00, 0x00 };
            Assert.Equal(0x67, MnemoFsImage.Crc8(RootMeta, 0, 5));
            Assert.Equal(0xBC, MnemoFsImage.FoldedHash8(RootMeta, 0, 5));
            byte[] Vector = Encoding.ASCII.GetBytes("123456789");
            Assert.Equal(0x52, MnemoFsImage.FoldedHash8(Vector, 0, Vector.Length));
            Assert.Equal((ushort)0x53D0, MnemoFsImage.NameHash(Vector, Vector.Length));
            Assert.Equal((ushort)0xA0AB, MnemoFsImage.NameHash("hello.txt"));

            Assert.Equal(0, MnemoFsImage.Nptrs(0));
            Assert.Equal(1, MnemoFsImage.Nptrs(1));
            Assert.Equal(2, MnemoFsImage.Nptrs(2));
            Assert.Equal(1, MnemoFsImage.Nptrs(3));
            Assert.Equal(3, MnemoFsImage.Nptrs(4));
            Assert.Equal(512, MnemoFsImage.UnitDataArea(0, 512));
            Assert.Equal(508, MnemoFsImage.UnitDataArea(1, 512));
            Assert.Equal(504, MnemoFsImage.UnitDataArea(2, 512));
            Assert.True(MnemoFsImage.FinalIndexFromSize(512, 0, out uint F0));
            Assert.Equal(0u, F0);
            Assert.True(MnemoFsImage.FinalIndexFromSize(512, 512, out uint F512));
            Assert.Equal(0u, F512);
            Assert.True(MnemoFsImage.FinalIndexFromSize(512, 513, out uint F513));
            Assert.Equal(1u, F513);
        }

        [Fact]
        public void Writer_RoundTrips_Fixture_Through_Store()
        {
            byte[] Official = Fixture();
            string Temp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nyafs-mnemofs-" + Guid.NewGuid().ToString("N") + ".bin");
            string Out = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nyafs-mnemofs-out-" + Guid.NewGuid().ToString("N") + ".bin");
            File.WriteAllBytes(Temp, Official);
            try
            {
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new MnemoFsFilesystemPlugin());
                Proc.Process(Parser.ParseScript("t", new[] { "load \"" + Temp + "\"" }));
                var Fs = Proc.GetFs();
                Assert.NotNull(Fs);
                Assert.True(Fs.Loaded);
                Assert.Equal("mnemofs", Fs.FilesystemFormat);
                Assert.Equal(ImageSize, Fs.FsSize);
                Assert.Equal("512", Fs.GetFilesystemOption("mnemofs", "page-size"));
                Assert.Equal("16", Fs.GetFilesystemOption("mnemofs", "pages-per-block"));
                Assert.Equal("32", Fs.GetFilesystemOption("mnemofs", "blocks"));
                var Result = new Store().Get(new ScriptArgs(1, new[] { Out, "ramfs", "mnemofs" })).Exec(Proc);
                Assert.Equal(ScriptStepStatus.Ok, Result.Status);
                byte[] Built = File.ReadAllBytes(Out);
                Assert.Equal(ImageSize, Built.Length);

                var Image = MnemoFsImage.TryParse(Built);
                Assert.NotNull(Image);
                Assert.True(Image.Complete);
                Assert.Equal(PageSize, Image.PageSize);
                Assert.Equal(PagesPerBlock, Image.PagesPerBlock);
                Assert.Equal(32, Image.BlockCount);
                Assert.Equal(1u, Image.RootDirBlock);
                Assert.Equal(29, Image.Entries.Length);
                Assert.Equal(25, Image.Entries.Count(E => !E.IsDirectory));
                Assert.Equal(4, Image.Entries.Count(E => E.IsDirectory));
                Assert.All(Image.Entries, E =>
                {
                    if (E.IsDirectory) Assert.Equal(0x1EDu, E.Mode);
                    else Assert.Equal(0x1A4u, E.Mode);
                });
                var Reader = new MnemoFsReader(Built);
                Assert.Equal("Hello MNEMOFS v2!\n", Encoding.ASCII.GetString(Reader.Read("hello.txt")));
                Assert.Equal(FillPattern(5000, 37, 5), Reader.Read("big.bin"));
                Assert.Equal(FillPattern(9000, 11, 3), Reader.Read("huge.bin"));
                Assert.Equal(FillPattern(1000, 13, 7), Reader.Read("dir1/deep/leaf.bin"));
                Assert.Empty(Reader.Read("empty.bin"));
                Assert.Equal("utf8 content\n", Encoding.UTF8.GetString(Reader.Read(UtfName)));
                Assert.Equal("30-byte name\n", Encoding.ASCII.GetString(Reader.Read(LongName)));
                Assert.Equal("renamed content\n", Encoding.ASCII.GetString(Reader.Read("renamed.txt")));
                for (int I = 0; I < 14; I++)
                    Assert.Equal(ExpectedMany(I),
                        Encoding.ASCII.GetString(Reader.Read($"many/f{I:D3}.txt")));
                Assert.Empty(Reader.ReadDir("empty_dir"));
                Assert.Null(Reader.Read("gone.txt"));
            }
            finally
            {
                if (File.Exists(Temp)) File.Delete(Temp);
                if (File.Exists(Out)) File.Delete(Out);
            }
        }

        [Fact]
        public void Writer_Builds_New_Tree_Sizes_Times_And_Minimal_Empty_Image()
        {
            var Builder = new MnemoFsBuilder(0, 256, 8, 24);
            Builder.Directory("/", 0, 0, 0x1ED);
            Builder.Directory("/dir", 0, 0, 0x1ED);
            Builder.Directory("/dir/deep", 0, 0, 0x1ED);
            Builder.Directory("/void", 0, 0, 0x1ED);
            Builder.Directory("/many", 0, 0, 0x1ED);
            Builder.File("/hello.txt", Encoding.ASCII.GetBytes("Hello new MNEMOFS\n"), 0, 0, 0x1A4);
            Builder.File("/empty", Array.Empty<byte>(), 0, 0, 0x180);
            Builder.File("/dir/comp.txt", FillPattern(5000, 37, 5), 0, 0, 0x1A4);
            Builder.File("/dir/deep/leaf.bin", FillPattern(1000, 13, 7), 0, 0, 0x1A4);
            for (int I = 0; I < 10; I++)
                Builder.File($"/many/f{I:D3}.txt",
                    Encoding.ASCII.GetBytes($"file {I:D3}\n"), 0, 0, 0x1A4);
            DateTime Created = new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            DateTime Modified = new DateTime(2024, 2, 3, 4, 5, 6, DateTimeKind.Utc);
            Builder.SetItemTimes("/hello.txt", Created, Modified);
            byte[] Built = Builder.GetFilesystemImage();
            Assert.Equal(24 * 8 * 256, Built.Length);

            var Image = MnemoFsImage.TryParse(Built);
            Assert.NotNull(Image);
            Assert.True(Image.Complete);
            Assert.Equal(256, Image.PageSize);
            Assert.Equal(8, Image.PagesPerBlock);
            Assert.Equal(24, Image.BlockCount);
            Assert.Equal(192, Image.TotalPages);
            Assert.Equal(2048, Image.EraseSize);
            Assert.Equal(4, Image.EntriesPerPage);
            Assert.Equal(1u, Image.RootDirBlock);
            Assert.Equal(0x1EDu, Image.RootMode);
            Assert.Equal(18, Image.Entries.Length);
            Assert.Equal(14, Image.Entries.Count(E => !E.IsDirectory));
            Assert.Equal(4, Image.Entries.Count(E => E.IsDirectory));
            Assert.All(Image.Entries, E =>
            {
                if (E.IsDirectory) Assert.Equal(0x1EDu, E.Mode);
                else if (E.Path == "empty") Assert.Equal(0x180u, E.Mode);
                else Assert.Equal(0x1A4u, E.Mode);
            });
            var Hello = Find(Image, "hello.txt");
            Assert.Equal(Created, Hello.Created);
            Assert.Equal(Modified, Hello.Modified);
            var Reader = new MnemoFsReader(Built);
            Assert.Equal("Hello new MNEMOFS\n", Encoding.ASCII.GetString(Reader.Read("hello.txt")));
            Assert.Empty(Reader.Read("empty"));
            Assert.Equal(FillPattern(5000, 37, 5), Reader.Read("dir/comp.txt"));
            Assert.Equal(FillPattern(1000, 13, 7), Reader.Read("dir/deep/leaf.bin"));
            for (int I = 0; I < 10; I++)
                Assert.Equal($"file {I:D3}\n",
                    Encoding.ASCII.GetString(Reader.Read($"many/f{I:D3}.txt")));
            Assert.Empty(Reader.ReadDir("void"));
            var EmptyFile = Find(Image, "empty");
            Assert.Equal(0u, EmptyFile.StoredSize);
            Assert.InRange(EmptyFile.Location, 5u, 191u);
            var Comp = Find(Image, "dir/comp.txt");
            Assert.Equal(5000u, Comp.StoredSize);
            var DirLocs = Image.Entries.Where(E => E.IsDirectory).Select(E => E.Location).ToList();
            Assert.Equal(DirLocs.Count, DirLocs.Distinct().Count());
            Assert.All(DirLocs, L => Assert.InRange(L, 1u, 23u));

            byte[] Empty = new MnemoFsBuilder(0, 512, 16, 2).GetFilesystemImage();
            Assert.Equal(2 * 16 * 512, Empty.Length);
            var EmptyImage = MnemoFsImage.TryParse(Empty);
            Assert.NotNull(EmptyImage);
            Assert.True(EmptyImage.Complete);
            Assert.Empty(EmptyImage.Entries);
            Assert.Equal(1u, EmptyImage.RootDirBlock);
            Assert.Equal(2, EmptyImage.BlockCount);
            Assert.Empty(new MnemoFsReader(Empty).ReadDir("/"));

            byte[] FromSize = new MnemoFsBuilder(8 * 2048, 256, 8, 0).GetFilesystemImage();
            Assert.Equal(8 * 2048, FromSize.Length);
            var SizeImage = MnemoFsImage.TryParse(FromSize);
            Assert.NotNull(SizeImage);
            Assert.Equal(8, SizeImage.BlockCount);
            Assert.Equal(256, SizeImage.PageSize);
        }

        [Fact]
        public void Writer_Rejects_Invalid_Tree_Geometry_And_Capacity()
        {
            Assert.True(MnemoFsBuilder.ValidateName("abc", out byte[] Bytes, out _));
            Assert.Equal(3, Bytes.Length);
            Assert.False(MnemoFsBuilder.ValidateName("", out _, out _));
            Assert.False(MnemoFsBuilder.ValidateName(".", out _, out _));
            Assert.False(MnemoFsBuilder.ValidateName("..", out _, out _));
            Assert.False(MnemoFsBuilder.ValidateName("a/b", out _, out _));
            Assert.False(MnemoFsBuilder.ValidateName("a\\b", out _, out _));
            Assert.False(MnemoFsBuilder.ValidateName(new string('x', 31), out _, out _));
            Assert.True(MnemoFsBuilder.ValidateName(new string('x', 30), out _, out _));
            Assert.False(MnemoFsBuilder.ValidateName("\uD800", out _, out _));

            Assert.False(MnemoFsBuilder.ValidateGeometry(0, 100, 16, 0, out _, out _, out _));
            Assert.False(MnemoFsBuilder.ValidateGeometry(0, 32, 16, 0, out _, out _, out _));
            Assert.False(MnemoFsBuilder.ValidateGeometry(0, 512, 1, 0, out _, out _, out _));
            Assert.False(MnemoFsBuilder.ValidateGeometry(0, 512, 16, 1, out _, out _, out _));
            Assert.False(MnemoFsBuilder.ValidateGeometry(1000, 512, 16, 0, out _, out _, out _));
            Assert.False(MnemoFsBuilder.ValidateGeometry(16 * 8192, 512, 16, 17, out _, out _, out _));
            Assert.False(MnemoFsBuilder.ValidateGeometry(0, 512, 16, 100000, out _, out _, out _));

            var Link = new MnemoFsBuilder();
            Link.SymLink("/L", "T", 0, 0, 0x1FF);
            Assert.Throws<InvalidOperationException>(() => Link.GetFilesystemImage());

            var Block = new MnemoFsBuilder();
            Block.Block("/D", 1, 2, 0, 0, 0x600);
            Assert.Throws<InvalidOperationException>(() => Block.GetFilesystemImage());

            var Char = new MnemoFsBuilder();
            Char.Char("/C", 1, 2, 0, 0, 0x600);
            Assert.Throws<InvalidOperationException>(() => Char.GetFilesystemImage());

            var Fifo = new MnemoFsBuilder();
            Fifo.Fifo("/P", 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => Fifo.GetFilesystemImage());

            var Socket = new MnemoFsBuilder();
            Socket.Socket("/S", 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => Socket.GetFilesystemImage());

            var Long = new MnemoFsBuilder();
            Long.File("/" + new string('x', 31), new byte[] { 1 }, 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => Long.GetFilesystemImage());

            var Dot = new MnemoFsBuilder();
            Dot.File("/..", new byte[] { 1 }, 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => Dot.GetFilesystemImage());

            var Dup = new MnemoFsBuilder();
            Dup.File("/a", new byte[] { 1 }, 0, 0, 0x1A4);
            Dup.File("/a", new byte[] { 2 }, 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => Dup.GetFilesystemImage());

            var Conflict = new MnemoFsBuilder();
            Conflict.File("/a", new byte[] { 1 }, 0, 0, 0x1A4);
            Conflict.File("/a/b", new byte[] { 2 }, 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => Conflict.GetFilesystemImage());

            var EmptyPath = new MnemoFsBuilder();
            EmptyPath.File("/", new byte[] { 1 }, 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => EmptyPath.GetFilesystemImage());

            // ppb=2/page512 gives one entry page with 8 slots.
            var TooMany = new MnemoFsBuilder(0, 512, 2, 4);
            for (int I = 0; I < 9; I++)
                TooMany.File($"/f{I}", Array.Empty<byte>(), 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => TooMany.GetFilesystemImage());

            // 2 blocks = superblock + root, no data pages for a file.
            var NoRoom = new MnemoFsBuilder(0, 512, 16, 2);
            NoRoom.File("/a", new byte[] { 1 }, 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => NoRoom.GetFilesystemImage());

            // 2 blocks allow root only; a subdirectory needs another block.
            var NoDirBlock = new MnemoFsBuilder(0, 512, 16, 2);
            NoDirBlock.Directory("/d", 0, 0, 0x1ED);
            Assert.Throws<InvalidOperationException>(() => NoDirBlock.GetFilesystemImage());
        }

        [Fact]
        public void Reader_Handles_Damaged_Images()
        {
            byte[] Sample = Fixture();
            Assert.Null(MnemoFsImage.TryParse(null));
            Assert.Null(MnemoFsImage.TryParse(new byte[10]));
            Assert.Null(MnemoFsImage.TryParse(Sample.Take(Sample.Length - 10).ToArray()));

            byte[] BadMagic = (byte[])Sample.Clone();
            BadMagic[0] ^= 0xFF;
            Assert.Null(MnemoFsImage.TryParse(BadMagic));

            byte[] BadRootDir = (byte[])Sample.Clone();
            MnemoFsImage.WriteU32(BadRootDir, 20, 99);
            Assert.Null(MnemoFsImage.TryParse(BadRootDir));

            byte[] BadRootMeta = (byte[])Sample.Clone();
            int RootOff = 28 * 8192;
            BadRootMeta[RootOff + 5] ^= 0xFF;
            Assert.Null(MnemoFsImage.TryParse(BadRootMeta));

            // Corrupt the first live root dirent checksum: it is dropped and
            // the image is marked incomplete instead of failing the mount.
            byte[] BadDirent = (byte[])Sample.Clone();
            int FirstSlot = RootOff + 512;
            Assert.Equal((byte)131, BadDirent[FirstSlot]);
            BadDirent[FirstSlot + 63] ^= 0xFF;
            var Partial = MnemoFsImage.TryParse(BadDirent);
            Assert.NotNull(Partial);
            Assert.False(Partial.Complete);
            Assert.True(Partial.Entries.Length < 29);

            // Corrupt a subdirectory dirmeta checksum: the dir1 entry is
            // visible (root chain is intact) but its children are not loaded.
            var GoodImage = MnemoFsImage.TryParse(Sample);
            Assert.NotNull(GoodImage);
            int Dir1Block = (int)Find(GoodImage, "dir1").Location;
            byte[] BadSubdir = (byte[])Sample.Clone();
            BadSubdir[Dir1Block * 8192 + 5] ^= 0xFF;
            var Sub = MnemoFsImage.TryParse(BadSubdir);
            Assert.NotNull(Sub);
            Assert.False(Sub.Complete);
            Assert.Contains(Sub.Entries, E => E.Path == "dir1");
            Assert.DoesNotContain(Sub.Entries, E => E.Path == "dir1/nested.txt");

            // Corrupt a CTZ backward pointer in a freshly built two-page file.
            var Builder = new MnemoFsBuilder(0, 256, 8, 4);
            Builder.File("/bad.bin", FillPattern(300, 7, 3), 0, 0, 0x1A4);
            byte[] One = Builder.GetFilesystemImage();
            var OneImage = MnemoFsImage.TryParse(One);
            Assert.NotNull(OneImage);
            uint HeadPage = Find(OneImage, "bad.bin").Location;
            MnemoFsImage.WriteU32(One, (int)HeadPage * 256 + 256 - 4, 0);
            var BadPtr = MnemoFsImage.TryParse(One);
            Assert.NotNull(BadPtr);
            Assert.False(BadPtr.Complete);
            var BadEntry = Find(BadPtr, "bad.bin");
            Assert.Empty(BadEntry.Content);
        }
    }
}
