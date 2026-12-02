using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsBdl;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class BdlTests
    {
        private static void WriteU32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
            Data[Offset + 2] = (byte)(Value >> 16);
            Data[Offset + 3] = (byte)(Value >> 24);
        }

        private static void WriteU64(byte[] Data, int Offset, ulong Value)
        {
            WriteU32(Data, Offset, (uint)Value);
            WriteU32(Data, Offset + 4, (uint)(Value >> 32));
        }

        private static void WriteAscii(byte[] Data, int Offset, string Value, int Length)
        {
            var Bytes = Encoding.ASCII.GetBytes(Value);
            Buffer.BlockCopy(Bytes, 0, Data, Offset, Math.Min(Bytes.Length, Length));
        }

        private static byte[] Build(List<(string Name, byte[] Data)> Files)
        {
            var PackageHeader = BdlImage.PackageHeaderSize;
            var EntriesLength = Files.Count * BdlImage.EntrySize;
            var DataStart = PackageHeader + EntriesLength;
            var DataLength = Files.Sum(F => F.Data.Length);
            var PackageSize = DataStart + DataLength;

            var Image = new byte[BdlImage.HeaderSize + BdlImage.ListEntrySize + PackageSize];
            WriteAscii(Image, 0, "ibdl", 4);
            WriteAscii(Image, 0x04, "1.0", 8);
            WriteU32(Image, 0x10, 1);
            WriteAscii(Image, 0x20, "2026-12-02", 256);
            WriteAscii(Image, 0x120, "TestCo", 256);
            WriteAscii(Image, 0x220, "MODEL-1", 256);
            WriteAscii(Image, 0x329, "9.9.9", 256);
            WriteAscii(Image, 0x429, "unit test package", 1280);

            var PackageOffset = BdlImage.HeaderSize + BdlImage.ListEntrySize;
            WriteU64(Image, BdlImage.HeaderSize, (ulong)PackageOffset);
            WriteU64(Image, BdlImage.HeaderSize + 8, (ulong)PackageSize);

            WriteAscii(Image, PackageOffset, "ipkg", 4);
            WriteU32(Image, PackageOffset + 0x10, (uint)Files.Count);
            WriteAscii(Image, PackageOffset + 0x020, "1.2.3", 256);
            WriteAscii(Image, PackageOffset + 0x120, "TestCo", 256);
            WriteAscii(Image, PackageOffset + 0x220, "firmware", 256);

            var Position = DataStart;
            for (var I = 0; I < Files.Count; I++)
            {
                var Entry = PackageOffset + PackageHeader + I * BdlImage.EntrySize;
                WriteAscii(Image, Entry, Files[I].Name, 256);
                WriteU64(Image, Entry + 0x100, (ulong)Position);
                WriteU64(Image, Entry + 0x108, (ulong)Files[I].Data.Length);
                WriteU32(Image, Entry + 0x110, 0x12345678u);
                Buffer.BlockCopy(Files[I].Data, 0, Image, PackageOffset + Position, Files[I].Data.Length);
                Position += Files[I].Data.Length;
            }

            return Image;
        }

        private static ImageNode Inspect(byte[] Data)
        {
            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsBdlPlugin());
            return new ImageInspector(Proc.Plugins).Inspect("fw.bdl", Data, "fw.bdl");
        }

        [Fact]
        public void Parses_Synthetic()
        {
            var Kernel = Encoding.ASCII.GetBytes("kernel-bytes");
            var Rootfs = Encoding.ASCII.GetBytes("rootfs-bytes");
            var Image = Build(new List<(string, byte[])>
            {
                ("kernel.bin", Kernel),
                ("rootfs.img", Rootfs)
            });

            var Firmware = BdlImage.TryParse(Image);
            Assert.NotNull(Firmware);
            Assert.Equal("MODEL-1", Firmware.Model);
            Assert.Equal("9.9.9", Firmware.Version);
            Assert.Equal("TestCo", Firmware.Manufacturer);
            Assert.Single(Firmware.Packages);
            Assert.Equal("firmware", Firmware.Packages[0].Name);
            Assert.Equal(2, Firmware.Packages[0].Files.Length);
            Assert.Equal("kernel.bin", Firmware.Packages[0].Files[0].Name);
            Assert.Equal(Kernel.Length, Firmware.Packages[0].Files[0].Size);

            var Node = Inspect(Image);
            Assert.Equal("bdl", Node.Format);
            Assert.Equal(2, Node.Children.Count);
            Assert.Equal("kernel.bin", Node.Children[0].Name);
            Assert.Equal("rootfs.img", Node.Children[1].Name);
            Assert.Equal(Kernel.Length, Node.Children[0].Size);
            Assert.Equal("MODEL-1", Node.Options["model"]);
        }

        [Fact]
        public void Rejects_Random_And_Broken()
        {
            var Random = new byte[0x1000];
            new System.Random(1601).NextBytes(Random);
            Assert.False(BdlImage.Detect(Random));
            Assert.False(BdlImage.Detect(Array.Empty<byte>()));

            var Image = Build(new List<(string, byte[])> { ("file.bin", new byte[32]) });

            var BadMagic = (byte[])Image.Clone();
            BadMagic[0] = (byte)'X';
            Assert.False(BdlImage.Detect(BadMagic));

            var BadCount = (byte[])Image.Clone();
            WriteU32(BadCount, 0x10, 0);
            Assert.Null(BdlImage.TryParse(BadCount));

            var BadPackage = (byte[])Image.Clone();
            BadPackage[BdlImage.HeaderSize + BdlImage.ListEntrySize] = (byte)'X';
            Assert.Null(BdlImage.TryParse(BadPackage));

            var BadOffset = (byte[])Image.Clone();
            WriteU64(BadOffset, BdlImage.HeaderSize, 0x7FFFFFF0UL);
            Assert.Null(BdlImage.TryParse(BadOffset));
        }
    }
}
