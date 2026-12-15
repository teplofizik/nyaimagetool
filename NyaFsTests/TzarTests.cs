using NyaFs.ImageFormat;
using NyaFsTeegris;
using System;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class TzarTests
    {
        private static void WriteU32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
            Data[Offset + 2] = (byte)(Value >> 16);
            Data[Offset + 3] = (byte)(Value >> 24);
        }

        private static byte[] Build(params (string Name, byte[] Data)[] Files)
        {
            var Body = 0;
            foreach (var File in Files)
                Body += 8 + Encoding.UTF8.GetByteCount(File.Name) + 1 + File.Data.Length;

            var Total = TzarImage.HeaderSize + Body;
            var Result = new byte[Total];
            WriteU32(Result, 0, TzarImage.Magic);
            WriteU32(Result, 4, 0x01000000);
            WriteU32(Result, 8, (uint)Total);
            WriteU32(Result, 12, (uint)Files.Length);

            var Position = TzarImage.HeaderSize;
            foreach (var File in Files)
            {
                var Name = Encoding.UTF8.GetBytes(File.Name);
                WriteU32(Result, Position, (uint)(Name.Length + 1));
                WriteU32(Result, Position + 4, (uint)File.Data.Length);
                Position += 8;

                Buffer.BlockCopy(Name, 0, Result, Position, Name.Length);
                Position += Name.Length + 1; // trailing NUL is already zero

                Buffer.BlockCopy(File.Data, 0, Result, Position, File.Data.Length);
                Position += File.Data.Length;
            }

            return Result;
        }

        [Fact]
        public void Parses_Nested_Paths()
        {
            var Data = Build(
                ("bin/libtzld.so", Encoding.ASCII.GetBytes("loader")),
                ("/bin/arm/libc++.so", Encoding.ASCII.GetBytes("libcxx-data")),
                ("bin/arm/libmath.so", new byte[] { 1, 2, 3, 4, 5 }),
                ("bin/00000007-0007-0007-0707-070707070707", Encoding.ASCII.GetBytes("acsd")));

            var Image = TzarImage.TryParse(Data);
            Assert.NotNull(Image);
            Assert.Equal(4, Image.Files.Length);
            Assert.Equal(0x01000000u, Image.Flags);
            Assert.Equal((uint)Data.Length, Image.TotalSize);

            // Leading slash is normalized, so both spellings resolve.
            Assert.Equal("libcxx-data", Encoding.ASCII.GetString(Image.ReadFile("/bin/arm/libc++.so")));
            Assert.Equal("libcxx-data", Encoding.ASCII.GetString(Image.ReadFile("bin/arm/libc++.so")));
            Assert.Equal(5, Image.ReadFile("bin/arm/libmath.so").Length);
            Assert.Null(Image.ReadFile("bin/arm/missing.so"));

            Assert.True(Image.IsDirectory("/"));
            Assert.True(Image.IsDirectory("/bin/arm"));
            Assert.False(Image.IsDirectory("/bin/libtzld.so"));

            var Root = new TzarReader(Data).ReadDir("/");
            Assert.Single(Root);
            Assert.Equal("/bin", Root[0].Path);
            Assert.Equal(NyaFs.Filesystem.Universal.Types.FilesystemItemType.Directory, Root[0].NodeType);

            var Reader = new TzarReader(Data);
            Assert.True(Reader.Correct);
            var Bin = Reader.ReadDir("/bin");
            Assert.Equal(3, Bin.Length); // libtzld.so + arm + GUID-named file
            var Arm = Reader.ReadDir("bin/arm");
            Assert.Equal(2, Arm.Length); // libc++.so + libmath.so
        }

        [Fact]
        public void Plugin_Detects_And_Rejects_Random()
        {
            var Plugin = new TzarFilesystemPlugin();
            var Data = Build(("bin/root_task", new byte[64]));

            Assert.True(Plugin.DetectFilesystem(new ImageData(Data)));

            var Random = new byte[1048];
            new Random(19).NextBytes(Random);
            Assert.False(Plugin.DetectFilesystem(new ImageData(Random)));
        }

        [Fact]
        public void Rejects_Broken()
        {
            var Data = Build(
                ("bin/a.bin", new byte[16]),
                ("bin/b.bin", new byte[8]));

            Assert.Null(TzarImage.TryParse(Array.Empty<byte>()));
            Assert.Null(TzarImage.TryParse(new byte[TzarImage.HeaderSize]));

            var BadMagic = (byte[])Data.Clone();
            WriteU32(BadMagic, 0, 0x4154A57E);
            Assert.Null(TzarImage.TryParse(BadMagic));

            // Declared total larger than the buffer.
            var BadTotal = (byte[])Data.Clone();
            WriteU32(BadTotal, 8, (uint)(Data.Length + 1));
            Assert.Null(TzarImage.TryParse(BadTotal));

            // Trailing bytes are allowed, but the declared total must stay in
            // sync with the records; a smaller total is rejected.
            var Trailing = new byte[Data.Length + 4];
            Buffer.BlockCopy(Data, 0, Trailing, 0, Data.Length);
            Assert.NotNull(TzarImage.TryParse(Trailing));

            var ShortTotal = (byte[])Data.Clone();
            WriteU32(ShortTotal, 8, (uint)(Data.Length - 4));
            Assert.Null(TzarImage.TryParse(ShortTotal));

            // Record data runs past the declared total.
            var BadLength = (byte[])Data.Clone();
            WriteU32(BadLength, TzarImage.HeaderSize + 4, 0x7FFFFFFF);
            Assert.Null(TzarImage.TryParse(BadLength));

            // Zero or absurd file count.
            var BadCount = (byte[])Data.Clone();
            WriteU32(BadCount, 12, 0);
            Assert.Null(TzarImage.TryParse(BadCount));
            WriteU32(BadCount, 12, 5000);
            Assert.Null(TzarImage.TryParse(BadCount));
        }
    }
}
