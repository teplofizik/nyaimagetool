using System;
using System.IO;
using NyaFs.ImageFormat;
using NyaFsAncientFs;
using Xunit;

namespace NyaFsTests
{
    public class TrDosTests
    {
        private static string FixturePath =>
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "trdos", "e96info2.trd");

        private static byte[] Fixture() => File.ReadAllBytes(FixturePath);

        [Fact]
        public void Parses_Fixture()
        {
            var Reader = new TrDosReader(Fixture());

            Assert.True(Reader.IsComplete);
            Assert.Equal(16896, Reader.VolumeBytes);
            Assert.Equal(2, Reader.ReadDir("/").Length);

            var Program = Reader.Read("E96INFO2.B");
            Assert.NotNull(Program);
            Assert.Equal(12544, Program.Length);
            Assert.Equal(0x00, Program[0]);
            Assert.Equal(0x01, Program[1]);

            var Boot = Reader.Read("boot.B");
            Assert.NotNull(Boot);
            Assert.Equal(32, Boot.Length);
            Assert.Equal(0x00, Boot[0]);
            Assert.Equal(0x01, Boot[1]);
        }

        [Fact]
        public void Reader_Exposes_Flat_Files()
        {
            var Reader = new TrDosReader(Fixture());

            var Root = Reader.ReadDir("/");
            Assert.Equal(2, Root.Length);
            Assert.Contains(Root, E => E.Path == "E96INFO2.B" && E.Size == 12544u);
            Assert.Contains(Root, E => E.Path == "boot.B" && E.Size == 32u);
            Assert.Null(Reader.Read("missing"));
            Assert.Empty(Reader.ReadDir("sub"));
        }

        [Fact]
        public void Rejects_Non_Trdos_Images()
        {
            Assert.False(TrDosReader.IsTrDos(null));
            Assert.False(TrDosReader.IsTrDos(new byte[16896]));
            Assert.False(TrDosReader.IsTrDos(new byte[100]));

            var Data = Fixture();
            Data[0x800 + 227] = 0;
            Assert.False(TrDosReader.IsTrDos(Data));

            var Header = Fixture();
            Header[0x800] = 0x59;
            Assert.False(TrDosReader.IsTrDos(Header));
        }

        [Fact]
        public void Plugin_Detects_Fixture()
        {
            var Plugin = new TrDosFilesystemPlugin();
            var Data = Fixture();

            Assert.True(Plugin.DetectFilesystem(new ImageData(Data, "disk.trd")));
            Assert.False(Plugin.DetectFilesystem(new ImageData(new byte[16896], "bad.trd")));
            Assert.NotNull(Plugin.GetFilesystemReader(Data));
        }

        [Fact]
        public void Reads_Real_Full_Image_When_Corpus_Is_Present()
        {
            var Images = Environment.GetEnvironmentVariable("NYAIMAGETOOL_IMAGES");
            if (string.IsNullOrEmpty(Images))
                return;

            var Path = System.IO.Path.Combine(Images, "public", "ancient", "trdos-size-matters.trd");
            if (!File.Exists(Path))
                return;

            var Reader = new TrDosReader(File.ReadAllBytes(Path));
            Assert.True(Reader.IsComplete);
            Assert.Equal(8, Reader.ReadDir("/").Length);

            Assert.Equal(24064, Reader.Read("EFFECT.C").Length);
            Assert.Equal(7346, Reader.Read("PAGE0.C").Length);
            Assert.Equal(429, Reader.Read("PREVIEW.B").Length);
        }
    }
}
