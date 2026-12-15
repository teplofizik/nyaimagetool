using NyaFs.ImageFormat;
using NyaFsMotorola;
using System;
using System.IO;
using Xunit;

namespace NyaFsTests
{
    public class SbfTests
    {
        [Fact]
        public void Parses_Real_E398()
        {
            var Path = TestCorpus.Resolve("private/vendor-raw/motorola-e398.sbf");
            if (!File.Exists(Path)) return;

            var Data = File.ReadAllBytes(Path);
            var Sbf = SbfImage.TryParse(Data);
            Assert.NotNull(Sbf);
            Assert.Equal("3.00", Sbf.Version);
            Assert.Contains("December 19", Sbf.BuildDate);

            // RAMDLD, CG0+CG1, CG2, CG3, CG4, CG15, CG18
            Assert.Equal(7, Sbf.Sections.Length);
            Assert.Equal(131_064, Sbf.Sections[0].Size);
            Assert.Equal(0x03FD0000u, Sbf.Sections[0].Address);
            Assert.Equal(0x9D2158, Sbf.Sections[1].Size);
            Assert.Equal(0x10080000u, Sbf.Sections[1].Address);
            Assert.Equal(2_048, Sbf.Sections[6].Size);
            Assert.Equal(0x11FE0000u, Sbf.Sections[6].Address);

            foreach (var Section in Sbf.Sections)
                Assert.True(Section.DataOffset + Section.Size <= Data.Length);

            // The combined CG0/CG1 payload begins with the CG0 sub-header.
            var Combined = new byte[Sbf.Sections[1].Size];
            Buffer.BlockCopy(Data, (int)Sbf.Sections[1].DataOffset, Combined, 0, Combined.Length);
            Assert.Equal(new byte[] { 0x10, 0x7F, 0xFE, 0xB1 }, Combined[0..4]);

            var Plugin = new NyaFsSbfPlugin();
            Assert.True(Plugin.DetectImage(new ImageData(Data)));
            var Children = Plugin.GetImages(new ImageData(Data));
            Assert.Equal(7, Children.Length);
            Assert.Equal("ramdld", Children[0].Name);
            Assert.Equal(0x9D2158L, Children[1].Size);
        }

        [Fact]
        public void Rejects_Other_Sbf()
        {
            var Data = new byte[0x400];
            System.Text.Encoding.ASCII.GetBytes("Multi-Interface").CopyTo(Data, 0);
            Assert.Null(SbfImage.TryParse(Data));
        }
    }
}
