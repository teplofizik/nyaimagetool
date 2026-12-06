using System;
using System.IO;
using System.Text;
using NyaFs.ImageFormat;
using NyaFsAncientFs;
using Xunit;

namespace NyaFsTests
{
    public class Rt11Tests
    {
        private static string FixturePath =>
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "rt11", "rt11-256k.dsk");

        private static byte[] Fixture() => File.ReadAllBytes(FixturePath);

        [Fact]
        public void Parses_Fixture()
        {
            var Reader = new Rt11Reader(Fixture());

            Assert.True(Reader.IsComplete);
            Assert.Equal(262144, Reader.VolumeBytes);
            Assert.Equal(4, Reader.ReadDir("/").Length);

            Assert.Equal("Hello RT-11!\n", Encoding.ASCII.GetString(Reader.Read("HELLO.TXT")).TrimEnd('\0'));
            Assert.Equal("second segment\n", Encoding.ASCII.GetString(Reader.Read("SEG2.TXT")).TrimEnd('\0'));

            var Data = Reader.Read("DATA.BIN");
            Assert.NotNull(Data);
            Assert.Equal(1024, Data.Length);
            for (var I = 0; I < 1024; I++)
                Assert.Equal((byte)(I & 0xFF), Data[I]);

            var Root = Reader.ReadDir("/");
            Assert.Contains(Root, E => E.Path == "HELLO.TXT" && E.Mode == 0x1A4u);
            Assert.Contains(Root, E => E.Path == "RO.TXT" && E.Mode == 0x124u);
            Assert.Null(Reader.Read("missing"));
            Assert.Empty(Reader.ReadDir("sub"));
        }

        [Fact]
        public void Decodes_Radix50_Names()
        {
            var Reader = new Rt11Reader(Fixture());
            var Names = Array.ConvertAll(Reader.ReadDir("/"), E => E.Path);
            Assert.Contains("HELLO.TXT", Names);
            Assert.Contains("DATA.BIN", Names);
            Assert.Contains("RO.TXT", Names);
            Assert.Contains("SEG2.TXT", Names);
        }

        [Fact]
        public void Rejects_Non_Rt11_Images()
        {
            Assert.False(Rt11Reader.IsRt11(null));
            Assert.False(Rt11Reader.IsRt11(new byte[262144]));
            Assert.False(Rt11Reader.IsRt11(new byte[100]));

            var Data = Fixture();
            Data[6 * 512] = 0xFF;
            Data[6 * 512 + 1] = 0xFF;
            Assert.False(Rt11Reader.IsRt11(Data));
        }

        [Fact]
        public void Plugin_Detects_Fixture()
        {
            var Plugin = new Rt11FilesystemPlugin();
            var Data = Fixture();

            Assert.True(Plugin.DetectFilesystem(new ImageData(Data, "rt11.dsk")));
            Assert.False(Plugin.DetectFilesystem(new ImageData(new byte[262144], "bad.dsk")));
            Assert.NotNull(Plugin.GetFilesystemReader(Data));
        }

        [Fact]
        public void Reads_Real_Rt11_Image_When_Corpus_Is_Present()
        {
            var Images = Environment.GetEnvironmentVariable("NYAIMAGETOOL_IMAGES");
            if (string.IsNullOrEmpty(Images))
                return;

            var Path = System.IO.Path.Combine(Images, "public", "ancient", "rt11v53.dsk");
            if (!File.Exists(Path))
                return;

            var Reader = new Rt11Reader(File.ReadAllBytes(Path));
            Assert.True(Reader.IsComplete);
            var Names = Array.ConvertAll(Reader.ReadDir("/"), E => E.Path);
            Assert.Contains("SWAP.SYS", Names);
            Assert.Contains("RT11FB.SYS", Names);
            Assert.Contains("V5NOTE.TXT", Names);
            Assert.True(Names.Length >= 200);
        }
    }
}
