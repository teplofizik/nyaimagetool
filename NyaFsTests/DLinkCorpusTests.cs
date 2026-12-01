using System;
using System.IO;
using NyaFs.ImageFormat;
using NyaFsDLink;
using Xunit;

namespace NyaFsTests
{
    public class DLinkCorpusTests
    {
        private static string Corpus(string Rel)
        {
            var Path = TestCorpus.Resolve(Rel);
            return File.Exists(Path) ? Path : null;
        }

        private static DLinkFirmware Open(string Rel)
        {
            var Path = Corpus(Rel);
            return (Path == null) ? null : DLinkFirmware.TryParse(File.ReadAllBytes(Path));
        }

        [Fact]
        public void DLink_Wrgg_Dir300A1()
        {
            var Firmware = Open("router-quirks/dlink-dir300a1-wrgg/dir300a1.bin");
            if (Firmware == null) return;

            Assert.Equal(DLinkVariant.Wrgg, Firmware.Variant);
            Assert.StartsWith("wrgg19", Firmware.WrggSignature);
            Assert.True(Firmware.HasRootFs);
            Assert.Equal(0x80080, Firmware.RootFsOffset);
            Assert.Equal(0x1BC26C, Firmware.RootFsSize);
            Assert.False(Firmware.Signed);

            var Images = new NyaFsDLinkPlugin().GetImages(new ImageData(File.ReadAllBytes(Corpus(
                "router-quirks/dlink-dir300a1-wrgg/dir300a1.bin"))));
            Assert.Single(Images);
            Assert.Equal("rootfs", Images[0].Name);
            Assert.Equal("sqsh", System.Text.Encoding.ASCII.GetString(Images[0].Content, 0, 4));
        }

        [Fact]
        public void DLink_Hdr0_Dir620C1()
        {
            var Firmware = Open("router-quirks/dlink-dir620c1-hdr0/dir620c1.bin");
            if (Firmware == null) return;

            Assert.Equal(DLinkVariant.Hdr0, Firmware.Variant);
            Assert.False(Firmware.HasRootFs);
            Assert.True(Firmware.Signed);
            Assert.Equal(0x6FE000u, Firmware.HdrLength);
        }

        [Fact]
        public void DLink_Cr6b_Dir842E()
        {
            var Firmware = Open("router-quirks/dlink-dir842e-cr6b/dir842e.bin");
            if (Firmware == null) return;

            Assert.Equal(DLinkVariant.Cr6b, Firmware.Variant);
            Assert.True(Firmware.HasRootFs);
            Assert.Equal(0x240000, Firmware.RootFsOffset);
            Assert.Equal(0x3F4152, Firmware.RootFsSize);
            Assert.Equal(131072, Firmware.RootFsBlockSize);
            Assert.Equal(4, Firmware.RootFsCompression);
            Assert.True(Firmware.Signed);
        }

        [Fact]
        public void DLink_Wrgn_Dir685()
        {
            const string Rel = "router-quirks/dlink-dir685-wrgn/dir685.bin";
            var Firmware = Open(Rel);
            if (Firmware == null) return;

            Assert.Equal(DLinkVariant.Wrgn, Firmware.Variant);
            Assert.StartsWith("wrgns01_dlwbr_dir685", Firmware.WrgnSignature);
            Assert.True(Firmware.HasRootFs);
            Assert.Equal(0x1400C0, Firmware.RootFsOffset);
            Assert.Equal(0xAE5092, Firmware.RootFsSize);
            Assert.False(Firmware.Signed);

            var Raw = File.ReadAllBytes(Corpus(Rel));
            var Images = new NyaFsDLinkPlugin().GetImages(new ImageData(Raw));
            Assert.Single(Images);
            Assert.Equal("rootfs", Images[0].Name);
            Assert.Equal("hsqs", System.Text.Encoding.ASCII.GetString(Images[0].Content, 0, 4));
        }

        [Fact]
        public void DLink_UImage_Dir878()
        {
            var Firmware = Open("router-quirks/dlink-dir878-uimage/dir878.bin");
            if (Firmware == null) return;

            Assert.Equal(DLinkVariant.UImage, Firmware.Variant);
            Assert.Equal("DIR_878_MT7621AT", Firmware.UImageName);
            Assert.True(Firmware.HasRootFs);
            Assert.Equal(0x1B0000, Firmware.RootFsOffset);
            Assert.Equal(0x79039C, Firmware.RootFsSize);
            Assert.Equal(524288, Firmware.RootFsBlockSize);
            Assert.Equal(4, Firmware.RootFsCompression);
            Assert.True(Firmware.Signed);
            Assert.Equal("2.39.0", Firmware.RuVersion);
        }
    }
}
