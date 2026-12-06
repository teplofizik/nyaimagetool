using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFs.Processor.Scripting.Commands;
using NyaFsMcuFs;
using System;
using System.IO;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class EefsTests
    {
        private static string FixturePath =>
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "eefs", "eefs-8k.bin");

        private static byte[] Fixture() => File.ReadAllBytes(FixturePath);

        [Fact]
        public void Parses_Generated_Eefs()
        {
            var Image = EefsImage.TryParse(Fixture());

            Assert.NotNull(Image);
            Assert.Equal(1u, Image.Version);
            Assert.Equal(2972u, Image.FreeOffset);
            Assert.Equal(5220u, Image.FreeSize);
            Assert.Equal(4u, Image.Count);
            Assert.Equal(4, Image.Files.Length);
            Assert.True(Image.ImageCrcOk);
            Assert.True(Image.Complete);

            var Hello = Array.Find(Image.Files, F => F.Name == "hello.txt");
            Assert.NotNull(Hello);
            Assert.Equal("Hello EEFS!", Encoding.ASCII.GetString(Hello.Content));
            Assert.Equal(0u, Hello.Attributes);

            var Config = Array.Find(Image.Files, F => F.Name == "config.bin");
            Assert.NotNull(Config);
            Assert.Equal(100, Config.Content.Length);
            Assert.Equal(1u, Config.Attributes);

            var Empty = Array.Find(Image.Files, F => F.Name == "empty.txt");
            Assert.NotNull(Empty);
            Assert.Empty(Empty.Content);

            var Big = Array.Find(Image.Files, F => F.Name == "big.bin");
            Assert.NotNull(Big);
            Assert.Equal(2000, Big.Content.Length);
            for (var I = 0; I < Big.Content.Length; I++)
                Assert.Equal((byte)((I * 13 + 7) & 0xFF), Big.Content[I]);
        }

        [Fact]
        public void Reader_Exposes_Flat_Files()
        {
            var Reader = new EefsReader(Fixture());

            Assert.True(Reader.IsComplete);
            Assert.Equal(8192, Reader.TotalSize);
            Assert.Equal("Hello EEFS!", Encoding.ASCII.GetString(Reader.Read("hello.txt")));
            Assert.Empty(Reader.Read("empty.txt"));
            Assert.Null(Reader.Read("nope"));

            var Root = Reader.ReadDir("/");
            Assert.Equal(4, Root.Length);
            Assert.Contains(Root, E => E.Path == "hello.txt");
            Assert.Contains(Root, E => E.Path == "config.bin" && E.Mode == 0x124u);
            Assert.Empty(Reader.ReadDir("sub"));
        }

        [Fact]
        public void Stores_And_Reloads_Image()
        {
            var Temp = Path.Combine(Path.GetTempPath(), "nyafs-eefs-" + Guid.NewGuid().ToString("N") + ".bin");
            var Out = Path.Combine(Path.GetTempPath(), "nyafs-eefs-out-" + Guid.NewGuid().ToString("N") + ".bin");
            File.WriteAllBytes(Temp, Fixture());

            try
            {
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new EefsFilesystemPlugin());

                Proc.Process(Parser.ParseScript("t", new[] { "load \"" + Temp + "\"" }));
                var Fs = Proc.GetFs();
                Assert.NotNull(Fs);
                Assert.True(Fs.Loaded);
                Assert.Equal("eefs", Fs.FilesystemFormat);

                var Result = new Store().Get(new ScriptArgs(1, new[] { Out, "ramfs", "eefs" })).Exec(Proc);
                Assert.Equal(ScriptStepStatus.Ok, Result.Status);

                var Built = File.ReadAllBytes(Out);
                var Image = EefsImage.TryParse(Built);
                Assert.NotNull(Image);
                Assert.True(Image.ImageCrcOk);
                Assert.True(Image.Complete);
                Assert.Equal(4, Image.Files.Length);

                foreach (var File in Image.Files)
                    Assert.True(File.CrcOk);

                var Reader = new EefsReader(Built);
                Assert.Equal("Hello EEFS!", Encoding.ASCII.GetString(Reader.Read("hello.txt")));
                Assert.Equal(100, Reader.Read("config.bin").Length);
                Assert.Empty(Reader.Read("empty.txt"));
                Assert.Equal(2000, Reader.Read("big.bin").Length);
            }
            finally
            {
                if (File.Exists(Temp)) File.Delete(Temp);
                if (File.Exists(Out)) File.Delete(Out);
            }
        }

        [Fact]
        public void Builder_Writes_Big_Endian()
        {
            var Builder = new EefsBuilder(4096, 32, true);
            Builder.File("x.bin", new byte[] { 1, 2, 3, 4, 5 }, 0, 0, 0x1A4);
            var Data = Builder.GetFilesystemImage();

            var Image = EefsImage.TryParse(Data);
            Assert.NotNull(Image);
            Assert.True(Image.BigEndian);
            Assert.True(Image.ImageCrcOk);
            Assert.Single(Image.Files);
            Assert.Equal("x.bin", Image.Files[0].Name);
            Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, Image.Files[0].Content);
            Assert.True(Image.Files[0].CrcOk);
        }

        [Fact]
        public void Plugin_Detects_Image()
        {
            var Plugin = new EefsFilesystemPlugin();
            var Data = Fixture();

            Assert.True(Plugin.DetectFilesystem(new ImageData(Data, "eefs.bin")));
            Assert.False(Plugin.DetectFilesystem(new ImageData(new byte[512], "bad.bin")));
            Assert.NotNull(Plugin.GetFilesystemReader(Data));
        }
    }
}
