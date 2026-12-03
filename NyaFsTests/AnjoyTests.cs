using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsAnjoy;
using System;
using System.IO;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class AnjoyTests
    {
        private static void WriteU32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
            Data[Offset + 2] = (byte)(Value >> 16);
            Data[Offset + 3] = (byte)(Value >> 24);
        }

        private static byte[] Build(string Model, byte[] Kernel, byte[] Rootfs)
        {
            const int KernelOffset = 0x40;
            var Total = KernelOffset + Kernel.Length + Rootfs.Length;
            var Result = new byte[Total];

            Buffer.BlockCopy(Encoding.ASCII.GetBytes("ANJOY888"), 0, Result, 0, 8);
            WriteU32(Result, 12, (uint)Total);
            WriteU32(Result, 16, 3);
            WriteU32(Result, 20, KernelOffset);
            WriteU32(Result, 24, (uint)Kernel.Length);
            WriteU32(Result, 28, 0);
            var Name = Encoding.ASCII.GetBytes(Model);
            Buffer.BlockCopy(Name, 0, Result, 32, Math.Min(Name.Length, KernelOffset - 32));

            Buffer.BlockCopy(Kernel, 0, Result, KernelOffset, Kernel.Length);
            Buffer.BlockCopy(Rootfs, 0, Result, KernelOffset + Kernel.Length, Rootfs.Length);

            WriteU32(Result, 28, AnjoyImage.Crc32(Result, KernelOffset, Kernel.Length));
            return Result;
        }

        private static ImageNode Inspect(byte[] Data, string Name = "fw.bin")
        {
            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsAnjoyPlugin());
            return new ImageInspector(Proc.Plugins).Inspect(Name, Data, Name);
        }

        [Fact]
        public void Parses_Synthetic()
        {
            var Kernel = Encoding.ASCII.GetBytes("\x27\x05\x19\x56kernel");
            var Rootfs = Encoding.ASCII.GetBytes("hsqsrootfs");
            var Data = Build("TEST_MODEL", Kernel, Rootfs);

            var Firmware = AnjoyImage.TryParse(Data);
            Assert.NotNull(Firmware);
            Assert.Equal(3u, Firmware.Version);
            Assert.Equal("TEST_MODEL", Firmware.Model);
            Assert.Equal(0x40u, Firmware.KernelOffset);
            Assert.Equal((uint)Kernel.Length, Firmware.KernelSize);
            Assert.Equal((uint)Rootfs.Length, Firmware.RootfsLength);
            Assert.Equal(Firmware.KernelCrc, AnjoyImage.Crc32(Data, Firmware.KernelOffset, Firmware.KernelSize));

            var Node = Inspect(Data);
            Assert.Equal("anjoy", Node.Format);
            Assert.Equal(2, Node.Children.Count);
            Assert.Equal("kernel", Node.Children[0].Name);
            Assert.Equal(Kernel.Length, Node.Children[0].Size);
            Assert.Equal("rootfs", Node.Children[1].Name);
            Assert.Equal(Rootfs.Length, Node.Children[1].Size);
        }

        [Fact]
        public void Parses_Real_Fca30()
        {
            var Path = TestCorpus.Resolve("private/vendor-raw/anjoy-fca30-3.0.6.5.bin");
            if (!File.Exists(Path)) return;

            var Data = File.ReadAllBytes(Path);
            var Firmware = AnjoyImage.TryParse(Data);
            Assert.NotNull(Firmware);
            Assert.Equal("FH8852V200_LINUX", Firmware.Model);
            Assert.Equal(0x614u, Firmware.KernelOffset);
            Assert.Equal(0x16CCA0u, Firmware.KernelSize);
            Assert.Equal(0x0787A6A4u, Firmware.KernelCrc);
            Assert.Equal(Firmware.KernelCrc, AnjoyImage.Crc32(Data, Firmware.KernelOffset, Firmware.KernelSize));

            Assert.Equal("\x27\x05\x19\x56", Encoding.ASCII.GetString(Data, (int)Firmware.KernelOffset, 4));
            Assert.Equal("hsqs", Encoding.ASCII.GetString(Data, (int)Firmware.RootfsOffset, 4));

            var Node = Inspect(Data, Path);
            Assert.Equal("anjoy", Node.Format);
            Assert.Equal(2, Node.Children.Count);
            Assert.Equal("kernel", Node.Children[0].Name);
            Assert.True((Node.Children[0].Children.Count > 0) || (Node.Children[0].Format == "legacy"));
            Assert.Equal("rootfs", Node.Children[1].Name);
        }

        [Fact]
        public void Rejects_Broken()
        {
            var Data = Build("MODEL", new byte[64], new byte[128]);

            var BadMagic = (byte[])Data.Clone();
            BadMagic[0] = (byte)'X';
            Assert.Null(AnjoyImage.TryParse(BadMagic));
            Assert.False(AnjoyImage.Detect(new byte[256]));

            var BadTotal = (byte[])Data.Clone();
            WriteU32(BadTotal, 12, (uint)(Data.Length + 1));
            Assert.Null(AnjoyImage.TryParse(BadTotal));

            var BadOffset = (byte[])Data.Clone();
            WriteU32(BadOffset, 20, 4);
            Assert.Null(AnjoyImage.TryParse(BadOffset));

            var ZeroKernel = (byte[])Data.Clone();
            WriteU32(ZeroKernel, 24, 0);
            Assert.Null(AnjoyImage.TryParse(ZeroKernel));

            var NoRootfs = (byte[])Data.Clone();
            WriteU32(NoRootfs, 24, (uint)(Data.Length - 0x40));
            Assert.Null(AnjoyImage.TryParse(NoRootfs));

            var BadModel = (byte[])Data.Clone();
            BadModel[32] = 0x01;
            Assert.Null(AnjoyImage.TryParse(BadModel));

            Assert.Null(AnjoyImage.TryParse(Array.Empty<byte>()));
        }
    }
}
