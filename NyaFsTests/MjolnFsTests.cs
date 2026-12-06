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
    public class MjolnFsTests
    {
        private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789 -_.";

        private static string FixturePath =>
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "mjolnfs", "mjolnfs-4k.bin");

        private static byte[] Fixture() => File.ReadAllBytes(FixturePath);

        private static byte[] Pattern(int Length, int Seed)
        {
            var Result = new byte[Length];
            for (var I = 0; I < Length; I++)
                Result[I] = (byte)Alphabet[(I * 7 + Seed) % 65];
            return Result;
        }

        [Fact]
        public void Parses_Generated_Mjolnfs()
        {
            var Image = MjolnFsImage.TryParse(Fixture());

            Assert.NotNull(Image);
            Assert.Equal(2, Image.VersionNumber);
            Assert.Equal(64, Image.PageSize);
            Assert.Equal(4, Image.FileCount);
            Assert.Equal(0, Image.Deleted);
            Assert.Equal(464, Image.BytesInUse);
            Assert.Equal(1380, Image.LastDataAddress);
            Assert.Equal(916, Image.ReservedStart);
            Assert.True(Image.Complete);
            Assert.Equal(4, Image.Files.Length);

            var Hello = Array.Find(Image.Files, F => F.Name == "hello");
            Assert.NotNull(Hello);
            Assert.Equal("Hello MjolnFS!", Encoding.ASCII.GetString(Hello.Content));

            var Note = Array.Find(Image.Files, F => F.Name == "note.txt");
            Assert.NotNull(Note);
            Assert.Equal(Pattern(100, 3), Note.Content);

            var Empty = Array.Find(Image.Files, F => F.Name == "empty");
            Assert.NotNull(Empty);
            Assert.Empty(Empty.Content);

            var Data = Array.Find(Image.Files, F => F.Name == "data.bin");
            Assert.NotNull(Data);
            Assert.Equal(Pattern(350, 11), Data.Content);
        }

        [Fact]
        public void Reader_Exposes_Flat_Files()
        {
            var Reader = new MjolnFsReader(Fixture());

            Assert.True(Reader.IsComplete);
            Assert.Equal(4096, Reader.TotalSize);
            Assert.Equal("Hello MjolnFS!", Encoding.ASCII.GetString(Reader.Read("hello")));
            Assert.Equal(100, Reader.Read("note.txt").Length);
            Assert.Empty(Reader.Read("empty"));
            Assert.Equal(350, Reader.Read("data.bin").Length);
            Assert.Null(Reader.Read("nope"));

            var Root = Reader.ReadDir("/");
            Assert.Equal(4, Root.Length);
            Assert.Contains(Root, E => E.Path == "data.bin" && E.Size == 350u);
            Assert.Empty(Reader.ReadDir("sub"));
        }

        [Fact]
        public void Stores_And_Reloads_Image()
        {
            var Temp = Path.Combine(Path.GetTempPath(), "nyafs-mjolnfs-" + Guid.NewGuid().ToString("N") + ".bin");
            var Out = Path.Combine(Path.GetTempPath(), "nyafs-mjolnfs-out-" + Guid.NewGuid().ToString("N") + ".bin");
            File.WriteAllBytes(Temp, Fixture());

            try
            {
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new MjolnFsFilesystemPlugin());

                Proc.Process(Parser.ParseScript("t", new[] { "load \"" + Temp + "\"" }));
                var Fs = Proc.GetFs();
                Assert.NotNull(Fs);
                Assert.True(Fs.Loaded);
                Assert.Equal("mjolnfs", Fs.FilesystemFormat);

                var Result = new Store().Get(new ScriptArgs(1, new[] { Out, "ramfs", "mjolnfs" })).Exec(Proc);
                Assert.Equal(ScriptStepStatus.Ok, Result.Status);

                var Built = File.ReadAllBytes(Out);
                var Image = MjolnFsImage.TryParse(Built);
                Assert.NotNull(Image);
                Assert.Equal(4096, Built.Length);
                Assert.Equal(4, Image.Files.Length);

                var Reader = new MjolnFsReader(Built);
                Assert.Equal("Hello MjolnFS!", Encoding.ASCII.GetString(Reader.Read("hello")));
                Assert.Equal(Pattern(100, 3), Reader.Read("note.txt"));
                Assert.Empty(Reader.Read("empty"));
                Assert.Equal(Pattern(350, 11), Reader.Read("data.bin"));
            }
            finally
            {
                if (File.Exists(Temp)) File.Delete(Temp);
                if (File.Exists(Out)) File.Delete(Out);
            }
        }

        [Fact]
        public void Builder_Writes_Selected_Chip_Size()
        {
            var Builder = new MjolnFsBuilder(8192);
            var Content = new byte[200];
            for (var I = 0; I < Content.Length; I++)
                Content[I] = (byte)(I * 3 + 1);
            Builder.File("x.bin", Content, 0, 0, 0x1A4);

            var Data = Builder.GetFilesystemImage();
            var Image = MjolnFsImage.TryParse(Data);
            Assert.NotNull(Image);
            Assert.Equal(8192, Data.Length);
            Assert.Equal(1816, Image.ReservedStart);
            Assert.Single(Image.Files);
            Assert.Equal("x.bin", Image.Files[0].Name);
            Assert.Equal(Content, Image.Files[0].Content);
        }

        [Fact]
        public void Builder_Rejects_Unsupported_Size()
        {
            var Builder = new MjolnFsBuilder(5000);
            Builder.File("x", new byte[] { 1 }, 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => Builder.GetFilesystemImage());
        }

        [Fact]
        public void Plugin_Detects_Image()
        {
            var Plugin = new MjolnFsFilesystemPlugin();
            var Data = Fixture();

            Assert.True(Plugin.DetectFilesystem(new ImageData(Data, "mjolnfs.bin")));
            Assert.False(Plugin.DetectFilesystem(new ImageData(new byte[1024], "bad.bin")));
            Assert.NotNull(Plugin.GetFilesystemReader(Data));
        }
    }
}
