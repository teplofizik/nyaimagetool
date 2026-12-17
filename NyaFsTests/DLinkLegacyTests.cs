using System;
using System.IO;
using System.Linq;
using System.Text;
using NyaFs.ImageFormat;
using NyaFsDLink;
using Xunit;

namespace NyaFsTests
{
    public class DLinkLegacyTests
    {
        [Fact]
        public void Parses_Synthetic_Ubicom_Fa32()
        {
            var Data = new byte[0x200];
            Write(new byte[] { 0xFA, 0x32, 0x00, 0x80 }, 0, Data, 0);
            WriteBe32(Data, 12, 0x12345678);
            WriteBe32(Data, 0x18, (uint)Data.Length);
            Encoding.ASCII.GetBytes("payload").CopyTo(Data, 0x80);

            var Fw = DLinkLegacyImage.TryParse(new ImageData(Data));
            Assert.NotNull(Fw);
            Assert.Equal("fa32", Fw.Variant);
            Assert.Equal(0x12345678u, Fw.Checksum);
            Assert.Equal((uint)Data.Length, Fw.ImageSize);
            Assert.Equal(0x80, Fw.PayloadOffset);
            Assert.Equal(0x180, Fw.PayloadSize);

            var Plugin = new NyaFsDLinkLegacyPlugin();
            Assert.True(Plugin.DetectImage(new ImageData(Data)));
            var Images = Plugin.GetImages(new ImageData(Data));
            Assert.Single(Images);
            Assert.Equal("payload", Images[0].Name);
            Assert.Equal(0x80, Images[0].Offset);
            Assert.Equal(0x180, Images[0].Size);

            var Bad = (byte[])Data.Clone();
            WriteBe32(Bad, 0x18, 0x100);
            Assert.Null(DLinkLegacyImage.TryParse(new ImageData(Bad)));
        }

        [Theory]
        [InlineData("D-Link_W101-test", "dlink-w")]
        [InlineData("D-Link_D101-test", "dlink-d")]
        [InlineData("D-Link_T101-test", "dlink-t")]
        [InlineData("DLA50-test", "dla50")]
        [InlineData("MfbeGmz-test", "mfbegmz")]
        [InlineData("MTS0-test", "mts0")]
        public void Parses_Synthetic_Legacy_Signatures(string Prefix, string Variant)
        {
            var Data = Encoding.ASCII.GetBytes(Prefix + new string('x', 32));
            var Fw = DLinkLegacyImage.TryParse(new ImageData(Data));
            Assert.NotNull(Fw);
            Assert.Equal(Variant, Fw.Variant);
            Assert.Equal(Data.Length, Fw.PayloadSize);
        }

        [Fact]
        public void Parses_Legacy_Binary_Signatures_And_Arj()
        {
            var Bb = new byte[64];
            Bb[0] = 0xBB; Bb[1] = 0x59; Bb[2] = 0xEF; Bb[3] = 0xF9;
            Assert.Equal("legacy-bb", DLinkLegacyImage.TryParse(new ImageData(Bb)).Variant);
            Bb[1] = 0xD9;
            Assert.Equal("legacy-bb", DLinkLegacyImage.TryParse(new ImageData(Bb)).Variant);

            var Arj = new byte[256];
            Arj[0] = 0x60; Arj[1] = 0xEA;
            Encoding.ASCII.GetBytes("NML.ARJ").CopyTo(Arj, 0x24);
            Assert.Equal("arj-nml", DLinkLegacyImage.TryParse(new ImageData(Arj)).Variant);

            var PlainArj = new byte[256];
            PlainArj[0] = 0x60; PlainArj[1] = 0xEA;
            Assert.Null(DLinkLegacyImage.TryParse(new ImageData(PlainArj)));
        }

        [Fact]
        public void Parses_Real_Legacy_Samples_If_Available()
        {
            var Dir628 = TestCorpus.Resolve("private/router-quirks/dlink-legacy-dir628/fa32.bin");
            if (File.Exists(Dir628))
            {
                var Data = File.ReadAllBytes(Dir628);
                var Fw = DLinkLegacyImage.TryParse(new ImageData(Data));
                Assert.NotNull(Fw);
                Assert.Equal("fa32", Fw.Variant);
                Assert.Equal(0x6AE1C21Fu, Fw.Checksum);
                Assert.Equal((uint)Data.Length, Fw.ImageSize);
                Assert.Equal(0x80, Fw.PayloadOffset);
                Assert.Equal(Data.Length - 0x80, Fw.PayloadSize);
            }

            var Dgl = TestCorpus.Resolve("private/router-quirks/dlink-legacy-dgl4100/fa32.bin");
            if (File.Exists(Dgl))
            {
                var Data = File.ReadAllBytes(Dgl);
                var Fw = DLinkLegacyImage.TryParse(new ImageData(Data));
                Assert.NotNull(Fw);
                Assert.Equal("fa32", Fw.Variant);
                Assert.Equal(0xE3A5E1D4u, Fw.Checksum);
                Assert.Equal((uint)Data.Length, Fw.ImageSize);
            }

            var Di704 = TestCorpus.Resolve("private/router-quirks/dlink-legacy-di704p/legacy.bin");
            if (File.Exists(Di704))
            {
                var Data = File.ReadAllBytes(Di704);
                var Fw = DLinkLegacyImage.TryParse(new ImageData(Data));
                Assert.NotNull(Fw);
                Assert.Equal("legacy-bb", Fw.Variant);
            }

            var Arj = TestCorpus.Resolve("private/router-quirks/dlink-legacy-di614p/arj.bin");
            if (File.Exists(Arj))
            {
                var Data = File.ReadAllBytes(Arj);
                var Fw = DLinkLegacyImage.TryParse(new ImageData(Data));
                Assert.NotNull(Fw);
                Assert.Equal("arj-nml", Fw.Variant);
            }
        }

        private static void Write(byte[] Source, int SourceOffset, byte[] Target, int TargetOffset)
        {
            var Length = Math.Min(Source.Length - SourceOffset, Target.Length - TargetOffset);
            Buffer.BlockCopy(Source, SourceOffset, Target, TargetOffset, Length);
        }

        private static void WriteBe32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)(Value >> 24);
            Data[Offset + 1] = (byte)(Value >> 16);
            Data[Offset + 2] = (byte)(Value >> 8);
            Data[Offset + 3] = (byte)Value;
        }
    }
}
