using System;
using System.IO;
using System.Linq;
using System.Text;
using NyaFs.ImageFormat;
using NyaFsNetgear;
using Xunit;

namespace NyaFsTests
{
    public class NetgearTests
    {
        private static void WriteBe32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)(Value >> 24);
            Data[Offset + 1] = (byte)(Value >> 16);
            Data[Offset + 2] = (byte)(Value >> 8);
            Data[Offset + 3] = (byte)Value;
        }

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

        [Fact]
        public void Netgear_Chk_Parses_Kernel_And_Rootfs()
        {
            var Board = "U12H072T00_NETGEAR";
            var HeaderSize = 40 + Board.Length;
            var Data = new byte[0x4000];
            WriteBe32(Data, 0, NetgearFirmware.ChkMagic);
            WriteBe32(Data, 4, (uint)HeaderSize);
            WriteBe32(Data, 24, 0x100);
            WriteBe32(Data, 28, 0x1000);
            Encoding.ASCII.GetBytes(Board).CopyTo(Data, 40);

            var Kernel = HeaderSize;
            Data[Kernel] = 0x27;
            Data[Kernel + 1] = 0x05;
            Data[Kernel + 2] = 0x19;
            Data[Kernel + 3] = 0x56;

            var RootFs = HeaderSize + 0x100;
            WriteSquashFs(Data, RootFs);

            var Firmware = NetgearFirmware.TryParse(Data);

            Assert.NotNull(Firmware);
            Assert.Equal(NetgearVariant.Chk, Firmware.Variant);
            Assert.Equal(Board, Firmware.BoardId);
            Assert.Equal(HeaderSize, Firmware.HeaderSize);
            Assert.Equal(HeaderSize, Firmware.KernelOffset);
            Assert.Equal(0x100, Firmware.KernelSize);
            Assert.Equal(RootFs, Firmware.RootFsOffset);
            Assert.Equal(0x1000, Firmware.RootFsSize);

            var Images = new NyaFsNetgearPlugin().GetImages(new ImageData(Data));
            Assert.Equal(2, Images.Length);
            Assert.Equal("kernel", Images[0].Name);
            Assert.Equal("rootfs", Images[1].Name);
        }

        [Fact]
        public void Netgear_Img_Parses_Kernel_And_Rootfs()
        {
            var Data = new byte[0x2000];
            Array.Fill(Data, (byte)0xFF);
            Encoding.ASCII.GetBytes("device:WNDR3700\nversion:V1.0\nregion:NA\n").CopyTo(Data, 0);

            const int KernelOffset = 0x100;
            Data[KernelOffset] = 0x27;
            Data[KernelOffset + 1] = 0x05;
            Data[KernelOffset + 2] = 0x19;
            Data[KernelOffset + 3] = 0x56;
            WriteBe32(Data, KernelOffset + 12, 0x100);
            Data[KernelOffset + 0x1E] = 2;

            const int RootFs = 0x400;
            WriteSquashFs(Data, RootFs);

            var Firmware = NetgearFirmware.TryParse(Data);
            Assert.NotNull(Firmware);
            Assert.Equal(NetgearVariant.Img, Firmware.Variant);
            Assert.Equal(KernelOffset, Firmware.KernelOffset);
            Assert.Equal(0x140, Firmware.KernelSize);
            Assert.Equal(RootFs, Firmware.RootFsOffset);
            Assert.Equal(Data.Length - RootFs, Firmware.RootFsSize);

            var Images = new NyaFsNetgearPlugin().GetImages(new ImageData(Data));
            Assert.Equal(new[] { "kernel", "rootfs" }, Images.Select(I => I.Name).ToArray());
            Assert.Equal(ImageKind.Kernel, Images[0].Kind);
            Assert.Equal(KernelOffset, Images[0].Offset);
            Assert.Equal(RootFs, Images[1].Offset);
        }

        [Fact]
        public void Netgear_Img_OpenWrt_Wndr3700_Corpus()
        {
            var Path = TestCorpus.Resolve("private/router-quirks/netgear-wndr3700-openwrt/factory.img");
            if (!File.Exists(Path))
                return;

            var Data = File.ReadAllBytes(Path);
            var Firmware = NetgearFirmware.TryParse(Data);
            Assert.NotNull(Firmware);
            Assert.Equal(NetgearVariant.Img, Firmware.Variant);
            Assert.Equal("WNDR3700", Firmware.Device);
            Assert.Equal(0x2454C0, Firmware.RootFsOffset);
            Assert.True(Firmware.HasRootFs);

            var Images = new NyaFsNetgearPlugin().GetImages(new ImageData(Data));
            Assert.Equal("rootfs", Images.Single().Name);
            Assert.Equal(0x2454C0, Images.Single().Offset);
        }

        [Fact]
        public void Netgear_Rejects_Invalid_Chk()
        {
            var Data = new byte[0x1000];
            WriteBe32(Data, 0, NetgearFirmware.ChkMagic);
            WriteBe32(Data, 4, 0x28);
            WriteBe32(Data, 24, 0x7FFFFFFF);
            Assert.Null(NetgearFirmware.TryParse(Data));
        }

        [Fact]
        public void Netgear_Img_Wndr3700_Corpus()
        {
            var Root = TestCorpus.Root;
            var Path = System.IO.Path.Combine(Root, "private", "router-quirks", "netgear-wndr3700-img",
                "WNDR3700-V1.0.16.98NA.img");
            if (!File.Exists(Path)) return;

            var Data = File.ReadAllBytes(Path);
            var Firmware = NetgearFirmware.TryParse(Data);

            Assert.NotNull(Firmware);
            Assert.Equal(NetgearVariant.Img, Firmware.Variant);
            Assert.Equal("WNDR3700", Firmware.Device);
            Assert.Equal("V1.0.16.98", Firmware.Version);
            Assert.Equal("NA", Firmware.Region);
            Assert.Equal(0xC0, Firmware.RootFsOffset);
            Assert.True(Firmware.HasRootFs);

            var Images = new NyaFsNetgearPlugin().GetImages(new ImageData(Data));
            Assert.Single(Images);
            Assert.Equal("rootfs", Images[0].Name);
            Assert.Equal(0xC0, Images[0].Offset);
        }
    }
}
