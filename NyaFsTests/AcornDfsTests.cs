using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFsAncientFs;
using System;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class AcornDfsTests
    {
        private static byte[] Fixture(string Name)
        {
            var Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "dfs", Name);
            return File.Exists(Path) ? File.ReadAllBytes(Path) : null;
        }

        private static byte[] Pattern(int Length) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * 7) & 0xFF)).ToArray();

        [Fact]
        public void AcornDfs_ReadsSsdFixture()
        {
            var Data = Fixture("dfs-test.ssd");
            if (Data == null)
                return;

            Assert.True(AcornDfsReader.IsAcornDfs(Data, "dfs-test.ssd"));
            var Reader = new AcornDfsReader(Data, "dfs-test.ssd");

            var Root = Reader.ReadDir("/");
            Assert.Equal(2, Root.Length);
            Assert.All(Root, E => Assert.Equal(FilesystemItemType.Directory, E.NodeType));

            Assert.Equal("HELLO FROM ACORN DFS\n",
                Encoding.ASCII.GetString(Reader.Read("/$/HELLO")));

            var DataEntry = Reader.ReadDir("/$").First(E => E.Path == "$/DATA");
            Assert.Equal(0x124u, DataEntry.Mode);
            Assert.Equal((uint)3000, DataEntry.Size);
            Assert.Equal(Pattern(3000), Reader.Read("/$/DATA"));

            Assert.Equal(12, Reader.Read("/$/!BOOT").Length);
            Assert.Equal(108, Reader.Read("/A/NOTES").Length);
            Assert.Equal(0, Reader.Read("/A/EMPTY").Length);
        }

        [Fact]
        public void AcornDfs_ReadsDsdFixture()
        {
            var Data = Fixture("dfs-test.dsd");
            if (Data == null)
                return;

            Assert.True(AcornDfsReader.IsAcornDfs(Data, "dfs-test.dsd"));
            var Reader = new AcornDfsReader(Data, "dfs-test.dsd");

            Assert.Equal("SIDE ZERO\n", Encoding.ASCII.GetString(Reader.Read("/side0/$/ZERO")));
            Assert.Equal("SIDE ONE\n", Encoding.ASCII.GetString(Reader.Read("/side1/$/ONE")));
            Assert.Single(Reader.ReadDir("/side0/$"));
            Assert.Single(Reader.ReadDir("/side1/$"));
        }

        [Fact]
        public void AcornDfs_ReadsRealImagesWhenCorpusIsPresent()
        {
            var Images = Environment.GetEnvironmentVariable("NYAIMAGETOOL_IMAGES");
            if (string.IsNullOrEmpty(Images))
                return;

            var SsdPath = System.IO.Path.Combine(Images, "public", "ancient", "bbc-dfs-plague.ssd");
            if (File.Exists(SsdPath))
            {
                var Reader = new AcornDfsReader(File.ReadAllBytes(SsdPath), SsdPath);
                var Entries = Reader.ReadDir("/$");
                Assert.Equal(15, Entries.Length);
                Assert.Equal(218u, Entries.First(E => E.Path == "$/BUILD").Size);
                Assert.Equal(65536u, Entries.First(E => E.Path == "$/DATA").Size);
                Assert.All(Entries, E => Assert.Equal(0x124u, E.Mode));
            }

            var DsdPath = System.IO.Path.Combine(Images, "public", "ancient", "bbc-dfs-speech.dsd");
            if (File.Exists(DsdPath))
            {
                var Reader = new AcornDfsReader(File.ReadAllBytes(DsdPath), DsdPath);
                Assert.Equal(25, Reader.ReadDir("/side0/$").Length);
                Assert.Equal(9, Reader.ReadDir("/side1/$").Length);
                Assert.Equal(9462u, Reader.ReadDir("/side0/$").First(E => E.Path == "side0/$/PONTOON").Size);
                Assert.Equal(16384u, Reader.ReadDir("/side1/$").First(E => E.Path == "side1/$/SPEECHB").Size);
            }
        }

        [Fact]
        public void AcornDfs_WriterRoundTrip()
        {
            var Data = Fixture("dfs-test.ssd");
            if (Data == null)
                return;

            var Plugin = new AcornDfsFilesystemPlugin();
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Plugin.GetFilesystemReader(Data).ReadToFs(Fs);

            var Writer = Plugin.GetFilesystemWriter(Fs);
            Writer.WriteFs(Fs);
            var Image = Writer.RawStream;

            Assert.Equal(204800, Image.Length);
            var Reader = new AcornDfsReader(Image);
            Assert.Equal(3, Reader.ReadDir("/$").Length);
            Assert.Equal(2, Reader.ReadDir("/A").Length);
            Assert.Equal("HELLO FROM ACORN DFS\n",
                Encoding.ASCII.GetString(Reader.Read("/$/HELLO")));
            Assert.Equal(Pattern(3000), Reader.Read("/$/DATA"));
            Assert.Equal(0x124u, Reader.ReadDir("/$").First(E => E.Path == "$/DATA").Mode);
            Assert.Equal(0, Reader.Read("/A/EMPTY").Length);
        }

        [Fact]
        public void AcornDfs_WriterHonoursTitleAndTracks()
        {
            var Data = Fixture("dfs-test.ssd");
            if (Data == null)
                return;

            var Plugin = new AcornDfsFilesystemPlugin();
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Plugin.GetFilesystemReader(Data).ReadToFs(Fs);
            Fs.FsSize = 40 * 10 * 256;
            Fs.SetFilesystemOption("dfs", "title", "MYDISC");

            var Writer = Plugin.GetFilesystemWriter(Fs);
            Writer.WriteFs(Fs);
            var Image = Writer.RawStream;

            Assert.Equal(102400, Image.Length);
            Assert.Equal("MYDISC", Encoding.ASCII.GetString(Image, 0, 6));
            Assert.Equal(40 * 10, Image[256 + 7] | ((Image[256 + 6] & 3) << 8));
            Assert.Equal("HELLO FROM ACORN DFS\n",
                Encoding.ASCII.GetString(new AcornDfsReader(Image).Read("/$/HELLO")));
        }

        [Fact]
        public void AcornDfs_PluginDetectsAndLoads()
        {
            var Data = Fixture("dfs-test.ssd");
            if (Data == null)
                return;

            var Plugin = new AcornDfsFilesystemPlugin();
            Assert.True(Plugin.DetectFilesystem(new NyaFs.ImageFormat.ImageData(Data)));

            var Reader = Plugin.GetFilesystemReader(Data);
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Reader.ReadToFs(Fs);

            var DataItem = Fs.Fs.Root.Items
                .OfType<NyaFs.Filesystem.Universal.Items.Dir>()
                .First(D => D.ShortFilename == "$")
                .Items.First(I => I.ShortFilename == "DATA");
            Assert.Equal(0x124u, DataItem.Mode);
        }
    }
}
