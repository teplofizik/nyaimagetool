using NyaFs.ImageFormat;
using NyaFsMcuFs;
using System;
using System.IO;
using Xunit;

namespace NyaFsTests
{
    public class StfsTests
    {
        private static string FixturePath =>
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "stfs", "stfs-sample.bin");

        private static byte[] Fixture() => File.ReadAllBytes(FixturePath);

        [Fact]
        public void Parses_Generated_Image()
        {
            var Image = StfsImage.TryParse(Fixture());

            Assert.NotNull(Image);
            Assert.Equal(128 * 1024, Image.SectorSize);
            Assert.Equal(8, Image.SectorCount);
            Assert.NotEqual(0u, Image.BaseAddress);
            Assert.Equal(3, Image.UsedSectors);
            Assert.Equal(0, Image.ReservedSectors);
            Assert.Equal(4, Image.DeletedChunks);
            Assert.True(Image.Complete);
            Assert.Equal(4, Image.Files.Length);

            Assert.Equal("big.bin", Image.Files[0].Name);
            Assert.Equal("empty.bin", Image.Files[1].Name);
            Assert.Equal("hello.txt", Image.Files[2].Name);
            Assert.Equal("small.txt", Image.Files[3].Name);

            Assert.Equal(300000, Image.Files[0].Content.Length);
            for (var I = 0; I < Image.Files[0].Content.Length; I++)
                Assert.Equal((byte)((I * 7 + 3) & 0xFF), Image.Files[0].Content[I]);

            Assert.Empty(Image.Files[1].Content);
            Assert.Equal("Hello STfs!\n", System.Text.Encoding.ASCII.GetString(Image.Files[2].Content));
            Assert.Equal("abcdefghij", System.Text.Encoding.ASCII.GetString(Image.Files[3].Content));
            Assert.Equal(1u, Image.Files[3].Version);

            // config.bin was deleted; the old small.txt (version 0) is also gone.
            Assert.DoesNotContain(Image.Files, F => F.Name == "config.bin");
            Assert.DoesNotContain(Image.Files, F => F.Name == "small.txt~2");
        }

        [Fact]
        public void Reader_Exposes_Flat_Files()
        {
            var Reader = new StfsReader(Fixture());

            Assert.True(Reader.IsComplete);
            Assert.Equal(1024 * 1024, Reader.TotalSize);

            Assert.Equal("Hello STfs!\n", System.Text.Encoding.ASCII.GetString(Reader.Read("hello.txt")));
            Assert.Empty(Reader.Read("empty.bin"));
            Assert.Null(Reader.Read("config.bin"));
            Assert.Null(Reader.Read("nope"));

            var Root = Reader.ReadDir("/");
            Assert.Equal(4, Root.Length);
            Assert.Equal("big.bin", Root[0].Path);
            Assert.Equal(300000u, Root[0].Size);
            Assert.Empty(Reader.ReadDir("/sub"));
        }

        [Fact]
        public void Plugin_Detects_Image()
        {
            var Plugin = new StfsFilesystemPlugin();
            var Data = Fixture();

            Assert.True(Plugin.DetectFilesystem(new ImageData(Data, "stfs.bin")));
            Assert.False(Plugin.DetectFilesystem(new ImageData(new byte[128 * 1024], "zero.bin")));

            var Reader = Plugin.GetFilesystemReader(Data);
            Assert.NotNull(Reader);
        }

        [Fact]
        public void Rejects_Non_Stfs_Data()
        {
            Assert.Null(StfsImage.TryParse(new byte[128 * 1024]));
            Assert.Null(StfsImage.TryParse(new byte[4]));

            var Blank = new byte[128 * 1024];
            for (var I = 0; I < Blank.Length; I++)
                Blank[I] = 0xFF;
            Assert.Null(StfsImage.TryParse(Blank));
        }
    }
}
