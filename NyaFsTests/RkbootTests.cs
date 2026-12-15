using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsRockchip;
using System;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class RkbootTests
    {
        private static string Sample(string Name)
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
                var Path = System.IO.Path.Combine(Root, "private", "vendor-raw", Name);
                if (File.Exists(Path))
                    return Path;
            }
            return null;
        }

        private static ImageNode Inspect(byte[] Data)
        {
            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsRkbootPlugin());
            return new ImageInspector(Proc.Plugins).Inspect("loader.bin", Data, "loader.bin");
        }

        private static uint[] CrcTable;

        private static uint Crc(byte[] Data, int Length)
        {
            if (CrcTable == null)
            {
                var Table = new uint[256];
                for (uint I = 0; I < 256; I++)
                {
                    var Value = I << 24;
                    for (var Bit = 0; Bit < 8; Bit++)
                        Value = ((Value & 0x80000000) != 0)
                            ? (Value << 1) ^ 0x04C10DB7
                            : Value << 1;
                    Table[I] = Value;
                }
                CrcTable = Table;
            }

            uint Accumulator = 0;
            for (var I = 0; I < Length; I++)
                Accumulator = (Accumulator << 8) ^ CrcTable[((Accumulator >> 24) ^ Data[I]) & 0xFF];
            return Accumulator;
        }

        private static void WriteU32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
            Data[Offset + 2] = (byte)(Value >> 16);
            Data[Offset + 3] = (byte)(Value >> 24);
        }

        private static void WriteU16(byte[] Data, int Offset, ushort Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
        }

        private static byte[] Build(string Name, byte[] Payload)
        {
            const int Header = RkbootImage.HeaderSize;
            const int Entry = RkbootImage.EntrySize;
            var Table = Header;
            var DataOffset = Table + Entry;
            var Image = new byte[DataOffset + Payload.Length + 4];

            WriteU32(Image, 0, 0x544F4F42);            // "BOOT"
            WriteU16(Image, 4, Header);
            WriteU32(Image, 6, 0x213);
            WriteU32(Image, 0x0A, 0x1060000);
            WriteU16(Image, 0x0E, 2014);
            Image[0x10] = 3; Image[0x11] = 5; Image[0x12] = 9; Image[0x13] = 10; Image[0x14] = 2;
            WriteU32(Image, 0x15, 0x33313042);         // "B013"
            Image[0x25] = 1;                            // one loader entry
            WriteU32(Image, 0x26, (uint)Table);
            Image[0x2A] = Entry;
            Image[0x2B] = 0;
            Image[0x2C] = 0;

            Image[Table] = Entry;
            WriteU32(Image, Table + 1, 4);
            var NameBytes = Encoding.Unicode.GetBytes(Name);
            Buffer.BlockCopy(NameBytes, 0, Image, Table + 5, Math.Min(NameBytes.Length, 40));
            WriteU32(Image, Table + 0x2D, (uint)DataOffset);
            WriteU32(Image, Table + 0x31, (uint)Payload.Length);
            WriteU32(Image, Table + 0x35, 0);

            Buffer.BlockCopy(Payload, 0, Image, DataOffset, Payload.Length);
            WriteU32(Image, Image.Length - 4, Crc(Image, Image.Length - 4));
            return Image;
        }

        [Fact]
        public void Parses_Real_Rk3188_Loader()
        {
            var Path = Sample("rkboot-rk3188-loader.bin");
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            var Loader = RkbootImage.TryParse(Data);
            Assert.NotNull(Loader);
            Assert.Equal(0x544F4F42u, Loader.Tag);
            Assert.Equal(0x213u, Loader.Version);
            Assert.Equal("B013", Loader.Chip);
            Assert.Equal("2014-03-05 09:10:02", Loader.ReleaseTime);
            Assert.True(Loader.CrcValid);
            Assert.Equal(4, Loader.Entries.Length);
            Assert.Equal("3188_LPDDR2_300MHz_", Loader.Entries[0].Name);
            Assert.Equal(10736u, Loader.Entries[0].DataSize);
            Assert.Equal("FlashBoot", Loader.Entries[3].Name);
            Assert.Equal(116736u, Loader.Entries[3].DataSize);

            var Node = Inspect(Data);
            Assert.Equal("rkboot", Node.Format);
            Assert.Equal(4, Node.Children.Count);
            Assert.Equal("FlashData", Node.Children[2].Name);
        }

        [Fact]
        public void Parses_Rkfw_Inner_Loader()
        {
            var Path = Sample("rk976-rk3188-test.img");
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsRockchip.NyaFsRockchipCompositeImagePlugin());
            Proc.Plugins.Load(new NyaFsRkbootPlugin());
            var Node = new ImageInspector(Proc.Plugins).Inspect("update.img", Data, "update.img");

            Assert.Equal("rkfw", Node.Format);
            var Loader = Node.Children.FirstOrDefault(C => C.Format == "rkboot");
            Assert.NotNull(Loader);
            Assert.Equal(4, Loader.Children.Count);
        }

        [Fact]
        public void Parses_Synthetic()
        {
            var Payload = Enumerable.Range(0, 512).Select(I => (byte)(I * 7)).ToArray();
            var Image = Build("FlashBoot", Payload);

            var Loader = RkbootImage.TryParse(Image);
            Assert.NotNull(Loader);
            Assert.True(Loader.CrcValid);
            Assert.Single(Loader.Entries);
            Assert.Equal("FlashBoot", Loader.Entries[0].Name);
            Assert.Equal((uint)Payload.Length, Loader.Entries[0].DataSize);

            var Node = Inspect(Image);
            Assert.Equal("rkboot", Node.Format);
            Assert.Single(Node.Children);
            Assert.Equal("FlashBoot", Node.Children[0].Name);
            Assert.Equal(512L, Node.Children[0].Size);
        }

        [Fact]
        public void Rejects_Random_And_Broken()
        {
            var Random = new byte[0x400];
            new System.Random(1231).NextBytes(Random);
            Assert.False(RkbootImage.Detect(Random));
            Assert.False(RkbootImage.Detect(Array.Empty<byte>()));

            var Image = Build("FlashBoot", new byte[64]);

            var BadCrc = (byte[])Image.Clone();
            BadCrc[0x66 + 10] ^= 0xFF;
            Assert.Null(RkbootImage.TryParse(BadCrc));

            var BadTag = (byte[])Image.Clone();
            BadTag[0] = (byte)'X';
            Assert.False(RkbootImage.Detect(BadTag));

            var BadData = (byte[])Image.Clone();
            WriteU32(BadData, 0x66 + 0x31, 0x100000);
            Assert.Null(RkbootImage.TryParse(BadData));
        }
    }
}
