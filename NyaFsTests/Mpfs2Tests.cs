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
    public class Mpfs2Tests
    {
        private static string FixturePath =>
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "mpfs2", "test.bin");

        private static byte[] Fixture() => File.ReadAllBytes(FixturePath);

        [Fact]
        public void Parses_Real_Mpfs2()
        {
            var Image = Mpfs2Image.TryParse(Fixture());

            Assert.NotNull(Image);
            Assert.Equal(2, Image.VersionMajor);
            Assert.Equal(1, Image.VersionMinor);
            Assert.Equal(4, Image.Count);
            Assert.Equal(4, Image.Files.Length);
            Assert.True(Image.Complete);

            Assert.Equal("index.html", Image.Files[0].Name);
            Assert.Equal(205, Image.Files[0].Content.Length);
            Assert.Contains("~dynamic~", Encoding.ASCII.GetString(Image.Files[0].Content));
            Assert.Equal(Mpfs2Image.FlagHasIndex, Image.Files[0].Flags);

            Assert.Equal("index.html-index", Image.Files[1].Name);
            Assert.True(Image.Files[1].IsIndex);
            Assert.Equal(8, Image.Files[1].Content.Length);

            Assert.Equal("data", Image.Files[2].Name);
            Assert.Equal("blahblah", Encoding.ASCII.GetString(Image.Files[2].Content));

            Assert.Equal("protect/tree.txt", Image.Files[3].Name);
            Assert.Equal(413, Image.Files[3].Content.Length);
            Assert.Contains("HTTPPrint.h", Encoding.UTF8.GetString(Image.Files[3].Content));
        }

        [Fact]
        public void Reader_Exposes_Directories()
        {
            var Reader = new Mpfs2Reader(Fixture());

            Assert.True(Reader.IsComplete);
            Assert.Equal(585, Reader.TotalSize);
            Assert.Equal("blahblah", Encoding.ASCII.GetString(Reader.Read("data")));
            Assert.Null(Reader.Read("nope"));

            var Root = Reader.ReadDir("/");
            Assert.Equal(4, Root.Length);
            Assert.Contains(Root, E => E.Path == "index.html" && E.NodeType == NyaFs.Filesystem.Universal.Types.FilesystemItemType.File);
            Assert.Contains(Root, E => E.Path == "index.html-index");
            Assert.Contains(Root, E => E.Path == "protect" && E.NodeType == NyaFs.Filesystem.Universal.Types.FilesystemItemType.Directory);
            Assert.Contains(Root, E => E.Path == "data");

            var Protect = Reader.ReadDir("protect");
            Assert.Single(Protect);
            Assert.Equal("protect/tree.txt", Protect[0].Path);
            Assert.Equal(413u, Protect[0].Size);
        }

        [Fact]
        public void Plugin_Detects_Image()
        {
            var Plugin = new Mpfs2FilesystemPlugin();
            var Data = Fixture();

            Assert.True(Plugin.DetectFilesystem(new ImageData(Data, "mpfs2.bin")));
            Assert.False(Plugin.DetectFilesystem(new ImageData(new byte[32], "bad.bin")));
            Assert.NotNull(Plugin.GetFilesystemReader(Data));
        }

        [Fact]
        public void Stores_And_Reloads_Image()
        {
            var Temp = Path.Combine(Path.GetTempPath(), "nyafs-mpfs2-" + Guid.NewGuid().ToString("N") + ".bin");
            var Out = Path.Combine(Path.GetTempPath(), "nyafs-mpfs2-out-" + Guid.NewGuid().ToString("N") + ".bin");
            File.WriteAllBytes(Temp, Fixture());

            try
            {
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new Mpfs2FilesystemPlugin());

                Proc.Process(Parser.ParseScript("t", new[] { "load \"" + Temp + "\"" }));
                var Fs = Proc.GetFs();
                Assert.NotNull(Fs);
                Assert.True(Fs.Loaded);
                Assert.Equal("mpfs2", Fs.FilesystemFormat);

                var Result = new Store().Get(new ScriptArgs(1, new[] { Out, "ramfs", "mpfs2" })).Exec(Proc);
                Assert.Equal(ScriptStepStatus.Ok, Result.Status);

                var Built = File.ReadAllBytes(Out);
                var Image = Mpfs2Image.TryParse(Built);
                Assert.NotNull(Image);
                Assert.Equal(4, Image.Files.Length);

                var Reader = new Mpfs2Reader(Built);
                Assert.Equal("blahblah", Encoding.ASCII.GetString(Reader.Read("data")));
                Assert.Equal(413, Reader.Read("protect/tree.txt").Length);
                Assert.Contains("~dynamic~", Encoding.ASCII.GetString(Reader.Read("index.html")));
                Assert.Equal(8, Reader.Read("index.html-index").Length);
            }
            finally
            {
                if (File.Exists(Temp)) File.Delete(Temp);
                if (File.Exists(Out)) File.Delete(Out);
            }
        }
    }
}
