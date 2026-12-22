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
    public class NxffsTests
    {
        private const int ImageSize = 512 * 1024;
        private const int BlockSize = 512;
        private const string LongName =
            "long_name_0123456789_0123456789_0123456789_0123456789_0123456789_" +
            "0123456789_0123456789_0123456789_0123456789_0123456789.txt";

        private static byte[] GzFixture(string Name)
        {
            string Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "nxffs", Name);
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
            return B;
        }

        private static byte[] ExpectedMagic()
        {
            byte[] B = FillPattern(64, 5, 2);
            Buffer.BlockCopy(Encoding.ASCII.GetBytes("Inod"), 0, B, 10, 4);
            Buffer.BlockCopy(Encoding.ASCII.GetBytes("Data"), 0, B, 20, 4);
            Buffer.BlockCopy(Encoding.ASCII.GetBytes("Block"), 0, B, 30, 5);
            B[40] = 0; B[41] = 0; B[42] = 0; B[43] = 0;
            byte[] Result = new byte[44];
            Buffer.BlockCopy(B, 0, Result, 0, 44);
            return Result;
        }

        private static byte[] ExpectedZeros()
        {
            byte[] B = FillPattern(64, 5, 2);
            byte[] Result = new byte[6];
            Buffer.BlockCopy(B, 38, Result, 0, 6);
            Result[2] = 0; Result[3] = 0; Result[4] = 0; Result[5] = 0;
            return Result;
        }

        private static void AssertBuiltFiles(byte[] Built)
        {
            var Image = NxffsImage.TryParse(Built);
            Assert.NotNull(Image);
            Assert.True(Image.Complete);
            Assert.Equal(512, Image.BlockSize);
            Assert.Equal(0xFF, Image.ErasedState);
            Assert.Equal(8, Image.Entries.Length);
            Assert.Equal("Hello NXFFS!\n", Encoding.ASCII.GetString(Image.Entries.Single(E => E.Name == "hello.txt").Content));
            Assert.Empty(Image.Entries.Single(E => E.Name == "empty.txt").Content);
            Assert.Equal(FillPattern(100, 1, 0), Image.Entries.Single(E => E.Name == "config.bin").Content);
            Assert.Equal(FillPattern(5000, 37, 5), Image.Entries.Single(E => E.Name == "big.bin").Content);
            Assert.Equal("long name ok\n", Encoding.ASCII.GetString(Image.Entries.Single(E => E.Name == LongName).Content));
            Assert.Equal(FillPattern(1500, 11, 3), Image.Entries.Single(E => E.Name == "version.bin").Content);
            Assert.Equal(ExpectedMagic(), Image.Entries.Single(E => E.Name == "magic.bin").Content);
            Assert.Equal(ExpectedZeros(), Image.Entries.Single(E => E.Name == "zeros.bin").Content);
            Assert.DoesNotContain(Image.Entries, E => E.Name == "deleted.bin");
        }

        [Fact]
        public void Parses_Real_NuttX_NXFFS_Fixture()
        {
            byte[] Data = GzFixture("nxffs-sample.bin.gz");
            Assert.Equal(ImageSize, Data.Length);

            var Image = NxffsImage.TryParse(Data);
            Assert.NotNull(Image);
            Assert.True(Image.Complete);
            Assert.Equal(BlockSize, Image.BlockSize);
            Assert.Equal(1024, Image.BlockCount);
            Assert.Equal(0xFF, Image.ErasedState);
            Assert.Equal(8, Image.ActiveInodes);
            Assert.Equal(2, Image.DeletedInodes);
            Assert.Equal(8, Image.Entries.Length);
            Assert.Equal(new[]
            {
                "hello.txt", "empty.txt", "config.bin", "big.bin", LongName,
                "version.bin", "magic.bin", "zeros.bin"
            }, Image.Entries.Select(E => E.Name).ToArray());

            var Reader = new NxffsReader(Data);
            Assert.True(Reader.IsComplete);
            Assert.Equal(ImageSize, Reader.TotalSize);
            Assert.True(Reader.TryGetRootFsItem(out uint U, out uint G, out uint M));
            Assert.Equal(0u, U);
            Assert.Equal(0u, G);
            Assert.Equal(0x1EDu, M);

            Assert.Equal("Hello NXFFS!\n", Encoding.ASCII.GetString(Reader.Read("hello.txt")));
            Assert.Empty(Reader.Read("empty.txt"));
            Assert.Equal(FillPattern(100, 1, 0), Reader.Read("config.bin"));
            Assert.Equal(FillPattern(5000, 37, 5), Reader.Read("big.bin"));
            Assert.Equal("long name ok\n", Encoding.ASCII.GetString(Reader.Read(LongName)));
            Assert.Equal(FillPattern(1500, 11, 3), Reader.Read("version.bin"));
            Assert.Equal(ExpectedMagic(), Reader.Read("magic.bin"));
            Assert.Equal(ExpectedZeros(), Reader.Read("zeros.bin"));
            Assert.Null(Reader.Read("deleted.bin"));
            Assert.Null(Reader.Read("missing.bin"));
            Assert.Null(Reader.Read("hello.txt/x"));
            Assert.Null(Reader.ReadLink("hello.txt"));
            Assert.Null(Reader.ReadDevice("hello.txt"));

            var Root = Reader.ReadDir("/");
            Assert.Equal(8, Root.Length);
            Assert.All(Root, E =>
            {
                Assert.Equal(FilesystemItemType.File, E.NodeType);
                Assert.Equal(0x1A4u, E.Mode);
                Assert.NotEqual(DateTime.MinValue, E.Modified);
            });
            Assert.Contains(Root, E => E.Path == "hello.txt" && E.Size == 13);
            Assert.Contains(Root, E => E.Path == "empty.txt" && E.Size == 0);
            Assert.Contains(Root, E => E.Path == "big.bin" && E.Size == 5000);
            Assert.Contains(Root, E => E.Path == "version.bin" && E.Size == 1500);
            Assert.Contains(Root, E => E.Path == "magic.bin" && E.Size == 44);
            Assert.Contains(Root, E => E.Path == "zeros.bin" && E.Size == 6);
            Assert.Empty(Reader.ReadDir("hello.txt"));

            var Plugin = new NxffsFilesystemPlugin();
            Assert.Equal("nxffs", Plugin.Format);
            Assert.True(Plugin.SupportRead);
            Assert.True(Plugin.SupportWrite);
            Assert.Contains("nuttx-nxffs", Plugin.Aliases);
            Assert.Contains("nxffs", Plugin.Aliases);
            Assert.Contains(Plugin.Options, O => O.Name == "blocksize");
            Assert.Contains(Plugin.Options, O => O.Name == "erased");
            Assert.False(string.IsNullOrWhiteSpace(Plugin.Description));
            Assert.True(Plugin.DetectFilesystem(new ImageData(Data)));
            Assert.False(Plugin.DetectFilesystem(new ImageData(new byte[ImageSize])));
        }

        [Fact]
        public void Parses_Official_Empty_NXFFS_Image()
        {
            byte[] Data = GzFixture("nxffs-empty.bin.gz");
            Assert.Equal(ImageSize, Data.Length);
            for (int Off = 0; Off < Data.Length; Off += BlockSize)
            {
                Assert.Equal((byte)'B', Data[Off]);
                Assert.Equal((byte)'l', Data[Off + 1]);
                Assert.Equal((byte)'c', Data[Off + 2]);
                Assert.Equal((byte)'k', Data[Off + 3]);
                Assert.Equal(0xBB, Data[Off + 4]);
                for (int I = Off + 5; I < Off + BlockSize; I++)
                    Assert.Equal(0xFF, Data[I]);
            }

            var Image = NxffsImage.TryParse(Data);
            Assert.NotNull(Image);
            Assert.True(Image.Complete);
            Assert.Equal(BlockSize, Image.BlockSize);
            Assert.Equal(0xFF, Image.ErasedState);
            Assert.Empty(Image.Entries);
            Assert.Equal(0, Image.ActiveInodes);
            Assert.Equal(0, Image.DeletedInodes);

            var Plugin = new NxffsFilesystemPlugin();
            Assert.True(Plugin.DetectFilesystem(new ImageData(Data)));
            var Reader = new NxffsReader(Data);
            Assert.True(Reader.IsComplete);
            Assert.Equal(ImageSize, Reader.TotalSize);
            Assert.Empty(Reader.ReadDir("/"));
            Assert.Null(Reader.Read("anything"));
        }

        [Fact]
        public void Writer_Empty_Image_Matches_Official_And_Erased00()
        {
            byte[] Official = GzFixture("nxffs-empty.bin.gz");
            byte[] Built = new NxffsBuilder(ImageSize, BlockSize, 0xFF).GetFilesystemImage();
            Assert.Equal(Official, Built);

            byte[] Zero = new NxffsBuilder(4096, 512, 0x00).GetFilesystemImage();
            Assert.Equal(4096, Zero.Length);
            for (int Off = 0; Off < Zero.Length; Off += 512)
            {
                Assert.Equal((byte)'B', Zero[Off]);
                Assert.Equal((byte)'l', Zero[Off + 1]);
                Assert.Equal((byte)'c', Zero[Off + 2]);
                Assert.Equal((byte)'k', Zero[Off + 3]);
                Assert.Equal(0x44, Zero[Off + 4]);
                for (int I = Off + 5; I < Off + 512; I++)
                    Assert.Equal(0x00, Zero[I]);
            }
            var Image = NxffsImage.TryParse(Zero);
            Assert.NotNull(Image);
            Assert.Equal(0x00, Image.ErasedState);
            Assert.Empty(Image.Entries);
        }

        [Fact]
        public void Writer_RoundTrips_Real_Fixture_Through_Store()
        {
            byte[] Fixture = GzFixture("nxffs-sample.bin.gz");
            string Temp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nyafs-nxffs-" + Guid.NewGuid().ToString("N") + ".bin");
            string Out = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nyafs-nxffs-out-" + Guid.NewGuid().ToString("N") + ".bin");
            File.WriteAllBytes(Temp, Fixture);

            try
            {
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new NxffsFilesystemPlugin());
                Proc.Process(Parser.ParseScript("t", new[] { "load \"" + Temp + "\"" }));
                var Fs = Proc.GetFs();
                Assert.NotNull(Fs);
                Assert.True(Fs.Loaded);
                Assert.Equal("nxffs", Fs.FilesystemFormat);
                Assert.Equal(ImageSize, Fs.FsSize);
                Assert.Equal("512", Fs.GetFilesystemOption("nxffs", "blocksize"));
                Assert.Equal("255", Fs.GetFilesystemOption("nxffs", "erased"));

                var Result = new Store().Get(new ScriptArgs(1, new[] { Out, "ramfs", "nxffs" })).Exec(Proc);
                Assert.Equal(ScriptStepStatus.Ok, Result.Status);

                byte[] Built = File.ReadAllBytes(Out);
                Assert.Equal(ImageSize, Built.Length);
                AssertBuiltFiles(Built);

                var Reader = new NxffsReader(Built);
                Assert.True(Reader.IsComplete);
                Assert.Equal(FillPattern(5000, 37, 5), Reader.Read("big.bin"));
                Assert.Equal(ExpectedMagic(), Reader.Read("magic.bin"));
                Assert.Equal(ExpectedZeros(), Reader.Read("zeros.bin"));
                Assert.Null(Reader.Read("deleted.bin"));
            }
            finally
            {
                if (File.Exists(Temp)) File.Delete(Temp);
                if (File.Exists(Out)) File.Delete(Out);
            }
        }

        [Fact]
        public void Writer_Builds_Auto_Erased00_And_MultipleBlockSizes()
        {
            var Builder = new NxffsBuilder(0, 512, 0xFF);
            Builder.Directory("/", 0, 0, 0x1ED);
            Builder.File("/hello", Encoding.ASCII.GetBytes("hello"), 0, 0, 0x1A4);
            Builder.File("/empty", Array.Empty<byte>(), 0, 0, 0x1A4);
            byte[] WithZeros = new byte[] { 1, 2, 3, 0, 0, 0 };
            Builder.File("/zeros", WithZeros, 0, 0, 0x1A4);
            Builder.File("/data", FillPattern(5000, 13, 5), 0, 0, 0x1A4);
            byte[] Built = Builder.GetFilesystemImage();
            Assert.Equal(0, Built.Length % 512);
            Assert.True(Built.Length >= 4 * 512);
            var Image = NxffsImage.TryParse(Built);
            Assert.NotNull(Image);
            Assert.True(Image.Complete);
            Assert.Equal(512, Image.BlockSize);
            Assert.Equal(4, Image.Entries.Length);
            Assert.Equal("hello", Encoding.ASCII.GetString(Image.Entries.Single(E => E.Name == "hello").Content));
            Assert.Empty(Image.Entries.Single(E => E.Name == "empty").Content);
            Assert.Equal(WithZeros, Image.Entries.Single(E => E.Name == "zeros").Content);
            Assert.Equal(FillPattern(5000, 13, 5), Image.Entries.Single(E => E.Name == "data").Content);

            var LogicalBuilder = new NxffsBuilder(16384, 1024, 0x00);
            LogicalBuilder.File("/note.txt", Encoding.ASCII.GetBytes("erased 00 blocksize 1024"), 0, 0, 0x1A4);
            LogicalBuilder.File("/multi", FillPattern(4000, 7, 9), 0, 0, 0x1A4);
            byte[] ZeroBytes = LogicalBuilder.GetFilesystemImage();
            Assert.Equal(16384, ZeroBytes.Length);
            var ZeroImage = NxffsImage.TryParse(ZeroBytes);
            Assert.NotNull(ZeroImage);
            Assert.Equal(1024, ZeroImage.BlockSize);
            Assert.Equal(0x00, ZeroImage.ErasedState);
            Assert.True(ZeroImage.Complete);
            Assert.Equal(2, ZeroImage.Entries.Length);
            Assert.Equal("erased 00 blocksize 1024", Encoding.ASCII.GetString(ZeroImage.Entries.Single(E => E.Name == "note.txt").Content));
            Assert.Equal(FillPattern(4000, 7, 9), ZeroImage.Entries.Single(E => E.Name == "multi").Content);

            var SmallBuilder = new NxffsBuilder(4096, 64, 0xFF);
            SmallBuilder.File("/a", Encoding.ASCII.GetBytes("small blocks"), 0, 0, 0x1A4);
            SmallBuilder.File("/b", FillPattern(200, 3, 1), 0, 0, 0x1A4);
            byte[] Small = SmallBuilder.GetFilesystemImage();
            var SmallImage = NxffsImage.TryParse(Small);
            Assert.NotNull(SmallImage);
            Assert.Equal(64, SmallImage.BlockSize);
            Assert.True(SmallImage.Complete);
            Assert.Equal("small blocks", Encoding.ASCII.GetString(SmallImage.Entries.Single(E => E.Name == "a").Content));
            Assert.Equal(FillPattern(200, 3, 1), SmallImage.Entries.Single(E => E.Name == "b").Content);
        }

        [Fact]
        public void Writer_Rejects_Invalid_Tree_And_Options()
        {
            var Dir = new NxffsBuilder(4096, 512, 0xFF);
            Dir.Directory("/sub", 0, 0, 0x1ED);
            Assert.Throws<InvalidOperationException>(() => Dir.GetFilesystemImage());

            var Nested = new NxffsBuilder(4096, 512, 0xFF);
            Nested.File("/sub/file.txt", new byte[] { 1 }, 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => Nested.GetFilesystemImage());

            var LongName = new NxffsBuilder(4096, 512, 0xFF);
            LongName.File("/" + new string('x', 256), new byte[] { 1 }, 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => LongName.GetFilesystemImage());

            var Duplicate = new NxffsBuilder(4096, 512, 0xFF);
            Duplicate.File("/a", new byte[] { 1 }, 0, 0, 0x1A4);
            Duplicate.File("/a", new byte[] { 2 }, 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => Duplicate.GetFilesystemImage());

            var Link = new NxffsBuilder(4096, 512, 0xFF);
            Link.SymLink("/a", "b", 0, 0, 0x1FF);
            Assert.Throws<InvalidOperationException>(() => Link.GetFilesystemImage());

            var Device = new NxffsBuilder(4096, 512, 0xFF);
            Device.Block("/d", 8, 1, 0, 0, 0x600);
            Assert.Throws<InvalidOperationException>(() => Device.GetFilesystemImage());

            var Fifo = new NxffsBuilder(4096, 512, 0xFF);
            Fifo.Fifo("/p", 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => Fifo.GetFilesystemImage());

            var Socket = new NxffsBuilder(4096, 512, 0xFF);
            Socket.Socket("/s", 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => Socket.GetFilesystemImage());

            var TooSmall = new NxffsBuilder(256, 512, 0xFF);
            TooSmall.File("/a", FillPattern(1000, 1, 0), 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => TooSmall.GetFilesystemImage());

            Assert.Throws<InvalidOperationException>(() =>
                new NxffsBuilder(1000, 512, 0xFF).GetFilesystemImage());
            Assert.Throws<InvalidOperationException>(() =>
                new NxffsBuilder(4096, 500, 0xFF).GetFilesystemImage());
            Assert.Throws<InvalidOperationException>(() =>
                new NxffsBuilder(4096, 32, 0xFF).GetFilesystemImage());
            Assert.Throws<InvalidOperationException>(() =>
                new NxffsBuilder(4096, 512, 0x7F).GetFilesystemImage());
        }

        [Fact]
        public void Reader_Handles_Damaged_Data_And_Blocks()
        {
            byte[] Sample = GzFixture("nxffs-sample.bin.gz");
            Assert.Null(NxffsImage.TryParse(Sample.Take(Sample.Length - 1).ToArray()));
            Assert.Null(NxffsImage.TryParse(new byte[100]));
            Assert.Null(NxffsImage.TryParse(new byte[4096]));

            byte[] BadMagic = (byte[])Sample.Clone();
            BadMagic[0] = (byte)'X';
            Assert.Null(NxffsImage.TryParse(BadMagic));

            // Corrupt the only data block of zeros.bin (header at 0x1e5e,
            // payload at 0x1e68). No valid data block follows, so the file is
            // truncated to zero bytes and the image is reported incomplete.
            byte[] BadData = (byte[])Sample.Clone();
            BadData[0x1E68] ^= 0xFF;
            var BadImage = NxffsImage.TryParse(BadData);
            Assert.NotNull(BadImage);
            Assert.False(BadImage.Complete);
            Assert.Empty(BadImage.Entries.Single(E => E.Name == "zeros.bin").Content);
            Assert.Equal(FillPattern(5000, 37, 5), BadImage.Entries.Single(E => E.Name == "big.bin").Content);

            // Mark block 15 (magic.bin data + zeros.bin inode/data) as bad.
            byte[] BadBlock = (byte[])Sample.Clone();
            BadBlock[15 * BlockSize + 4] = 0xAA;
            var BlockImage = NxffsImage.TryParse(BadBlock);
            Assert.NotNull(BlockImage);
            Assert.False(BlockImage.BlockGood[15]);
            Assert.False(BlockImage.Complete);
            Assert.Equal("Hello NXFFS!\n", Encoding.ASCII.GetString(BlockImage.Entries.Single(E => E.Name == "hello.txt").Content));
            Assert.Empty(BlockImage.Entries.Single(E => E.Name == "magic.bin").Content);
            Assert.DoesNotContain(BlockImage.Entries, E => E.Name == "zeros.bin");

            // Corrupt an inode header CRC (empty.txt at offset 0x3f): the
            // scanner treats it as a false magic and omits the file.
            byte[] BadInode = (byte[])Sample.Clone();
            BadInode[0x3F + 18] ^= 0x55;
            var InodeImage = NxffsImage.TryParse(BadInode);
            Assert.NotNull(InodeImage);
            Assert.True(InodeImage.Complete);
            Assert.Equal(7, InodeImage.Entries.Length);
            Assert.DoesNotContain(InodeImage.Entries, E => E.Name == "empty.txt");

            // Explicit block size must match; a wrong forced size is rejected.
            Assert.NotNull(NxffsImage.TryParse(Sample, 512));
            Assert.Null(NxffsImage.TryParse(Sample, 256));
            Assert.Null(NxffsImage.TryParse(Sample, 500));
        }
    }
}
