using System;
using System.Text;
using NyaFs.ImageFormat;
using NyaFsDLink;
using Xunit;

namespace NyaFsTests
{
    public class DLinkTests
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

        private static void WriteBe32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)(Value >> 24);
            Data[Offset + 1] = (byte)(Value >> 16);
            Data[Offset + 2] = (byte)(Value >> 8);
            Data[Offset + 3] = (byte)Value;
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

        private static void WriteUImage(byte[] Data, string Name)
        {
            Data[0] = 0x27;
            Data[1] = 0x05;
            Data[2] = 0x19;
            Data[3] = 0x56;
            WriteBe32(Data, 12, 0x1000);
            WriteBe32(Data, 16, 0x80000000);
            WriteBe32(Data, 20, 0x80289000);
            Data[28] = 0x05;
            Data[29] = 0x05;
            Data[30] = 0x02;
            Data[31] = 0x03;
            Encoding.ASCII.GetBytes(Name).CopyTo(Data, 32);
        }

        private static void AddRuSignature(byte[] Data, string Version)
        {
            var Offset = Data.Length - 40;
            Encoding.ASCII.GetBytes("DATAM" + Version + "DATAM").CopyTo(Data, Offset);
            Offset += 5 + Version.Length + 5;
            for (var I = 0; I < 16; I++)
                Data[Offset + I] = (byte)(I + 1);
            Data[Offset + 16] = 0x00;
            Data[Offset + 17] = 0xC0;
            Data[Offset + 18] = 0xFF;
            Data[Offset + 19] = 0xEE;
        }

        [Fact]
        public void DLink_UImage_With_SquashFs_And_RuSignature()
        {
            var Data = new byte[0x40000];
            WriteUImage(Data, "DIR_878_MT7621AT");
            WriteSquashFs(Data, 0x20000);
            AddRuSignature(Data, "2.39.0");

            var Firmware = DLinkFirmware.TryParse(Data);

            Assert.NotNull(Firmware);
            Assert.Equal(DLinkVariant.UImage, Firmware.Variant);
            Assert.Equal("DIR_878_MT7621AT", Firmware.UImageName);
            Assert.Equal(0x20000, Firmware.RootFsOffset);
            Assert.True(Firmware.HasRootFs);
            Assert.True(Firmware.Signed);
            Assert.Equal("2.39.0", Firmware.RuVersion);

            var Images = new NyaFsDLinkPlugin().GetImages(new ImageData(Data));
            Assert.Equal(2, Images.Length);
            Assert.Equal("kernel", Images[0].Name);
            Assert.Equal("rootfs", Images[1].Name);
            Assert.Equal(0x20000, Images[1].Offset);
        }

        [Fact]
        public void DLink_Cr6b_With_SquashFs()
        {
            var Data = new byte[0x30000];
            Encoding.ASCII.GetBytes("cr6b").CopyTo(Data, 0);
            WriteSquashFs(Data, 0x10000);

            var Firmware = DLinkFirmware.TryParse(Data);

            Assert.NotNull(Firmware);
            Assert.Equal(DLinkVariant.Cr6b, Firmware.Variant);
            Assert.Equal(0x10000, Firmware.RootFsOffset);
            Assert.True(Firmware.HasRootFs);

            var Images = new NyaFsDLinkPlugin().GetImages(new ImageData(Data));
            Assert.Equal(2, Images.Length);
            Assert.Equal("header", Images[0].Name);
            Assert.Equal("rootfs", Images[1].Name);
        }

        [Fact]
        public void DLink_Wrgg_Is_Opaque()
        {
            var Data = new byte[0x30000];
            Encoding.ASCII.GetBytes("wrgg19_c_dlwbr_dir300").CopyTo(Data, 0);

            var Firmware = DLinkFirmware.TryParse(Data);

            Assert.NotNull(Firmware);
            Assert.Equal(DLinkVariant.Wrgg, Firmware.Variant);
            Assert.False(Firmware.HasRootFs);
            Assert.Equal("wrgg19_c_dlwbr_dir300", Firmware.WrggSignature);

            var Images = new NyaFsDLinkPlugin().GetImages(new ImageData(Data));
            Assert.Equal(2, Images.Length);
            Assert.Equal("header", Images[0].Name);
            Assert.Equal("payload", Images[1].Name);
        }

        [Fact]
        public void DLink_Hdr0_Is_Opaque()
        {
            var Data = new byte[0x30000];
            Encoding.ASCII.GetBytes("HDR0").CopyTo(Data, 0);
            WriteLe32(Data, 4, 0x2FFE0);

            var Firmware = DLinkFirmware.TryParse(Data);

            Assert.NotNull(Firmware);
            Assert.Equal(DLinkVariant.Hdr0, Firmware.Variant);
            Assert.False(Firmware.HasRootFs);
            Assert.Equal(0x2FFE0u, Firmware.HdrLength);
        }

        [Fact]
        public void DLink_Rejects_Random_Data()
        {
            var Data = new byte[0x30000];
            for (var I = 0; I < Data.Length; I++)
                Data[I] = (byte)(I * 37 + 11);

            Assert.Null(DLinkFirmware.TryParse(Data));
        }
    }
}
