using System;
using System.IO;
using System.Text;
using NyaFs.ImageFormat;
using NyaFsTrx;
using Xunit;

namespace NyaFsTests
{
    public class TrxTests
    {
        private static void WriteLe16(byte[] Data, int Offset, ushort Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
        }

        private static void WriteLe32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
            Data[Offset + 2] = (byte)(Value >> 16);
            Data[Offset + 3] = (byte)(Value >> 24);
        }

        private static void WriteSquashFs(byte[] Data, int Offset)
        {
            Data[Offset + 0] = (byte)'h';
            Data[Offset + 1] = (byte)'s';
            Data[Offset + 2] = (byte)'q';
            Data[Offset + 3] = (byte)'s';
            WriteLe32(Data, Offset + 4, 10);
            WriteLe32(Data, Offset + 8, 0x66000000);
            WriteLe32(Data, Offset + 12, 0x20000);
            WriteLe32(Data, Offset + 16, 0);
            WriteLe16(Data, Offset + 20, 4);
            WriteLe16(Data, Offset + 22, 17);
            WriteLe16(Data, Offset + 24, 0);
            WriteLe16(Data, Offset + 26, 0);
            WriteLe16(Data, Offset + 28, 4);
            WriteLe16(Data, Offset + 30, 0);
            WriteLe32(Data, Offset + 40, 0x8000);
        }

        private static byte[] BuildTrx()
        {
            var Data = new byte[0x4000];
            Data[0] = (byte)'H';
            Data[1] = (byte)'D';
            Data[2] = (byte)'R';
            Data[3] = (byte)'0';
            WriteLe32(Data, 4, 0x4000);
            WriteLe32(Data, 8, 0x12345678);
            WriteLe16(Data, 12, 0);
            WriteLe16(Data, 14, 1);
            WriteLe32(Data, 16, 0x1C);
            WriteLe32(Data, 20, 0x1000);
            WriteLe32(Data, 24, 0);

            Data[0x1C] = 0x1F;
            Data[0x1D] = 0x8B;
            WriteSquashFs(Data, 0x1000);
            return Data;
        }

        [Fact]
        public void Trx_Parses_Kernel_And_Rootfs()
        {
            var Data = BuildTrx();
            var Firmware = TrxFirmware.TryParse(Data);

            Assert.NotNull(Firmware);
            Assert.Equal(0x4000u, Firmware.Length);
            Assert.Equal(2, Firmware.Parts.Length);
            Assert.True(Firmware.HasKernel);
            Assert.True(Firmware.HasRootFs);
            Assert.Equal("kernel", Firmware.Parts[0].Name);
            Assert.Equal(0x1C, Firmware.Parts[0].Offset);
            Assert.Equal("rootfs", Firmware.Parts[1].Name);
            Assert.Equal(0x1000, Firmware.Parts[1].Offset);
            Assert.Equal(0x3000, Firmware.Parts[1].Size);

            var Plugin = new NyaFsTrxPlugin();
            Assert.True(Plugin.DetectImage(new ImageData(Data)));

            var Images = Plugin.GetImages(new ImageData(Data));
            Assert.Equal(2, Images.Length);
            Assert.Equal("kernel", Images[0].Name);
            Assert.Equal("rootfs", Images[1].Name);
            Assert.Equal(0x1000, Images[1].Offset);
            Assert.Equal((byte)'h', Images[1].Content[0]);
        }

        [Fact]
        public void Trx_Parses_Asus_Footer()
        {
            var Data = BuildTrx();
            var Footer = Data.Length - 64;
            Data[Footer + 0] = 1;
            Data[Footer + 1] = 9;
            Data[Footer + 2] = 2;
            Data[Footer + 3] = 7;
            Encoding.ASCII.GetBytes("WL500g      ").CopyTo(Data, Footer + 4);

            var Firmware = TrxFirmware.TryParse(Data);

            Assert.NotNull(Firmware);
            Assert.Equal("WL500g", Firmware.AsusProduct);
            Assert.Equal("1.9.2.7", Firmware.AsusVersion);
        }

        [Fact]
        public void Trx_Rejects_Invalid_Offsets()
        {
            var Data = BuildTrx();
            WriteLe32(Data, 20, 0x2000);
            WriteLe32(Data, 24, 0x1000);
            Assert.Null(TrxFirmware.TryParse(Data));

            var Random = new byte[0x4000];
            Assert.Null(TrxFirmware.TryParse(Random));
        }

        [Fact]
        public void Trx_Classifies_DdWrt_SquashFs3_Lzma_Rootfs()
        {
            var Data = new byte[0x40];
            Data[0] = (byte)'H'; Data[1] = (byte)'D'; Data[2] = (byte)'R'; Data[3] = (byte)'0';
            Data[4] = 0x40;
            Data[16] = 0x20;
            Data[0x20] = (byte)'q'; Data[0x21] = (byte)'s';
            Data[0x22] = (byte)'h'; Data[0x23] = (byte)'s';
            var Firmware = TrxFirmware.TryParse(Data);
            Assert.NotNull(Firmware);
            Assert.True(Firmware.HasRootFs);
            Assert.Equal("rootfs", Firmware.RootFs.Name);
            Assert.True(Firmware.RootFs.IsRootFs);
        }

        [Fact]
        public void Trx_OpenWrt_Brcm47xx_Corpus()
        {
            var Root = TestCorpus.Root;
            var Path = System.IO.Path.Combine(Root, "private", "router-quirks", "trx-openwrt-brcm47xx",
                "openwrt-23.05.5-bcm47xx-generic-standard-squashfs.trx");
            if (!File.Exists(Path)) return;

            var Firmware = TrxFirmware.TryParse(File.ReadAllBytes(Path));

            Assert.NotNull(Firmware);
            Assert.Equal(0x581000u, Firmware.Length);
            Assert.Equal(3, Firmware.Parts.Length);
            Assert.Equal(0x1C, Firmware.Parts[0].Offset);
            Assert.True(Firmware.Parts[0].IsKernel);
            Assert.Equal(0x226C00, Firmware.RootFs.Offset);
            Assert.True(Firmware.HasRootFs);
        }
    }
}
