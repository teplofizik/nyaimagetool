using NyaFs.Filesystem.Fat;
using NyaFs.ImageFormat;
using NyaFsSonyEricsson;
using System;
using System.IO;
using System.Linq;
using Xunit;

namespace NyaFsTests
{
    public class SemcfsTests
    {
        private static byte[] LoadK800(out byte[] Fbn)
        {
            var Path = TestCorpus.Resolve("private/vendor-raw/se-k800-fs.fbn");
            if (!File.Exists(Path))
            {
                Fbn = null;
                return null;
            }

            Fbn = File.ReadAllBytes(Path);
            var Babe = BabeImage.TryParse(Fbn);
            Assert.NotNull(Babe);
            return Babe.TryBuildSemcfsSegment();
        }

        [Fact]
        public void Parses_Real_K800()
        {
            var Segment = LoadK800(out _);
            if (Segment == null) return;

            var Fs = SemcfsImage.TryParse(Segment);
            Assert.NotNull(Fs);
            Assert.Equal(0x001A, Fs.Version);
            Assert.Equal(2, Fs.Segments.Length);
            Assert.Equal(5, Fs.MapCount);
            Assert.Equal(96_833_536L, Fs.LogicalSize);
            Assert.Equal(23_640L, Fs.MaxLogicalBlock);

            Assert.Equal(5, Fs.Partitions.Length);
            Assert.Equal(0x2E00L, Fs.Partitions[0].BootOffset);
            Assert.Equal("FAT16", Fs.Partitions[0].Type);
            Assert.Equal(89_997_824L, Fs.Partitions[0].Size);
            Assert.Equal("FAT12", Fs.Partitions[1].Type);
            Assert.Equal("FAT16", Fs.Partitions[4].Type);
        }

        [Fact]
        public void RootFat_Is_Readable()
        {
            var Segment = LoadK800(out _);
            if (Segment == null) return;

            var Fs = SemcfsImage.TryParse(Segment);
            Assert.NotNull(Fs);

            var Part = Fs.Partitions[0];
            var Root = new byte[Part.Size];
            Buffer.BlockCopy(Fs.Logical, (int)Part.BootOffset, Root, 0, (int)Part.Size);

            var Fat = new FatFsReader(Root);
            Assert.Equal("FAT16", Fat.FatTypeName);

            var Entries = Fat.ReadDir("/");
            Assert.Contains(Entries, E => E.ShortName == "TPA" && E.NodeType == NyaFs.Filesystem.Universal.Types.FilesystemItemType.Directory);
            Assert.Contains(Entries, E => E.ShortName == "IFS" && E.NodeType == NyaFs.Filesystem.Universal.Types.FilesystemItemType.Directory);
            Assert.Contains(Entries, E => E.ShortName == "SYSTEM" && E.NodeType == NyaFs.Filesystem.Universal.Types.FilesystemItemType.Directory);
        }

        [Fact]
        public void Plugin_Exposes_Partitions()
        {
            var Segment = LoadK800(out _);
            if (Segment == null) return;

            var Plugin = new NyaFsSemcfsPlugin();
            Assert.True(Plugin.DetectImage(new ImageData(Segment)));

            var Children = Plugin.GetImages(new ImageData(Segment));
            Assert.Equal(5, Children.Length);
            Assert.Equal("partition1", Children[0].Name);
            Assert.Equal(ImageKind.Filesystem, Children[0].Kind);
            Assert.True(Children[0].Primary);
            Assert.Equal(0x2E00L, Children[0].Offset);
            Assert.Equal(89_997_824L, Children[0].Size);
            Assert.False(Children[1].Primary);
        }

        [Fact]
        public void Plugin_Default_Reads_Root()
        {
            var Segment = LoadK800(out _);
            if (Segment == null) return;

            var Plugin = new NyaFsSemcfsPlugin();
            var Reader = Plugin.GetFilesystemReader(Segment);
            Assert.NotNull(Reader);

            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Reader.ReadToFs(Fs);

            Assert.Contains(Fs.Fs.Root.Items, I => I.Filename == "TPA");
            Assert.Contains(Fs.Fs.Root.Items, I => I.Filename == "IFS");
            Assert.Contains(Fs.Fs.Root.Items, I => I.Filename == "SYSTEM");
        }

        [Fact]
        public void Pipeline_Loads_Root()
        {
            var Path = TestCorpus.Resolve("private/vendor-raw/se-k800-fs.fbn");
            if (!File.Exists(Path)) return;

            var Parser = new NyaFs.Processor.Scripting.ScriptParser(new NyaFs.Processor.Scripting.ScriptBaseAll());
            var Proc = new NyaFs.Processor.ImageProcessor(Parser, new string[0]);
            Proc.Plugins.Load(new NyaFsBabePlugin());
            Proc.Plugins.Load(new NyaFsSemcfsPlugin());

            var Script = Parser.ParseScript("test", new[] { "load \"" + Path + "\"" });
            Assert.False(Script.HasErrors);
            Proc.Process(Script);

            var Fs = Proc.GetFs();
            Assert.NotNull(Fs);
            Assert.True(Fs.Loaded);
            Assert.Contains(Fs.Fs.Root.Items, I => I.Filename == "TPA");
            Assert.Contains(Fs.Fs.Root.Items, I => I.Filename == "IFS");
            Assert.Contains(Fs.Fs.Root.Items, I => I.Filename == "SYSTEM");
        }

        [Fact]
        public void Full_Plugin_Set_Loads_Root()
        {
            var Path = TestCorpus.Resolve("private/vendor-raw/se-k800-fs.fbn");
            if (!File.Exists(Path)) return;

            var Sig = NyaFsTests.Regression.RegressionSupport.Build(Path);
            Assert.NotNull(Sig.Fs);
            Assert.Contains(Sig.Fs, E => E.Path == "TPA");
            Assert.Contains(Sig.Fs, E => E.Path == "IFS");
            Assert.Contains(Sig.Fs, E => E.Path == "SYSTEM");
        }

        [Fact]
        public void Rejects_Broken()
        {
            var Segment = LoadK800(out _);
            if (Segment == null) return;

            var BadMagic = (byte[])Segment.Clone();
            BadMagic[0] = 0;
            Assert.Null(SemcfsImage.TryParse(BadMagic));

            var BadVersion = (byte[])Segment.Clone();
            BadVersion[2] = 0x17;
            Assert.Null(SemcfsImage.TryParse(BadVersion));

            var NoMaps = (byte[])Segment.Clone();
            for (var I = 0; I < NoMaps.Length; I += 0x1000)
            {
                if ((NoMaps[I] == 0xDF) && (NoMaps[I + 1] == 0xDA) && (NoMaps[I + 2] == 0x19))
                    NoMaps[I] = 0;
            }
            Assert.Null(SemcfsImage.TryParse(NoMaps));
        }
    }
}
