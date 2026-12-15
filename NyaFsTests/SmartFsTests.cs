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
    public class SmartFsTests
    {
        private static string FixturePath =>
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "smartfs", "smartfs.bin");

        private static byte[] Fixture() => File.ReadAllBytes(FixturePath);

        [Fact]
        public void Parses_Generated_Smartfs()
        {
            var Image = SmartFsImage.TryParse(Fixture());

            Assert.NotNull(Image);
            Assert.Equal(1024, Image.SectorSize);
            Assert.Equal(1024, Image.SectorCount);
            Assert.Equal(16, Image.MaxNameLength);
            Assert.True(Image.Complete);
            Assert.Equal(6, Image.Entries.Length);

            Assert.Contains(Image.Entries, E => E.Path == "sub" && E.IsDirectory);
            Assert.Contains(Image.Entries, E => E.Path == "config.bin" && !E.IsDirectory);
            Assert.Contains(Image.Entries, E => E.Path == "empty.txt" && !E.IsDirectory);
            Assert.Contains(Image.Entries, E => E.Path == "hello.txt" && !E.IsDirectory);
            Assert.Contains(Image.Entries, E => E.Path == "sub/data.bin" && !E.IsDirectory);
            Assert.Contains(Image.Entries, E => E.Path == "sub/notes.txt" && !E.IsDirectory);

            var Hello = Array.Find(Image.Entries, E => E.Path == "hello.txt");
            Assert.Equal("Hello SMARTFS!", Encoding.ASCII.GetString(Hello.Content));

            var Empty = Array.Find(Image.Entries, E => E.Path == "empty.txt");
            Assert.Empty(Empty.Content);

            var Config = Array.Find(Image.Entries, E => E.Path == "config.bin");
            Assert.Equal(100, Config.Content.Length);
            for (var I = 0; I < Config.Content.Length; I++)
                Assert.Equal((byte)I, Config.Content[I]);

            var Data = Array.Find(Image.Entries, E => E.Path == "sub/data.bin");
            Assert.Equal(3000, Data.Content.Length);
            for (var I = 0; I < Data.Content.Length; I++)
                Assert.Equal((byte)((I * 11 + 5) & 0xFF), Data.Content[I]);

            var Notes = Array.Find(Image.Entries, E => E.Path == "sub/notes.txt");
            Assert.Equal("SMARTFS nested file\r\n", Encoding.ASCII.GetString(Notes.Content));
        }

        [Fact]
        public void Reader_Exposes_Directories()
        {
            var Reader = new SmartFsReader(Fixture());

            Assert.True(Reader.IsComplete);
            Assert.Equal(1024 * 1024, Reader.TotalSize);
            Assert.Equal("Hello SMARTFS!", Encoding.ASCII.GetString(Reader.Read("hello.txt")));
            Assert.Null(Reader.Read("nope"));

            var Root = Reader.ReadDir("/");
            Assert.Equal(4, Root.Length);
            Assert.Contains(Root, E => E.Path == "sub" && E.NodeType == NyaFs.Filesystem.Universal.Types.FilesystemItemType.Directory);
            Assert.Contains(Root, E => E.Path == "hello.txt");

            var Sub = Reader.ReadDir("sub");
            Assert.Equal(2, Sub.Length);
            Assert.Contains(Sub, E => E.Path == "sub/data.bin");
            Assert.Contains(Sub, E => E.Path == "sub/notes.txt");
        }

        [Fact]
        public void Plugin_Detects_Image()
        {
            var Plugin = new SmartFsFilesystemPlugin();
            var Data = Fixture();

            Assert.True(Plugin.DetectFilesystem(new ImageData(Data, "smartfs.bin")));
            Assert.False(Plugin.DetectFilesystem(new ImageData(new byte[1024], "bad.bin")));
            Assert.NotNull(Plugin.GetFilesystemReader(Data));
        }

        [Fact]
        public void Stores_And_Reloads_Image()
        {
            var Temp = Path.Combine(Path.GetTempPath(), "nyafs-smartfs-" + Guid.NewGuid().ToString("N") + ".bin");
            var Out = Path.Combine(Path.GetTempPath(), "nyafs-smartfs-out-" + Guid.NewGuid().ToString("N") + ".bin");
            File.WriteAllBytes(Temp, Fixture());

            try
            {
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new SmartFsFilesystemPlugin());

                Proc.Process(Parser.ParseScript("t", new[] { "load \"" + Temp + "\"" }));
                var Fs = Proc.GetFs();
                Assert.NotNull(Fs);
                Assert.True(Fs.Loaded);
                Assert.Equal("smartfs", Fs.FilesystemFormat);

                var Result = new Store().Get(new ScriptArgs(1, new[] { Out, "ramfs", "smartfs" })).Exec(Proc);
                Assert.Equal(ScriptStepStatus.Ok, Result.Status);

                var Built = File.ReadAllBytes(Out);
                var Image = SmartFsImage.TryParse(Built);
                Assert.NotNull(Image);
                Assert.True(Image.Complete);
                Assert.Equal(6, Image.Entries.Length);
                Assert.Equal(1024, Image.SectorSize);
                Assert.Equal(16, Image.MaxNameLength);

                var Reader = new SmartFsReader(Built);
                Assert.Equal("Hello SMARTFS!", Encoding.ASCII.GetString(Reader.Read("hello.txt")));
                Assert.Empty(Reader.Read("empty.txt"));
                Assert.Equal(3000, Reader.Read("sub/data.bin").Length);
                Assert.Equal((byte)((100 * 11 + 5) & 0xFF), Reader.Read("sub/data.bin")[100]);
                Assert.Equal("SMARTFS nested file\r\n", Encoding.ASCII.GetString(Reader.Read("sub/notes.txt")));
            }
            finally
            {
                if (File.Exists(Temp)) File.Delete(Temp);
                if (File.Exists(Out)) File.Delete(Out);
            }
        }
    }
}
