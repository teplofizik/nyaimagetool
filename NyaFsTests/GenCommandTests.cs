using System;
using System.IO;
using System.Text;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using Xunit;
using FsFile = NyaFs.Filesystem.Universal.Items.File;
using FsSymLink = NyaFs.Filesystem.Universal.Items.SymLink;

namespace NyaFsTests
{
    /// <summary>
    /// gen.* commands from the NyaFsFiles plugin: bulk generation of filesystem items
    /// (mostly to stress writers/packers with thousands of entries).
    /// </summary>
    [Collection("PluginHost")]
    public class GenCommandTests
    {
        private static ImageProcessor ProcessorWithFs()
        {
            var Fs = new LinuxFilesystem();
            var Parser = new ScriptParser(new ScriptBaseAll());
            var Proc = new ImageProcessor(Parser, new string[0]);

            var Plugin = new NyaFsFiles.FilesPlugin();
            Proc.Plugins.Load(Plugin);
            Proc.Parser.AddGenerators(Plugin.GetGenerators());

            Proc.SetFs(Fs);
            return Proc;
        }

        private static ScriptStepResult Run(ImageProcessor Proc, string Line)
        {
            var Script = Proc.Parser.ParseScript("gen", new[] { Line });
            Assert.False(Script.HasErrors);
            Assert.Single(Script.Steps);
            return Script.Steps[0].Exec(Proc);
        }

        [Fact]
        public void Gen_Symlinks_CreatesThousandsInNestedDir()
        {
            var Proc = ProcessorWithFs();

            var Res = Run(Proc, "gen.symlinks /links/sub 5000 link{0} /bin/busybox");
            Assert.Equal(ScriptStepStatus.Ok, Res.Status);

            var Fs = Proc.GetFs();
            Assert.Equal(5000, Fs.GetDirectory("/links/sub").Items.Count);

            var Link = (FsSymLink)Fs.GetElement("/links/sub/link4999");
            Assert.Equal(FilesystemItemType.SymLink, Link.ItemType);
            Assert.Equal("/bin/busybox", Link.Target);
            Assert.Equal(0x1FFu, Link.Mode);
        }

        [Fact]
        public void Gen_Files_ReusesOneContentBuffer()
        {
            var Dir = Path.Combine(Path.GetTempPath(), "nyafs-gen-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Dir);

            try
            {
                var Src = Path.Combine(Dir, "payload.bin");
                var Data = Encoding.ASCII.GetBytes("same-content");
                System.IO.File.WriteAllBytes(Src, Data);

                var Proc = ProcessorWithFs();
                var Res = Run(Proc, $"gen.files /files 1000 f{{0:D4}}.bin {Src}");
                Assert.True(Res.Status == ScriptStepStatus.Ok, Res.Text);

                var Fs = Proc.GetFs();
                Assert.Equal(1000, Fs.GetDirectory("/files").Items.Count);

                var First = (FsFile)Fs.GetElement("/files/f0000.bin");
                var Last = (FsFile)Fs.GetElement("/files/f0999.bin");
                Assert.Equal(Data, Last.Content);
                Assert.Same(First.Content, Last.Content);
            }
            finally
            {
                Directory.Delete(Dir, true);
            }
        }

        [Fact]
        public void Gen_Dirs_And_TextFiles_AreIdempotent()
        {
            var Proc = ProcessorWithFs();

            Assert.Equal(ScriptStepStatus.Ok, Run(Proc, "gen.dirs /d 10 sub{0}").Status);
            Assert.Equal(ScriptStepStatus.Ok, Run(Proc, "gen.dirs /d 10 sub{0}").Status);
            Assert.Equal(10, Proc.GetFs().GetDirectory("/d").Items.Count);

            Assert.Equal(ScriptStepStatus.Ok, Run(Proc, "gen.textfiles /t 10 t{0}.txt \"item {0}\"").Status);
            Assert.Equal(ScriptStepStatus.Ok, Run(Proc, "gen.textfiles /t 10 t{0}.txt \"item {0}\"").Status);

            var Item = (FsFile)Proc.GetFs().GetElement("/t/t3.txt");
            Assert.Equal("item 3", Encoding.UTF8.GetString(Item.Content));
        }

        [Fact]
        public void Gen_RejectsNameFormatWithoutPlaceholder()
        {
            var Proc = ProcessorWithFs();

            var Res = Run(Proc, "gen.symlinks /l 10 link /target");

            Assert.Equal(ScriptStepStatus.Error, Res.Status);
            Assert.Contains("{0}", Res.Text);
            Assert.False(Proc.GetFs().Exists("/l"));
        }

        [Fact]
        public void Gen_RejectsZeroCount()
        {
            var Res = Run(ProcessorWithFs(), "gen.dirs /x 0 d{0}");

            Assert.Equal(ScriptStepStatus.Error, Res.Status);
            Assert.Contains("Count", Res.Text);
        }

        [Fact]
        public void Gen_RejectsExistingItemOfAnotherType()
        {
            var Proc = ProcessorWithFs();
            Proc.GetFs().Fs.Root.Items.Add(new FsFile("l0", 0, 0, 420, new byte[] { 1 }));

            var Res = Run(Proc, "gen.dirs / 1 l{0}");

            Assert.Equal(ScriptStepStatus.Error, Res.Status);
            Assert.Contains("is not dir", Res.Text);
        }

        [Fact]
        public void Gen_MarksBuildPlanFilesystemDirty()
        {
            var Proc = ProcessorWithFs();

            var Root = new NyaFs.ImageFormat.ImageBuildNode { Name = "root" };
            var FsNode = new NyaFs.ImageFormat.ImageBuildNode
            {
                Path = "rootfs",
                Kind = NyaFs.ImageFormat.ImageKind.Filesystem,
                Fs = Proc.GetFs()
            };
            Root.Children.Add(FsNode);
            Proc.GetBlob().BuildPlan = new NyaFs.ImageFormat.ImageBuildPlan(Root);

            Proc.Process(Proc.Parser.ParseScript("gen", new[] { "gen.symlinks /links 10 link{0} /target" }));

            Assert.True(FsNode.Dirty);
            Assert.True(Root.Dirty);
        }
    }
}
