using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsAndroid;
using System;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class PacTests
    {
        private static string Sample()
        {
            foreach (var Root in new[]
            {
                Environment.GetEnvironmentVariable("NYAIMAGETOOL_TEST_ROOT"),
                Environment.GetEnvironmentVariable("NYAIMAGETOOL_IMAGES"),
                @"F:\NYAFS\Images"
            })
            {
                if (String.IsNullOrEmpty(Root))
                    continue;
                var Path = System.IO.Path.Combine(Root, "private", "vendor-raw", "spd-pac-head.bin");
                if (File.Exists(Path))
                    return Path;
            }
            return null;
        }

        private static ImageNode Inspect(byte[] Data)
        {
            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsPacPlugin());
            return new ImageInspector(Proc.Plugins).Inspect("pac.bin", Data, "pac.bin");
        }

        private static void WriteUcs2(byte[] Data, int Offset, string Value, int MaxChars)
        {
            var Bytes = Encoding.Unicode.GetBytes(Value);
            var Length = Math.Min(Bytes.Length, (MaxChars - 1) * 2);
            Buffer.BlockCopy(Bytes, 0, Data, Offset, Length);
        }

        private static void WriteU32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
            Data[Offset + 2] = (byte)(Value >> 16);
            Data[Offset + 3] = (byte)(Value >> 24);
        }

        private static void WriteEntry(byte[] Data, int Offset, string Id, string Name,
            uint Size, uint DataOffset)
        {
            WriteU32(Data, Offset, PacImage.EntrySize);
            WriteUcs2(Data, Offset + 0x004, Id, 256);
            WriteUcs2(Data, Offset + 0x204, Name, 256);
            WriteU32(Data, Offset + 0x604, Size);
            WriteU32(Data, Offset + 0x608, 1);
            WriteU32(Data, Offset + 0x60C, 1);
            WriteU32(Data, Offset + 0x610, DataOffset);
            WriteU32(Data, Offset + 0x614, 0);
            WriteU32(Data, Offset + 0x618, 1);
            WriteU32(Data, Offset + 0x61C, 0x80000000u);
        }

        [Fact]
        public void Parses_Real_Head()
        {
            var Path = Sample();
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            var Pac = PacImage.TryParse(Data);
            Assert.NotNull(Pac);
            Assert.Equal("BP_R1.0.0", Pac.PackerVersion);
            Assert.Equal("SC7710G", Pac.Product);
            Assert.Equal("X3530F_FLy_R10_512M_band18", Pac.FirmwareVersion);
            Assert.Equal(21u, Pac.FileCount);
            Assert.True(Pac.Truncated);
            Assert.Equal(262330888L, Pac.DeclaredSize);
            Assert.Equal(21, Pac.Files.Length);

            var Boot = Pac.Files[8];
            Assert.Equal("BootImg", Boot.Id);
            Assert.Equal("boot.img", Boot.Name);
            Assert.Equal(6604800u, Boot.Size);
            Assert.Equal(0x94C1FCu, Boot.Offset);

            var System = Pac.Files[10];
            Assert.Equal("System", System.Id);
            Assert.Equal(238212480u, System.Size);

            var Node = Inspect(Data);
            Assert.Equal("spd-pac", Node.Format);
            Assert.Empty(Node.Children);
            Assert.Equal("SC7710G", Node.Options["product"]);
        }

        [Fact]
        public void Parses_Synthetic_With_Data()
        {
            const int Header = PacImage.HeaderSize;
            const int DataStart = Header + 2 * PacImage.EntrySize;
            var First = Encoding.ASCII.GetBytes("first-payload!");
            var Second = Encoding.ASCII.GetBytes("second");

            var Image = new byte[DataStart + First.Length + Second.Length];
            WriteUcs2(Image, 0x00, "BP_R1.0.0", 24);
            WriteU32(Image, 0x30, (uint)Image.Length);
            WriteUcs2(Image, 0x34, "TESTPRODUCT", 256);
            WriteUcs2(Image, 0x234, "1.2.3", 256);
            WriteU32(Image, 0x434, 2);
            WriteU32(Image, 0x438, Header);
            WriteU32(Image, PacImage.MagicOffset, PacImage.Magic);

            WriteEntry(Image, Header, "FDL", "fdl1.bin", (uint)First.Length, (uint)DataStart);
            WriteEntry(Image, Header + PacImage.EntrySize, "System", "system.img",
                (uint)Second.Length, (uint)(DataStart + First.Length));
            Buffer.BlockCopy(First, 0, Image, DataStart, First.Length);
            Buffer.BlockCopy(Second, 0, Image, DataStart + First.Length, Second.Length);

            var Pac = PacImage.TryParse(Image);
            Assert.NotNull(Pac);
            Assert.False(Pac.Truncated);
            Assert.Equal(2, Pac.Files.Length);
            Assert.Equal("TESTPRODUCT", Pac.Product);

            var Node = Inspect(Image);
            Assert.Equal("spd-pac", Node.Format);
            Assert.Equal(2, Node.Children.Count);
            Assert.Equal("fdl1.bin", Node.Children[0].Name);
            Assert.Equal("system.img", Node.Children[1].Name);
            Assert.Equal(First.Length, Node.Children[0].Size);
            Assert.Equal(Second.Length, Node.Children[1].Size);
        }

        [Fact]
        public void Rejects_Random_And_Broken()
        {
            var Random = new byte[0x9000];
            new System.Random(569).NextBytes(Random);
            Assert.False(PacImage.Detect(Random));
            Assert.False(PacImage.Detect(Array.Empty<byte>()));

            var Path = Sample();
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            Assert.False(PacImage.Detect(Data.Take(0x800).ToArray()));

            var BadMagic = (byte[])Data.Clone();
            BadMagic[PacImage.MagicOffset] ^= 0xFF;
            Assert.False(PacImage.Detect(BadMagic));

            var BadCount = (byte[])Data.Clone();
            WriteU32(BadCount, 0x434, 0);
            Assert.False(PacImage.Detect(BadCount));
        }
    }
}
