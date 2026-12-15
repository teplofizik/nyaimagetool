using NyaFs.ImageFormat;
using NyaFsMotorola;
using System;
using System.IO;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class MiSbfTests
    {
        [Fact]
        public void Parses_Real_A855()
        {
            var Path = TestCorpus.Resolve("private/vendor-raw/motorola-a855-recovery.sbf");
            if (!File.Exists(Path)) return;

            var Data = File.ReadAllBytes(Path);
            var Sbf = MiSbfImage.TryParse(Data);

            Assert.NotNull(Sbf);
            Assert.Equal("3.50", Sbf.Version);
            Assert.Contains("February 17", Sbf.BuildDate);
            Assert.Equal(2, Sbf.Count);
            Assert.Equal(0x340, Sbf.DataStart);
            Assert.Equal(2, Sbf.Groups.Length);
            Assert.Equal(0, Sbf.UnmatchedRecords);

            Assert.Equal(0x80500000u, Sbf.Groups[0].Address);
            Assert.Equal(0x4D000, Sbf.Groups[0].Size);
            Assert.Equal(0xC0A00000u, Sbf.Groups[1].Address);
            Assert.Equal(0x2FD023, Sbf.Groups[1].Size);

            var Android = new byte[8];
            Buffer.BlockCopy(Data, (int)Sbf.Groups[1].DataOffset, Android, 0, Android.Length);
            Assert.Equal("ANDROID!", Encoding.ASCII.GetString(Android));

            var Plugin = new NyaFsSbfPlugin();
            var Image = new ImageData(Data, "a855_recovery.sbf");
            Assert.True(Plugin.DetectImage(Image));

            var Children = Plugin.GetImages(Image);
            Assert.Equal(3, Children.Length);
            Assert.Equal("payload", Children[0].Name);
            Assert.Equal("cg0_80500000", Children[1].Name);
            Assert.Equal("cg1_c0a00000", Children[2].Name);
            Assert.Equal(0x4D000L, Children[1].Size);
            Assert.Equal(0x2FD023L, Children[2].Size);
        }

        [Fact]
        public void Parses_Real_Z8_If_Present()
        {
            var Path = TestCorpus.Resolve("private/vendor-raw/motorola-z8-espoo.sbf");
            if (!File.Exists(Path)) return;

            var Data = File.ReadAllBytes(Path);
            var Sbf = MiSbfImage.TryParse(Data);

            Assert.NotNull(Sbf);
            Assert.Equal("3.50", Sbf.Version);
            Assert.Equal(14, Sbf.Count);
            Assert.Equal(0x4C0, Sbf.DataStart);
            Assert.Equal(11, Sbf.Groups.Length);
            Assert.Equal(3, Sbf.UnmatchedRecords);

            Assert.Equal(0x80000000u, Sbf.Groups[0].Address);
            Assert.Equal(0x1A0000, Sbf.Groups[0].Size);
            Assert.Equal(0x02000000u, Sbf.Groups[1].Address);
            Assert.Equal(0x4000, Sbf.Groups[1].Size);
            Assert.Equal(0x20000000u, Sbf.Groups[2].Address);
            Assert.Equal(0x110000, Sbf.Groups[2].Size);
            Assert.Equal(0x30000000u, Sbf.Groups[3].Address);
            Assert.Equal(0x880000, Sbf.Groups[3].Size);

            Assert.False(Sbf.Records[4].Matched);
            Assert.False(Sbf.Records[8].Matched);
            Assert.False(Sbf.Records[9].Matched);
            Assert.Equal(0xA1940000u, Sbf.Groups[7].Address);
            Assert.Equal(0x620000, Sbf.Groups[7].Size);

            var Plugin = new NyaFsSbfPlugin();
            Assert.True(Plugin.DetectImage(new ImageData(Data, "espoo.sbf")));
            Assert.Equal(12, Plugin.GetImages(new ImageData(Data, "espoo.sbf")).Length);
        }

        [Fact]
        public void Parses_Minimal_Header()
        {
            var Data = new byte[0x320];
            Encoding.ASCII.GetBytes(MiSbfImage.Magic).CopyTo(Data, 0);
            Encoding.ASCII.GetBytes(MiSbfImage.CsfMagic).CopyTo(Data, 0x1C0);
            Data[0x300] = 1; // count
            Data[0x304] = 0x03;
            Data[0x305] = 0x23;

            var Sbf = MiSbfImage.TryParse(Data);
            Assert.NotNull(Sbf);
            Assert.Equal(1, Sbf.Count);
            Assert.Equal(0x320, Sbf.DataStart);
            Assert.Empty(Sbf.Groups);

            var Plugin = new NyaFsSbfPlugin();
            Assert.True(Plugin.DetectImage(new ImageData(Data, "minimal.sbf")));
        }

        [Fact]
        public void Rejects_Non_Multi_Interface()
        {
            var Data = new byte[0x340];
            Encoding.ASCII.GetBytes(MiSbfImage.Magic).CopyTo(Data, 0);
            Assert.Null(MiSbfImage.TryParse(Data));

            var P2k = new byte[0x300];
            Encoding.ASCII.GetBytes("P2K Superfile").CopyTo(P2k, 0);
            Assert.Null(MiSbfImage.TryParse(P2k));
        }
    }
}
