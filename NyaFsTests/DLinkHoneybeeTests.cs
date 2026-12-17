using System;
using System.IO;
using System.Linq;
using System.Text;
using NyaFs.ImageFormat;
using NyaFsDLink;
using Xunit;

namespace NyaFsTests
{
    public class DLinkHoneybeeTests
    {
        [Fact]
        public void Parses_Synthetic_Honeybee()
        {
            var Data = new byte[0x10000];
            Array.Fill(Data, (byte)0xFF);
            Data[0] = 0x48;
            Data[1] = 0;
            Data[2] = 0;
            Data[3] = 0;
            Encoding.ASCII.GetBytes("HONEYBEE-FIRMWARE-TEST\0").CopyTo(Data, 0x10);
            Data[0x48] = 0x27;
            Data[0x49] = 0x05;
            Data[0x4A] = 0x19;
            Data[0x4B] = 0x56;

            const int RootFs = 0x4000;
            Encoding.ASCII.GetBytes("hsqs").CopyTo(Data, RootFs);
            WriteLe32(Data, RootFs + 12, 0x20000);
            WriteLe16(Data, RootFs + 20, 4);
            WriteLe16(Data, RootFs + 22, 17);
            WriteLe16(Data, RootFs + 28, 4);
            WriteLe16(Data, RootFs + 30, 0);
            WriteLe32(Data, RootFs + 40, 0x8000);
            Data[Data.Length - 4] = 0xDE;
            Data[Data.Length - 3] = 0xAD;
            Data[Data.Length - 2] = 0xC0;
            Data[Data.Length - 1] = 0xDE;

            var Fw = DLinkFirmware.TryParse(Data);
            Assert.NotNull(Fw);
            Assert.Equal(DLinkVariant.Honeybee, Fw.Variant);
            Assert.Equal("HONEYBEE-FIRMWARE-TEST", Fw.UImageName);
            Assert.Equal(0x48, Fw.HeaderSize);
            Assert.Equal(RootFs, Fw.RootFsOffset);
            Assert.Equal(0x8000, Fw.RootFsSize);

            var Plugin = new NyaFsDLinkPlugin();
            Assert.True(Plugin.DetectImage(new ImageData(Data)));
            var Images = Plugin.GetImages(new ImageData(Data));
            Assert.Equal(new[] { "kernel", "rootfs" }, Images.Select(I => I.Name).ToArray());
            Assert.Equal(0x48, Images[0].Offset);
            Assert.Equal(RootFs - 0x48, Images[0].Size);
            Assert.Equal(RootFs, Images[1].Offset);
            Assert.Equal("hsqs", Encoding.ASCII.GetString(Images[1].Content, 0, 4));
        }

        [Fact]
        public void Parses_Real_Dap1330_Honeybee_If_Available()
        {
            var Path = TestCorpus.Resolve("private/router-quirks/dlink-dap-1330-a1-honeybee/factory.bin");
            if (!File.Exists(Path))
                return;

            var Data = File.ReadAllBytes(Path);
            var Fw = DLinkFirmware.TryParse(Data);
            Assert.NotNull(Fw);
            Assert.Equal(DLinkVariant.Honeybee, Fw.Variant);
            Assert.StartsWith("HONEYBEE-FIRMWARE-DAP-1330", Fw.UImageName);
            Assert.Equal(0x48, Fw.HeaderSize);
            Assert.Equal(0x240048, Fw.RootFsOffset);
            Assert.True(Fw.RootFsSize > 0x100000);

            var Images = new NyaFsDLinkPlugin().GetImages(new ImageData(Data));
            Assert.Equal(new[] { "kernel", "rootfs" }, Images.Select(I => I.Name).ToArray());
            Assert.Equal(0x27, Images[0].Content[0]);
            Assert.Equal("hsqs", Encoding.ASCII.GetString(Images[1].Content, 0, 4));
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
    }
}
