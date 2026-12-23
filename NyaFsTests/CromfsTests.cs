using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFs.Processor.Scripting.Commands;
using NyaFsMcuFs;
using System;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class CromfsTests
    {
        private const int ImageSize = 37196;
        private const string CyrillicName = "\u043f\u0440\u0438\u0432\u0435\u0442.txt";

        private static byte[] Fixture()
        {
            string Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "cromfs", "cromfs-sample.bin");
            Assert.True(System.IO.File.Exists(Path), "Missing fixture " + Path);
            return System.IO.File.ReadAllBytes(Path);
        }

        private static byte[] FillPattern(int Length, int Mul, int Add)
        {
            byte[] B = new byte[Length];
            for (int I = 0; I < Length; I++)
                B[I] = (byte)((I * Mul + Add * (I >> 8) + 1) & 255);
            return B;
        }

        private static byte[] RepeatText(int Length)
        {
            byte[] Unit = Encoding.ASCII.GetBytes("The quick brown fox jumps over the lazy dog.\n");
            byte[] B = new byte[Length];
            for (int I = 0; I < Length; I++)
                B[I] = Unit[I % Unit.Length];
            return B;
        }

        private static byte[] Noise(int Length, uint Seed)
        {
            byte[] B = new byte[Length];
            uint X = Seed;
            for (int I = 0; I < Length; I++)
            {
                X ^= X << 13;
                X ^= X >> 17;
                X ^= X << 5;
                B[I] = (byte)(X >> 24);
            }
            return B;
        }

        [Fact]
        public void Parses_Official_NuttX_Cromfs_Fixture()
        {
            byte[] Data = Fixture();
            Assert.Equal(ImageSize, Data.Length);
            var Image = CromfsImage.TryParse(Data);
            Assert.NotNull(Image);
            Assert.True(Image.Complete);
            Assert.Equal((ushort)156, Image.NodeCount);
            Assert.Equal((ushort)257, Image.BlockCount);
            Assert.Equal(512, Image.BlockSize);
            Assert.Equal(20u, Image.RootOffset);
            Assert.Equal((uint)ImageSize, Image.FileSystemSize);
            Assert.Equal(0x16Du, Image.RootMode);
            Assert.Equal(147, Image.Entries.Length);
            Assert.Equal(4, Image.Entries.Count(E => E.IsDirectory));
            Assert.Equal(143, Image.Entries.Count(E => !E.IsDirectory));
            Assert.All(Image.Entries, E =>
            {
                Assert.Equal(0x16Du, E.Mode);
                Assert.Equal(0u, E.Mode & 0x200u);
            });

            var Reader = new CromfsReader(Data);
            Assert.True(Reader.IsComplete);
            Assert.Equal(ImageSize, Reader.TotalSize);
            Assert.True(Reader.TryGetRootFsItem(out uint U, out uint G, out uint M));
            Assert.Equal(0u, U);
            Assert.Equal(0u, G);
            Assert.Equal(0x16Du, M);

            Assert.Equal("Hello CROMFS!\r\n", Encoding.ASCII.GetString(Reader.Read("hello.txt")));
            Assert.Equal("Hello CROMFS!\r\n", Encoding.ASCII.GetString(Reader.Read("/hello.txt")));
            Assert.Empty(Reader.Read("empty.txt"));
            Assert.Equal(RepeatText(5400), Reader.Read("repeat.txt"));
            Assert.Equal(FillPattern(2000, 73, 19), Reader.Read("binary.bin"));
            Assert.Equal((byte)'A', Reader.Read("exact512.bin")[0]);
            Assert.Equal(512, Reader.Read("exact512.bin").Length);
            Assert.Equal(513, Reader.Read("exact513.bin").Length);
            Assert.Equal((byte)'!', Reader.Read("exact513.bin")[512]);
            Assert.Equal(new byte[2000], Reader.Read("zeros.bin"));
            Assert.Equal(FillPattern(50000, 37, 5), Reader.Read("large.bin"));
            Assert.Equal(new byte[] { 1, 2, 3, 0, 0, 0 }, Reader.Read("trail.bin"));
            Assert.Equal("long name\n", Encoding.ASCII.GetString(Reader.Read(new string('n', 100) + ".txt")));
            Assert.Equal("utf8 name content\n", Encoding.UTF8.GetString(Reader.Read(CyrillicName)));
            Assert.Equal("nested\r\n", Encoding.ASCII.GetString(Reader.Read("dir1/nested.txt")));
            Assert.Equal(FillPattern(1000, 13, 7), Reader.Read("dir1/deep/leaf.bin"));
            for (int I = 0; I < 130; I++)
                Assert.Equal($"file {I:D3}\r\n", Encoding.ASCII.GetString(Reader.Read($"many/f{I:D3}.txt")));
            Assert.Null(Reader.Read("missing.txt"));
            Assert.Null(Reader.Read("HELLO.TXT"));
            Assert.Null(Reader.Read("dir1"));
            Assert.Null(Reader.ReadLink("hello.txt"));
            Assert.Null(Reader.ReadDevice("hello.txt"));

            var Root = Reader.ReadDir("/");
            Assert.Equal(14, Root.Length);
            Assert.Contains(Root, E => E.Path == "hello.txt" && E.Size == 15);
            Assert.Contains(Root, E => E.Path == "empty.txt" && E.Size == 0);
            Assert.Contains(Root, E => E.Path == "dir1" && E.NodeType == FilesystemItemType.Directory);
            Assert.Contains(Root, E => E.Path == "empty_dir" && E.NodeType == FilesystemItemType.Directory);
            Assert.Contains(Root, E => E.Path == "many" && E.NodeType == FilesystemItemType.Directory);
            Assert.All(Root, E =>
            {
                Assert.Equal(0u, E.User);
                Assert.Equal(0u, E.Group);
                Assert.Equal(0x16Du, E.Mode);
                Assert.Equal(DateTime.MinValue, E.Modified);
            });
            Assert.Equal(2, Reader.ReadDir("dir1").Length);
            Assert.Single(Reader.ReadDir("dir1/deep"));
            Assert.Empty(Reader.ReadDir("empty_dir"));
            Assert.Equal(130, Reader.ReadDir("many").Length);
            Assert.Empty(Reader.ReadDir("hello.txt"));
            Assert.Empty(Reader.ReadDir("missing"));

            var Plugin = new CromfsFilesystemPlugin();
            Assert.Equal("cromfs", Plugin.Format);
            Assert.True(Plugin.SupportRead);
            Assert.True(Plugin.SupportWrite);
            Assert.Contains("nuttx-cromfs", Plugin.Aliases);
            Assert.Contains("cromfs", Plugin.Aliases);
            Assert.False(string.IsNullOrWhiteSpace(Plugin.Description));
            Assert.True(Plugin.DetectFilesystem(new ImageData(Data)));
            Assert.False(Plugin.DetectFilesystem(new ImageData(new byte[64])));
            Assert.False(Plugin.DetectFilesystem(new ImageData(Encoding.ASCII.GetBytes("CROM"))));
        }

        [Fact]
        public void Writer_Matches_Official_Generator_Byte_For_Byte()
        {
            byte[] Official = Fixture();
            var Image = CromfsImage.TryParse(Official);
            var Builder = new CromfsBuilder();
            foreach (var E in Image.Entries.Where(X => X.IsDirectory).Reverse())
                Builder.Directory("/" + E.Path, 0, 0, E.Mode);
            foreach (var E in Image.Entries.Where(X => !X.IsDirectory).Reverse())
                Builder.File("/" + E.Path, E.Content, 0, 0, E.Mode);
            byte[] Built = Builder.GetFilesystemImage();
            Assert.Equal(Official, Built);
        }

        [Fact]
        public void Writer_RoundTrips_Fixture_Through_Store()
        {
            byte[] Official = Fixture();
            string Temp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nyafs-cromfs-" + Guid.NewGuid().ToString("N") + ".bin");
            string Out = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nyafs-cromfs-out-" + Guid.NewGuid().ToString("N") + ".bin");
            File.WriteAllBytes(Temp, Official);
            try
            {
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new CromfsFilesystemPlugin());
                Proc.Process(Parser.ParseScript("t", new[] { "load \"" + Temp + "\"" }));
                var Fs = Proc.GetFs();
                Assert.NotNull(Fs);
                Assert.True(Fs.Loaded);
                Assert.Equal("cromfs", Fs.FilesystemFormat);
                Assert.Equal(ImageSize, Fs.FsSize);
                var Result = new Store().Get(new ScriptArgs(1, new[] { Out, "ramfs", "cromfs" })).Exec(Proc);
                Assert.Equal(ScriptStepStatus.Ok, Result.Status);
                byte[] Built = File.ReadAllBytes(Out);
                Assert.Equal(Official, Built);
                var Reader = new CromfsReader(Built);
                Assert.Equal(FillPattern(50000, 37, 5), Reader.Read("large.bin"));
                Assert.Equal(RepeatText(5400), Reader.Read("repeat.txt"));
                Assert.Equal(130, Reader.ReadDir("many").Length);
            }
            finally
            {
                if (File.Exists(Temp)) File.Delete(Temp);
                if (File.Exists(Out)) File.Delete(Out);
            }
        }

        [Fact]
        public void Writer_Builds_New_Tree_And_Empty_Image()
        {
            var Builder = new CromfsBuilder();
            Builder.Directory("/", 0, 0, 0x1ED);
            Builder.Directory("/dir", 0, 0, 0x1ED);
            Builder.Directory("/dir/deep", 0, 0, 0x1ED);
            Builder.Directory("/void", 0, 0, 0x1ED);
            Builder.File("/hello.txt", Encoding.ASCII.GetBytes("Hello new CROMFS\n"), 0, 0, 0x1A4);
            Builder.File("/empty", Array.Empty<byte>(), 0, 0, 0x180);
            Builder.File("/dir/comp.txt", RepeatText(5000), 0, 0, 0x1A4);
            Builder.File("/dir/deep/leaf.bin", FillPattern(1000, 13, 7), 0, 0, 0x1A4);
            Builder.File("/dir/raw.bin", FillPattern(2000, 73, 19), 0, 0, 0x1A4);
            byte[] NoiseBlock = Noise(512, 0x12345678u);
            Builder.File("/dir/noise.bin", NoiseBlock, 0, 0, 0x1A4);
            Builder.File("/" + CyrillicName, Encoding.UTF8.GetBytes("utf8 content\n"), 0, 0, 0x1A4);
            byte[] Built = Builder.GetFilesystemImage();
            var Image = CromfsImage.TryParse(Built);
            Assert.NotNull(Image);
            Assert.True(Image.Complete);
            Assert.Equal(0x16Du, Image.RootMode);
            Assert.Equal(10, Image.Entries.Length);
            Assert.Equal("Hello new CROMFS\n", Encoding.ASCII.GetString(
                Image.Entries.Single(E => E.Path == "hello.txt").Content));
            Assert.Empty(Image.Entries.Single(E => E.Path == "empty").Content);
            Assert.Equal(RepeatText(5000), Image.Entries.Single(E => E.Path == "dir/comp.txt").Content);
            Assert.Equal(FillPattern(1000, 13, 7), Image.Entries.Single(E => E.Path == "dir/deep/leaf.bin").Content);
            Assert.Equal(FillPattern(2000, 73, 19), Image.Entries.Single(E => E.Path == "dir/raw.bin").Content);
            Assert.Equal(NoiseBlock, Image.Entries.Single(E => E.Path == "dir/noise.bin").Content);
            Assert.Equal("utf8 content\n", Encoding.UTF8.GetString(
                Image.Entries.Single(E => E.Path == CyrillicName).Content));
            Assert.Equal(0x124u, Image.Entries.Single(E => E.Path == "hello.txt").Mode);
            Assert.Equal(0x100u, Image.Entries.Single(E => E.Path == "empty").Mode);
            Assert.Equal(0x16Du, Image.Entries.Single(E => E.Path == "void").Mode);
            Assert.Empty(new CromfsReader(Built).ReadDir("void"));
            // Incompressible 512-byte block must fall back to ZV type 0.
            int NoiseNode = (int)Image.Entries.Single(E => E.Path == "dir/noise.bin").NodeOffset;
            int NoiseBlocks = (int)CromfsImage.ReadU32(Built, NoiseNode + 16);
            Assert.Equal((byte)'Z', Built[NoiseBlocks]);
            Assert.Equal((byte)'V', Built[NoiseBlocks + 1]);
            Assert.Equal(0, Built[NoiseBlocks + 2]);
            Assert.True(Built.Length < 5000 + 1000 + 2000 + 512 + 700);

            byte[] Empty = new CromfsBuilder().GetFilesystemImage();
            Assert.Equal(42, Empty.Length);
            var EmptyImage = CromfsImage.TryParse(Empty);
            Assert.NotNull(EmptyImage);
            Assert.True(EmptyImage.Complete);
            Assert.Equal((ushort)1, EmptyImage.NodeCount);
            Assert.Equal((ushort)0, EmptyImage.BlockCount);
            Assert.Empty(EmptyImage.Entries);
            Assert.Equal(0x16Du, EmptyImage.RootMode);
            Assert.Empty(new CromfsReader(Empty).ReadDir("/"));
        }

        [Fact]
        public void Lzf_Compress_Decompress_RoundTrip()
        {
            byte[] Repeat = RepeatText(512);
            byte[] Compressed = CromfsLzf.Compress(Repeat, 0, Repeat.Length);
            Assert.NotNull(Compressed);
            Assert.True(Compressed.Length < Repeat.Length);
            byte[] Out = new byte[512];
            int Len = CromfsLzf.Decompress(Compressed, 0, Compressed.Length, Out, Out.Length);
            Assert.Equal(512, Len);
            Assert.Equal(Repeat, Out);

            byte[] Pattern = FillPattern(512, 73, 19);
            byte[] C2 = CromfsLzf.Compress(Pattern, 0, Pattern.Length);
            if (C2 != null)
            {
                byte[] O2 = new byte[512];
                Assert.Equal(512, CromfsLzf.Decompress(C2, 0, C2.Length, O2, O2.Length));
                Assert.Equal(Pattern, O2);
            }

            byte[] Tiny = { 0x01 };
            byte[] CT = CromfsLzf.Compress(Tiny, 0, 1);
            if (CT != null)
            {
                byte[] OT = new byte[1];
                Assert.Equal(1, CromfsLzf.Decompress(CT, 0, CT.Length, OT, 1));
                Assert.Equal(Tiny, OT);
            }

            Assert.Null(CromfsLzf.Compress(Array.Empty<byte>(), 0, 0));
            Assert.Equal(-1, CromfsLzf.Decompress(new byte[] { 0x1F }, 0, 1, new byte[4], 4));
            Assert.Equal(-1, CromfsLzf.Decompress(new byte[] { 0xE0, 0x00, 0x01 }, 0, 3, new byte[4], 4));
            Assert.Equal(-1, CromfsLzf.Decompress(new byte[] { 0x20 }, 0, 1, new byte[1], 1));
        }

        [Fact]
        public void Writer_Rejects_Invalid_Tree()
        {
            var Link = new CromfsBuilder();
            Link.SymLink("/L", "T", 0, 0, 0x1FF);
            Assert.Throws<InvalidOperationException>(() => Link.GetFilesystemImage());

            var Block = new CromfsBuilder();
            Block.Block("/D", 1, 2, 0, 0, 0x600);
            Assert.Throws<InvalidOperationException>(() => Block.GetFilesystemImage());

            var Char = new CromfsBuilder();
            Char.Char("/C", 1, 2, 0, 0, 0x600);
            Assert.Throws<InvalidOperationException>(() => Char.GetFilesystemImage());

            var Fifo = new CromfsBuilder();
            Fifo.Fifo("/P", 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => Fifo.GetFilesystemImage());

            var Socket = new CromfsBuilder();
            Socket.Socket("/S", 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => Socket.GetFilesystemImage());

            var Long = new CromfsBuilder();
            Long.File("/" + new string('x', 256), new byte[] { 1 }, 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => Long.GetFilesystemImage());

            var Dot = new CromfsBuilder();
            Dot.File("/..", new byte[] { 1 }, 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => Dot.GetFilesystemImage());

            var Dup = new CromfsBuilder();
            Dup.File("/a", new byte[] { 1 }, 0, 0, 0x1A4);
            Dup.File("/a", new byte[] { 2 }, 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => Dup.GetFilesystemImage());

            var Conflict = new CromfsBuilder();
            Conflict.File("/a", new byte[] { 1 }, 0, 0, 0x1A4);
            Conflict.File("/a/b", new byte[] { 2 }, 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => Conflict.GetFilesystemImage());

            var EmptyPath = new CromfsBuilder();
            EmptyPath.File("/", new byte[] { 1 }, 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => EmptyPath.GetFilesystemImage());
        }

        [Fact]
        public void Reader_Handles_Damaged_Images_And_Exhaustion()
        {
            byte[] Sample = Fixture();
            Assert.Null(CromfsImage.TryParse(null));
            Assert.Null(CromfsImage.TryParse(new byte[10]));
            Assert.Null(CromfsImage.TryParse(Sample.Take(Sample.Length - 10).ToArray()));

            byte[] BadMagic = (byte[])Sample.Clone();
            BadMagic[0] ^= 0xFF;
            Assert.Null(CromfsImage.TryParse(BadMagic));

            byte[] BadSize = (byte[])Sample.Clone();
            CromfsImage.WriteU32(BadSize, 16, 0x41);
            Assert.Null(CromfsImage.TryParse(BadSize));

            byte[] BadRoot = (byte[])Sample.Clone();
            CromfsImage.WriteU16(BadRoot, 20, 0x5000);
            Assert.Null(CromfsImage.TryParse(BadRoot));

            // First root child node starts at 42 (binary.bin); its union
            // pointer at +16 is the first ZV block offset.
            int BinaryNode = 42;
            Assert.Equal("binary.bin", ImageName(Sample, BinaryNode));
            int BlocksOffset = (int)CromfsImage.ReadU32(Sample, BinaryNode + 16);
            byte[] BadBlock = (byte[])Sample.Clone();
            BadBlock[BlocksOffset] = (byte)'X';
            var BadImage = CromfsImage.TryParse(BadBlock);
            Assert.NotNull(BadImage);
            Assert.False(BadImage.Complete);
            Assert.Empty(BadImage.Entries.Single(E => E.Path == "binary.bin").Content);
            Assert.Equal("Hello CROMFS!\r\n", Encoding.ASCII.GetString(
                BadImage.Entries.Single(E => E.Path == "hello.txt").Content));

            // A compressed one-file image with an unknown ZV block type.
            var Builder = new CromfsBuilder();
            Builder.File("/repeat.txt", RepeatText(1000), 0, 0, 0x1A4);
            byte[] One = Builder.GetFilesystemImage();
            int OneBlocks = (int)CromfsImage.ReadU32(One, 42 + 16);
            Assert.Equal((byte)'Z', One[OneBlocks]);
            Assert.Equal((byte)'V', One[OneBlocks + 1]);
            Assert.Equal(1, One[OneBlocks + 2]);
            byte[] BadType = (byte[])One.Clone();
            BadType[OneBlocks + 2] = 2;
            var TypeImage = CromfsImage.TryParse(BadType);
            Assert.NotNull(TypeImage);
            Assert.False(TypeImage.Complete);
            Assert.Empty(TypeImage.Entries.Single().Content);
        }

        private static string ImageName(byte[] Data, int NodeOffset)
        {
            uint NameOff = CromfsImage.ReadU32(Data, NodeOffset + 4);
            int End = (int)NameOff;
            while (Data[End] != 0)
                End++;
            return Encoding.UTF8.GetString(Data, (int)NameOff, End - (int)NameOff);
        }
    }
}
