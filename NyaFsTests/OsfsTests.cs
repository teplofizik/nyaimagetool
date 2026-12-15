using System;
using System.IO;
using System.Text;
using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFs.Processor.Scripting.Commands;
using NyaFsMcuFs;
using Xunit;

namespace NyaFsTests
{
    public class OsfsTests
    {
        private static string FixturePath =>
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "osfs", "osfs-1k.bin");

        private static byte[] Fixture() => File.ReadAllBytes(FixturePath);

        private static byte[] Note()
        {
            var Result = new byte[100];
            for (var I = 0; I < Result.Length; I++)
                Result[I] = (byte)I;
            return Result;
        }

        [Fact]
        public void Parses_Generated_Osfs()
        {
            var Image = OsfsImage.TryParse(Fixture());

            Assert.NotNull(Image);
            Assert.Equal(2, Image.VersionNumber);
            Assert.True(Image.Complete);
            Assert.Equal(2, Image.Files.Length);
            Assert.Equal(1, Image.DeletedFiles);

            var Hello = Array.Find(Image.Files, F => F.Name == "hello");
            Assert.NotNull(Hello);
            Assert.Equal("Hello OSFS!", Encoding.ASCII.GetString(Hello.Content));

            var Notes = Array.Find(Image.Files, F => F.Name == "note.txt");
            Assert.NotNull(Notes);
            Assert.Equal(Note(), Notes.Content);

            Assert.DoesNotContain(Image.Files, F => F.Name == "gone");
        }

        [Fact]
        public void Reader_Exposes_Live_Files()
        {
            var Reader = new OsfsReader(Fixture());

            Assert.True(Reader.IsComplete);
            Assert.Equal(1024, Reader.TotalSize);
            Assert.Equal("Hello OSFS!", Encoding.ASCII.GetString(Reader.Read("hello")));
            Assert.Equal(Note(), Reader.Read("note.txt"));
            Assert.Null(Reader.Read("gone"));

            var Root = Reader.ReadDir("/");
            Assert.Equal(2, Root.Length);
            Assert.Contains(Root, E => E.Path == "note.txt" && E.Size == 100u);
            Assert.Empty(Reader.ReadDir("sub"));
        }

        [Fact]
        public void Stores_And_Reloads_Image()
        {
            var Temp = Path.Combine(Path.GetTempPath(), "nyafs-osfs-" + Guid.NewGuid().ToString("N") + ".bin");
            var Out = Path.Combine(Path.GetTempPath(), "nyafs-osfs-out-" + Guid.NewGuid().ToString("N") + ".bin");
            File.WriteAllBytes(Temp, Fixture());

            try
            {
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new OsfsFilesystemPlugin());

                Proc.Process(Parser.ParseScript("t", new[] { "load \"" + Temp + "\"" }));
                var Fs = Proc.GetFs();
                Assert.NotNull(Fs);
                Assert.True(Fs.Loaded);
                Assert.Equal("osfs", Fs.FilesystemFormat);

                var Result = new Store().Get(new ScriptArgs(1, new[] { Out, "ramfs", "osfs" })).Exec(Proc);
                Assert.Equal(ScriptStepStatus.Ok, Result.Status);

                var Built = File.ReadAllBytes(Out);
                var Image = OsfsImage.TryParse(Built);
                Assert.NotNull(Image);
                Assert.Equal(1024, Built.Length);
                Assert.Equal(2, Image.Files.Length);
                Assert.Equal(0, Image.DeletedFiles);

                var Reader = new OsfsReader(Built);
                Assert.Equal("Hello OSFS!", Encoding.ASCII.GetString(Reader.Read("hello")));
                Assert.Equal(Note(), Reader.Read("note.txt"));
                Assert.Null(Reader.Read("gone"));
            }
            finally
            {
                if (File.Exists(Temp)) File.Delete(Temp);
                if (File.Exists(Out)) File.Delete(Out);
            }
        }

        [Fact]
        public void Builder_Writes_Linked_Headers()
        {
            var Builder = new OsfsBuilder(512);
            var A = Encoding.ASCII.GetBytes("alpha");
            var B = new byte[20];
            for (var I = 0; I < B.Length; I++)
                B[I] = (byte)(I * 5 + 1);
            Builder.File("alpha", A, 0, 0, 0x1A4);
            Builder.File("b.bin", B, 0, 0, 0x1A4);

            var Data = Builder.GetFilesystemImage();
            Assert.Equal(512, Data.Length);
            var Image = OsfsImage.TryParse(Data);
            Assert.NotNull(Image);
            Assert.True(Image.Complete);
            Assert.Equal(2, Image.Files.Length);
            Assert.Equal(A, Image.Files[0].Content);
            Assert.Equal(B, Image.Files[1].Content);
            Assert.Equal(OsfsImage.FirstHeader, Image.Files[0].HeaderOffset);
            Assert.Equal(OsfsImage.FirstHeader + 16 + A.Length, Image.Files[1].HeaderOffset);
        }

        [Fact]
        public void Builder_Writes_Empty_Dummy_Header()
        {
            var Data = new OsfsBuilder(256).GetFilesystemImage();
            var Image = OsfsImage.TryParse(Data);
            Assert.NotNull(Image);
            Assert.True(Image.Complete);
            Assert.Empty(Image.Files);
            Assert.Equal("OSFS", Encoding.ASCII.GetString(Data, 0, 4));
            Assert.Equal(2, Data[4] | (Data[5] << 8));
        }

        [Fact]
        public void Plugin_Detects_Image()
        {
            var Plugin = new OsfsFilesystemPlugin();
            var Data = Fixture();

            Assert.True(Plugin.DetectFilesystem(new ImageData(Data, "osfs.bin")));
            Assert.False(Plugin.DetectFilesystem(new ImageData(new byte[1024], "bad.bin")));
            Assert.NotNull(Plugin.GetFilesystemReader(Data));
        }
    }
}
