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
    public class CoffeeTests
    {
        private const int ImageSize = 512 * 1024;

        private static byte[] GzFixture(string Name)
        {
            string Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "coffee", Name);
            Assert.True(System.IO.File.Exists(Path), "Missing fixture " + Path);
            using var Stream = System.IO.File.OpenRead(Path);
            using var Gzip = new GZipStream(Stream, CompressionMode.Decompress);
            using var Out = new MemoryStream();
            Gzip.CopyTo(Out);
            return Out.ToArray();
        }

        private static byte[] FillPattern(int Length, int Mul, int Add)
        {
            byte[] B = new byte[Length];
            for (int I = 0; I < Length; I++)
                B[I] = (byte)((I * Mul + Add * (I >> 8) + 1) & 255);
            if ((Length > 0) && (B[Length - 1] == 0))
                B[Length - 1] = 1;
            return B;
        }

        private static byte[] ExpectedConfig() => FillPattern(100, 1, 0);

        private static byte[] ExpectedModified()
        {
            byte[] B = FillPattern(1500, 11, 3);
            byte[] P1 = FillPattern(20, 3, 7);
            byte[] P2 = FillPattern(30, 5, 9);
            byte[] P3 = FillPattern(10, 7, 11);
            Buffer.BlockCopy(P1, 0, B, 50, P1.Length);
            Buffer.BlockCopy(P2, 0, B, 300, P2.Length);
            Buffer.BlockCopy(P3, 0, B, 100, P3.Length);
            return B;
        }

        private static void SetLogicalInPhysical(byte[] RawPhysical, int Offset, byte Value)
        {
            RawPhysical[Offset] = (byte)(Value ^ 0xFF);
        }

        [Fact]
        public void Parses_Real_Contiki_Coffee_Fixture()
        {
            byte[] Data = GzFixture("coffee-sample.bin.gz");
            Assert.Equal(ImageSize, Data.Length);

            var Image = CoffeeImage.TryParse(Data);
            Assert.NotNull(Image);
            Assert.True(Image.Complete);
            Assert.True(Image.Physical);
            Assert.Equal(2048, Image.PageCount);
            Assert.Equal(10, Image.ValidHeaders);
            Assert.Equal(7, Image.Entries.Length);
            Assert.Equal(new[]
            {
                "hello.txt", "empty.txt", "config.bin", "big.bin",
                "trail.bin", "modified.bin", "longfilename15"
            }, Image.Entries.Select(E => E.Name).ToArray());

            var Reader = new CoffeeReader(Data);
            Assert.True(Reader.IsComplete);
            Assert.Equal(ImageSize, Reader.TotalSize);
            Assert.True(Reader.TryGetRootFsItem(out uint U, out uint G, out uint M));
            Assert.Equal(0u, U);
            Assert.Equal(0u, G);
            Assert.Equal(0x1EDu, M);
            Assert.Equal("Hello Coffee!\n", Encoding.ASCII.GetString(Reader.Read("hello.txt")));
            Assert.Empty(Reader.Read("empty.txt"));
            Assert.Equal(ExpectedConfig(), Reader.Read("config.bin"));
            Assert.Equal(FillPattern(5000, 37, 5), Reader.Read("big.bin"));
            Assert.Equal("abc", Encoding.ASCII.GetString(Reader.Read("trail.bin")));
            Assert.Equal(3, Reader.Read("trail.bin").Length);
            Assert.Equal(ExpectedModified(), Reader.Read("modified.bin"));
            Assert.Equal("fifteen chars\n", Encoding.ASCII.GetString(Reader.Read("longfilename15")));
            Assert.Null(Reader.Read("deleted.bin"));
            Assert.Null(Reader.Read("missing.bin"));
            Assert.Null(Reader.Read("hello.txt/x"));
            Assert.Null(Reader.ReadLink("hello.txt"));
            Assert.Null(Reader.ReadDevice("hello.txt"));

            var Root = Reader.ReadDir("/");
            Assert.Equal(7, Root.Length);
            Assert.All(Root, E =>
            {
                Assert.Equal(FilesystemItemType.File, E.NodeType);
                Assert.Equal(0x1A4u, E.Mode);
            });
            Assert.Contains(Root, E => E.Path == "hello.txt" && E.Size == 14);
            Assert.Contains(Root, E => E.Path == "empty.txt" && E.Size == 0);
            Assert.Contains(Root, E => E.Path == "big.bin" && E.Size == 5000);
            Assert.Contains(Root, E => E.Path == "modified.bin" && E.Size == 1500);
            Assert.Contains(Root, E => E.Path == "trail.bin" && E.Size == 3);
            Assert.Empty(Reader.ReadDir("hello.txt"));
            Assert.Empty(Reader.ReadDir("sub"));

            var Plugin = new CoffeeFilesystemPlugin();
            Assert.Equal("coffee", Plugin.Format);
            Assert.True(Plugin.SupportRead);
            Assert.True(Plugin.SupportWrite);
            Assert.Contains("contiki-coffee", Plugin.Aliases);
            Assert.Contains("coffee", Plugin.Aliases);
            Assert.Contains(Plugin.Options, O => O.Name == "physical");
            Assert.False(string.IsNullOrWhiteSpace(Plugin.Description));
            Assert.True(Plugin.DetectFilesystem(new ImageData(Data)));
            Assert.False(Plugin.DetectFilesystem(new ImageData(new byte[ImageSize])));
            Assert.False(Plugin.DetectFilesystem(new ImageData(new byte[100])));
        }

        [Fact]
        public void Parses_Official_Empty_Coffee_Image()
        {
            byte[] Data = GzFixture("coffee-empty.bin.gz");
            Assert.Equal(ImageSize, Data.Length);
            Assert.All(Data, B => Assert.Equal(0xFF, B));

            Assert.Null(CoffeeImage.TryParse(Data, true));
            Assert.False(new CoffeeFilesystemPlugin().DetectFilesystem(new ImageData(Data)));

            var Image = CoffeeImage.TryParse(Data, false);
            Assert.NotNull(Image);
            Assert.True(Image.Physical);
            Assert.True(Image.Complete);
            Assert.Empty(Image.Entries);
            Assert.Equal(0, Image.ValidHeaders);

            var Reader = new CoffeeReader(Data);
            Assert.True(Reader.IsComplete);
            Assert.Equal(ImageSize, Reader.TotalSize);
            Assert.Empty(Reader.ReadDir("/"));
            Assert.Null(Reader.Read("anything"));
        }

        [Fact]
        public void Writer_Empty_Image_Matches_Official_Physically_And_Logically()
        {
            byte[] Official = GzFixture("coffee-empty.bin.gz");
            byte[] Physical = new CoffeeBuilder(ImageSize, true).GetFilesystemImage();
            Assert.Equal(Official, Physical);

            byte[] Logical = new CoffeeBuilder(ImageSize, false).GetFilesystemImage();
            Assert.Equal(ImageSize, Logical.Length);
            Assert.All(Logical, B => Assert.Equal(0x00, B));
            Assert.Equal(Physical, Logical.Select(B => (byte)(B ^ 0xFF)).ToArray());
        }

        [Fact]
        public void Writer_RoundTrips_Real_Fixture_Through_Store()
        {
            byte[] Fixture = GzFixture("coffee-sample.bin.gz");
            string Temp = Path.Combine(Path.GetTempPath(), "nyafs-coffee-" + Guid.NewGuid().ToString("N") + ".bin");
            string Out = Path.Combine(Path.GetTempPath(), "nyafs-coffee-out-" + Guid.NewGuid().ToString("N") + ".bin");
            File.WriteAllBytes(Temp, Fixture);

            try
            {
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new CoffeeFilesystemPlugin());
                Proc.Process(Parser.ParseScript("t", new[] { "load \"" + Temp + "\"" }));
                var Fs = Proc.GetFs();
                Assert.NotNull(Fs);
                Assert.True(Fs.Loaded);
                Assert.Equal("coffee", Fs.FilesystemFormat);
                Assert.Equal(ImageSize, Fs.FsSize);
                Assert.Equal("true", Fs.GetFilesystemOption("coffee", "physical"));

                var Result = new Store().Get(new ScriptArgs(1, new[] { Out, "ramfs", "coffee" })).Exec(Proc);
                Assert.Equal(ScriptStepStatus.Ok, Result.Status);

                byte[] Built = File.ReadAllBytes(Out);
                Assert.Equal(ImageSize, Built.Length);
                var Image = CoffeeImage.TryParse(Built);
                Assert.NotNull(Image);
                Assert.True(Image.Complete);
                Assert.True(Image.Physical);
                Assert.Equal(7, Image.Entries.Length);

                var Reader = new CoffeeReader(Built);
                Assert.Equal("Hello Coffee!\n", Encoding.ASCII.GetString(Reader.Read("hello.txt")));
                Assert.Equal(ExpectedConfig(), Reader.Read("config.bin"));
                Assert.Equal(FillPattern(5000, 37, 5), Reader.Read("big.bin"));
                Assert.Equal("abc", Encoding.ASCII.GetString(Reader.Read("trail.bin")));
                Assert.Equal(ExpectedModified(), Reader.Read("modified.bin"));
                Assert.Equal("fifteen chars\n", Encoding.ASCII.GetString(Reader.Read("longfilename15")));
                Assert.Empty(Reader.Read("empty.txt"));
                Assert.Null(Reader.Read("deleted.bin"));
            }
            finally
            {
                if (File.Exists(Temp)) File.Delete(Temp);
                if (File.Exists(Out)) File.Delete(Out);
            }
        }

        [Fact]
        public void Writer_Builds_Auto_And_Logical_And_Explicit_Images()
        {
            var Builder = new CoffeeBuilder(0, true);
            Builder.File("/hello", Encoding.ASCII.GetBytes("hello"), 0, 0, 0x1A4);
            Builder.File("/empty", Array.Empty<byte>(), 0, 0, 0x1A4);
            Builder.File("/data", FillPattern(1000, 13, 5), 0, 0, 0x1A4);
            byte[] ImageBytes = Builder.GetFilesystemImage();
            Assert.Equal(ImageBytes.Length % CoffeeImage.PageSize, 0);
            var Image = CoffeeImage.TryParse(ImageBytes);
            Assert.NotNull(Image);
            Assert.True(Image.Complete);
            Assert.True(Image.Physical);
            Assert.Equal(3, Image.Entries.Length);
            Assert.Equal("hello", Encoding.ASCII.GetString(Image.Entries.Single(E => E.Name == "hello").Content));
            Assert.Empty(Image.Entries.Single(E => E.Name == "empty").Content);
            Assert.Equal(FillPattern(1000, 13, 5), Image.Entries.Single(E => E.Name == "data").Content);

            var LogicalBuilder = new CoffeeBuilder(4096, false);
            LogicalBuilder.File("/note.txt", Encoding.ASCII.GetBytes("logical erased-00 image"), 0, 0, 0x1A4);
            byte[] LogicalBytes = LogicalBuilder.GetFilesystemImage();
            Assert.Equal(4096, LogicalBytes.Length);
            var LogicalImage = CoffeeImage.TryParse(LogicalBytes);
            Assert.NotNull(LogicalImage);
            Assert.False(LogicalImage.Physical);
            Assert.True(LogicalImage.Complete);
            Assert.Equal("logical erased-00 image",
                Encoding.ASCII.GetString(LogicalImage.Entries.Single().Content));
        }

        [Fact]
        public void Writer_Rejects_Invalid_Tree_And_Options()
        {
            var Dir = new CoffeeBuilder(4096, true);
            Dir.Directory("/sub", 0, 0, 0x1ED);
            Assert.Throws<InvalidOperationException>(() => Dir.GetFilesystemImage());

            var Nested = new CoffeeBuilder(4096, true);
            Nested.File("/sub/file.txt", new byte[] { 1 }, 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => Nested.GetFilesystemImage());

            var LongName = new CoffeeBuilder(4096, true);
            LongName.File("/1234567890123456", new byte[] { 1 }, 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => LongName.GetFilesystemImage());

            var Duplicate = new CoffeeBuilder(4096, true);
            Duplicate.File("/a", new byte[] { 1 }, 0, 0, 0x1A4);
            Duplicate.File("/a", new byte[] { 2 }, 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => Duplicate.GetFilesystemImage());

            var TrailingZero = new CoffeeBuilder(4096, true);
            TrailingZero.File("/a", new byte[] { 1, 2, 0 }, 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => TrailingZero.GetFilesystemImage());

            var Link = new CoffeeBuilder(4096, true);
            Link.SymLink("/a", "b", 0, 0, 0x1FF);
            Assert.Throws<InvalidOperationException>(() => Link.GetFilesystemImage());

            var Device = new CoffeeBuilder(4096, true);
            Device.Block("/d", 8, 1, 0, 0, 0x600);
            Assert.Throws<InvalidOperationException>(() => Device.GetFilesystemImage());

            var TooSmall = new CoffeeBuilder(256, true);
            TooSmall.File("/a", FillPattern(1000, 1, 0), 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => TooSmall.GetFilesystemImage());

            Assert.Throws<InvalidOperationException>(() =>
                new CoffeeBuilder(1000, true).GetFilesystemImage());
        }

        [Fact]
        public void Reader_Handles_Damaged_Headers_And_Logs()
        {
            byte[] Sample = GzFixture("coffee-sample.bin.gz");
            Assert.Null(CoffeeImage.TryParse(Sample.Take(Sample.Length - 1).ToArray()));
            Assert.Null(CoffeeImage.TryParse(new byte[100]));
            Assert.Null(CoffeeImage.TryParse(new byte[512]));

            // Corrupt the second file header's max_pages while keeping a
            // valid first file: parsing reports incomplete and loses file 2.
            var Builder = new CoffeeBuilder(4096, false);
            Builder.File("/a", Encoding.ASCII.GetBytes("first"), 0, 0, 0x1A4);
            Builder.File("/b", Encoding.ASCII.GetBytes("second"), 0, 0, 0x1A4);
            byte[] Logical = Builder.GetFilesystemImage();
            // page 1 is the second file header: max_pages at +6
            CoffeeImage.WriteU16(Logical, CoffeeImage.PageSize + 6, 0xFFFF);
            var Bad = CoffeeImage.TryParse(Logical, false);
            Assert.NotNull(Bad);
            Assert.False(Bad.Complete);
            Assert.Contains(Bad.Entries, E => E.Name == "a");
            Assert.DoesNotContain(Bad.Entries, E => E.Name == "b");

            // Mark the active log header of modified.bin obsolete: the
            // modified file remains readable from base data but incomplete.
            byte[] BadLog = (byte[])Sample.Clone();
            int LogFlags = 136 * CoffeeImage.PageSize + 9;
            SetLogicalInPhysical(BadLog, LogFlags,
                (byte)(CoffeeImage.FlagValid | CoffeeImage.FlagAllocated | CoffeeImage.FlagObsolete));
            var LogImage = CoffeeImage.TryParse(BadLog);
            Assert.NotNull(LogImage);
            Assert.False(LogImage.Complete);
            var Modified = LogImage.Entries.Single(E => E.Name == "modified.bin");
            Assert.Equal(1500, Modified.Content.Length);
            Assert.Equal(FillPattern(1500, 11, 3), Modified.Content);

            // Corrupt log max_pages to zero -> incomplete image.
            byte[] BadLogSize = (byte[])Sample.Clone();
            int LogMax = 136 * CoffeeImage.PageSize + 6;
            SetLogicalInPhysical(BadLogSize, LogMax, 0);
            SetLogicalInPhysical(BadLogSize, LogMax + 1, 0);
            var LogSizeImage = CoffeeImage.TryParse(BadLogSize);
            Assert.NotNull(LogSizeImage);
            Assert.False(LogSizeImage.Complete);
        }
    }
}
