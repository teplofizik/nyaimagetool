using System;
using System.IO;
using System.Text;
using NyaFs.ImageFormat;
using NyaFsAncientFs;
using Xunit;

namespace NyaFsTests
{
    public class AndosTests
    {
        private static string FixturePath =>
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "andos", "andos-800k.img");

        private static byte[] Fixture() => File.ReadAllBytes(FixturePath);

        [Fact]
        public void Parses_Fixture()
        {
            var Reader = new AndosReader(Fixture());

            Assert.True(Reader.IsComplete);
            Assert.Equal(819200, Reader.VolumeBytes);
            Assert.Equal(4, Reader.ReadDir("/").Length);

            Assert.Equal(47104, Reader.Read("ANDOS.SYS").Length);
            Assert.Equal("Hello ANDOS!", Encoding.ASCII.GetString(Reader.Read("HELLO")));
            Assert.Equal("ANDOS text file\n", Encoding.ASCII.GetString(Reader.Read("TEXT")));

            var Data = Reader.Read("DATA");
            Assert.NotNull(Data);
            Assert.Equal(3000, Data.Length);
            for (var I = 0; I < Data.Length; I++)
                Assert.Equal((byte)((I * 7 + 3) & 0xFF), Data[I]);
        }

        [Fact]
        public void Reader_Exposes_Flat_Root()
        {
            var Reader = new AndosReader(Fixture());

            var Root = Reader.ReadDir("/");
            Assert.Equal(4, Root.Length);
            Assert.Contains(Root, E => E.Path == "ANDOS.SYS" && E.Size == 47104u);
            Assert.Contains(Root, E => E.Path == "HELLO" && E.Size == 12u);
            Assert.Contains(Root, E => E.Path == "DATA" && E.Size == 3000u);
            Assert.Contains(Root, E => E.Path == "TEXT" && E.Size == 16u);
            Assert.Null(Reader.Read("missing"));
            Assert.Empty(Reader.ReadDir("sub"));
        }

        [Fact]
        public void Builds_Subdirectory_Tree()
        {
            var Data = (byte[])Fixture().Clone();
            const int Root = (1 + 2 * 2) * 512; // reserved=1, 2 FATs, 2 sectors each

            // Turn the first free entry into subdirectory marker 1 / "SUB".
            var Marker = Root + 4 * 32;
            Array.Clear(Data, Marker, 32);
            Buffer.BlockCopy(Encoding.ASCII.GetBytes("SUB"), 0, Data, Marker, 3);
            Data[Marker + 11] = 0x10; // directory
            Data[Marker + 20] = 1;    // this subdirectory number
            Data[Marker + 21] = 0;    // parent = root

            // Move HELLO into subdirectory 1.
            Data[Root + 1 * 32 + 21] = 1;

            var Reader = new AndosReader(Data);
            Assert.True(Reader.IsComplete);
            Assert.Equal("Hello ANDOS!", Encoding.ASCII.GetString(Reader.Read("SUB/HELLO")));
            Assert.Contains(Reader.ReadDir("/"), E => E.Path == "SUB" && E.NodeType == NyaFs.Filesystem.Universal.Types.FilesystemItemType.Directory);
            Assert.Contains(Reader.ReadDir("SUB"), E => E.Path == "HELLO" && E.Size == 12u);
        }

        [Fact]
        public void Rejects_Non_Andos_Images()
        {
            Assert.False(AndosReader.IsAndos(null));
            Assert.False(AndosReader.IsAndos(new byte[819200]));
            Assert.False(AndosReader.IsAndos(new byte[100]));

            var Data = Fixture();
            Data[4] = (byte)'X';
            Assert.False(AndosReader.IsAndos(Data));
        }

        [Fact]
        public void Plugin_Detects_Fixture()
        {
            var Plugin = new AndosFilesystemPlugin();
            var Data = Fixture();

            Assert.True(Plugin.DetectFilesystem(new ImageData(Data, "disk.img")));
            Assert.False(Plugin.DetectFilesystem(new ImageData(new byte[819200], "bad.img")));
            Assert.NotNull(Plugin.GetFilesystemReader(Data));
        }

        [Fact]
        public void Reads_Real_Andos_Image_When_Corpus_Is_Present()
        {
            var Images = Environment.GetEnvironmentVariable("NYAIMAGETOOL_IMAGES");
            if (string.IsNullOrEmpty(Images))
                return;

            var Path = System.IO.Path.Combine(Images, "public", "ancient", "andos-800k.img");
            if (!File.Exists(Path))
                return;

            var Reader = new AndosReader(File.ReadAllBytes(Path));
            Assert.True(Reader.IsComplete);
            Assert.Single(Reader.ReadDir("/"));
            Assert.Equal(47104, Reader.Read("ANDOS.SYS").Length);
        }
    }
}
