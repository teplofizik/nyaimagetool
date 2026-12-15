using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsInstar;
using System;
using System.IO;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class BnegTests
    {
        private static void WriteU32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
            Data[Offset + 2] = (byte)(Value >> 16);
            Data[Offset + 3] = (byte)(Value >> 24);
        }

        private static byte[] Build(byte[] Kernel, byte[] Rootfs, uint Major = 1, uint Minor = 1)
        {
            var Result = new byte[BnegImage.HeaderSize + Kernel.Length + Rootfs.Length];
            Buffer.BlockCopy(Encoding.ASCII.GetBytes("BNEG"), 0, Result, 0, 4);
            WriteU32(Result, 4, Major);
            WriteU32(Result, 8, Minor);
            WriteU32(Result, 12, (uint)Kernel.Length);
            WriteU32(Result, 16, (uint)Rootfs.Length);
            Buffer.BlockCopy(Kernel, 0, Result, BnegImage.HeaderSize, Kernel.Length);
            Buffer.BlockCopy(Rootfs, 0, Result, BnegImage.HeaderSize + Kernel.Length, Rootfs.Length);
            return Result;
        }

        private static ImageNode Inspect(byte[] Data, string Name = "fw.bin")
        {
            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsBnegPlugin());
            return new ImageInspector(Proc.Plugins).Inspect(Name, Data, Name);
        }

        [Fact]
        public void Parses_Synthetic()
        {
            var Kernel = Encoding.ASCII.GetBytes("PK\x03\x04kernel-zip");
            var Rootfs = Encoding.ASCII.GetBytes("-rom1fs-rootfs");
            var Data = Build(Kernel, Rootfs);

            var Firmware = BnegImage.TryParse(Data);
            Assert.NotNull(Firmware);
            Assert.Equal(1u, Firmware.Major);
            Assert.Equal(1u, Firmware.Minor);
            Assert.Equal((uint)Kernel.Length, Firmware.KernelLength);
            Assert.Equal((uint)Rootfs.Length, Firmware.RootfsLength);
            Assert.Equal(BnegImage.HeaderSize, Firmware.KernelOffset);
            Assert.Equal(BnegImage.HeaderSize + Kernel.Length, Firmware.RootfsOffset);

            var Node = Inspect(Data);
            Assert.Equal("bneg", Node.Format);
            Assert.Equal(2, Node.Children.Count);
            Assert.Equal("kernel", Node.Children[0].Name);
            Assert.Equal(Kernel.Length, Node.Children[0].Size);
            Assert.Equal("rootfs", Node.Children[1].Name);
            Assert.Equal(Rootfs.Length, Node.Children[1].Size);
        }

        [Fact]
        public void Parses_Real_In2905v2()
        {
            var Path = TestCorpus.Resolve("private/vendor-raw/instar-in2905v2-57.35.2.59.bin");
            if (!File.Exists(Path)) return;

            var Data = File.ReadAllBytes(Path);
            var Firmware = BnegImage.TryParse(Data);
            Assert.NotNull(Firmware);
            Assert.Equal(1u, Firmware.Major);
            Assert.Equal(1u, Firmware.Minor);
            Assert.Equal(740272u, Firmware.KernelLength);
            Assert.Equal(986112u, Firmware.RootfsLength);
            Assert.Equal((long)Data.Length, (long)BnegImage.HeaderSize + Firmware.KernelLength + Firmware.RootfsLength);

            // kernel is a ZIP, rootfs is a big-endian ROMFS
            Assert.Equal(0x04034b50u, ReadLe(Data, (int)Firmware.KernelOffset));
            Assert.Equal("-rom1fs-", Encoding.ASCII.GetString(Data, (int)Firmware.RootfsOffset, 8));

            var Node = Inspect(Data, Path);
            Assert.Equal("bneg", Node.Format);
            Assert.Equal(2, Node.Children.Count);
            Assert.Equal("rootfs", Node.Children[1].Name);
            Assert.Equal("Filesystem", Node.Children[1].Kind.ToString());
        }

        [Fact]
        public void Rejects_Broken()
        {
            var Data = Build(new byte[32], new byte[64]);

            var BadMagic = (byte[])Data.Clone();
            BadMagic[0] = (byte)'X';
            Assert.Null(BnegImage.TryParse(BadMagic));
            Assert.False(BnegImage.Detect(new byte[64]));

            var BadVersion = (byte[])Data.Clone();
            WriteU32(BadVersion, 4, 2);
            Assert.Null(BnegImage.TryParse(BadVersion));

            var ZeroKernel = (byte[])Data.Clone();
            WriteU32(ZeroKernel, 12, 0);
            Assert.Null(BnegImage.TryParse(ZeroKernel));

            // Lengths run past EOF.
            var TooLong = (byte[])Data.Clone();
            WriteU32(TooLong, 16, 0x10000);
            Assert.Null(BnegImage.TryParse(TooLong));

            Assert.Null(BnegImage.TryParse(Array.Empty<byte>()));
            Assert.Null(BnegImage.TryParse(new byte[BnegImage.HeaderSize]));
        }

        private static uint ReadLe(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));
    }
}
