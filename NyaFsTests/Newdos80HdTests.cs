using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsAncientFs;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Xunit;

namespace NyaFsTests
{
    /// <summary>
    /// NEWDOS/80 hard disks: real FreHD CD images, when present, plus a small
    /// committed fixture derived from one of them.
    /// </summary>
    public class Newdos80HdTests
    {
        private static string RealRoot
        {
            get
            {
                var Root = Environment.GetEnvironmentVariable("NYAIMAGETOOL_NEWDOS_HDV");
                if (string.IsNullOrEmpty(Root))
                    Root = TestCorpus.Sample("trs13", "newdos");
                return Root;
            }
        }

        private static byte[] Partition(string Filename, string Name, out string Hint)
        {
            var Image = ImageData.OpenFile(Path.Combine(RealRoot, Filename));
            try
            {
                var Plugin = new HdvImagePlugin();
                Assert.True(Plugin.DetectImage(Image));

                var Child = Plugin.GetImages(Image).FirstOrDefault(E => E.Name == Name);
                Assert.NotNull(Child);

                var ChildData = Child.Open();
                Assert.NotNull(ChildData);
                Hint = ChildData.SourceName;
                return ChildData.Materialize();
            }
            finally
            {
                Image.Dispose();
            }
        }

        [Fact]
        public void Newdos80Hd_ReadsHard4Head0()
        {
            if (!File.Exists(Path.Combine(RealRoot, "hard4-0.hdv")))
                return;

            var Data = Partition("hard4-0.hdv", "HARDA", out string Hint);
            Assert.True(Hint.StartsWith("newdos80:spg=18:gpl=8", StringComparison.Ordinal));
            Assert.True(Newdos80Reader.TryReadHardDisk(Data, Hint, out var Reader));

            var Expected = new Dictionary<string, (int Size, string Hash)>
            {
                ["ADIRCHK.CMD"] = (4230, "b062f087b127f34ada438bc0b21870e8e450478a91ad5f7391619075653917b2"),
                ["BASIC.CMD"] = (4608, "54fe74180ef0fcfc9182cbdc43964b0e1fa50ccc2a3933a6c372fe4f18d3df3e"),
                ["CHAINBLD.BAS"] = (4927, "bd32922cf1cabcaba6711d5d0df02766adb34d127774791fb2ca70f5ab806190"),
                ["D.CMD"] = (8166, "aa2a0d916ffdc2f29f7ed72d44001f1547f3135d6e9dd9ab5844d692badd1ba3"),
                ["DIRCHECK.CMD"] = (3840, "14a72eaea48f196aab31c85f467a90e4566071b29c4a60639c07e5174ef527e7"),
                ["DIRSORT.CMD"] = (1280, "e65b83223e4aedd0dd56db4d729a36ae7cfadbc29e59b8fee494fdb8ee535a37"),
                ["EXTPDAPP.DAT"] = (188, "6afabe8b7fdd4309f47a071f19de5d46987e4d04edb97e0fad6f3e9bdd4ac96e"),
                ["EXTPDRIV.BAS"] = (735, "8f5f6618f9f16db48045ccc69c410b4c992ee4aeec8f945fe4babea321efc5e6"),
                ["HDBACKUP.CMD"] = (11520, "281862dd66bbb3367a2002327e7b4d0e530312d6af3c9a1b1678fcb2da41fcf0"),
                ["HDFMTAPP.CMD"] = (2816, "7b9e440917ace931db34eb1f566b26ed31a2b0b50f1efff7119e95791fc3f926"),
                ["HN.CMD"] = (8166, "aa2a0d916ffdc2f29f7ed72d44001f1547f3135d6e9dd9ab5844d692badd1ba3"),
                ["HNHELP.HLP"] = (7603, "4520737d736a29c70ee5c8781e09844332763cbe018e222ba87123d8cb46b226"),
                ["LMOFFSET.CMD"] = (2560, "18cbf6b73c42b63a7ed9eb9bc988e0cef2af11a9d0e2765975e0e0b707323cce"),
                ["NWD80V2.ILF"] = (553, "c3bf1897ccd6e3ef91ea5f5d56dc6ae50657feb5609bb9e079e554eaec6d1e33"),
                ["NWD80V2.XLF"] = (566, "67a4c5da6929b11a336fde47de96760e7d6625d8da77f5446bb6e45d2c584d5c"),
                ["SUPERZAP.CMD"] = (7680, "9a1edc56de8f50a1cc123e9ca6fd854f98cfd8ef15fecfbfc1d49847ac4c291a"),
            };

            foreach (var Pair in Expected)
            {
                var Data2 = Reader.Read("/" + Pair.Key);
                Assert.NotNull(Data2);
                Assert.Equal(Pair.Value.Size, Data2.Length);
                Assert.Equal(Pair.Value.Hash, Hash(Data2));
            }
        }

        [Fact]
        public void Newdos80Hd_ReadsNewdos25Head0()
        {
            if (!File.Exists(Path.Combine(RealRoot, "newdos25.hdv")))
                return;

            var Data = Partition("newdos25.hdv", "NEWDOS80", out string Hint);
            Assert.True(Hint.StartsWith("newdos80:spg=5:gpl=8", StringComparison.Ordinal));
            Assert.True(Newdos80Reader.TryReadHardDisk(Data, Hint, out var Reader));

            var Expected = Newdos25Files();
            foreach (var Pair in Expected)
            {
                var Data2 = Reader.Read("/" + Pair.Key);
                Assert.NotNull(Data2);
                Assert.Equal(Pair.Value.Size, Data2.Length);
                Assert.Equal(Pair.Value.Hash, Hash(Data2));
            }
        }

        [Fact]
        public void Newdos80Hd_ReadsHard4Head1()
        {
            if (!File.Exists(Path.Combine(RealRoot, "hard4-0.hdv")))
                return;

            var Data = Partition("hard4-0.hdv", "NOTNAMED", out string Hint);
            Assert.True(Newdos80Reader.TryReadHardDisk(Data, Hint, out var Reader));

            var Expected = Head1Files();
            foreach (var Pair in Expected)
            {
                var Data2 = Reader.Read("/" + Pair.Key);
                Assert.NotNull(Data2);
                Assert.Equal(Pair.Value.Size, Data2.Length);
                Assert.Equal(Pair.Value.Hash, Hash(Data2));
            }
        }

        [Fact]
        public void Newdos80Hd_ReadsNewdos25Head1()
        {
            if (!File.Exists(Path.Combine(RealRoot, "newdos25.hdv")))
                return;

            var Data = Partition("newdos25.hdv", "NOTNAMED", out string Hint);
            Assert.True(Hint.StartsWith("newdos80:spg=22:gpl=8", StringComparison.Ordinal));
            Assert.True(Newdos80Reader.TryReadHardDisk(Data, Hint, out var Reader));

            var Expected = Head1Files();
            foreach (var Pair in Expected)
            {
                var Data2 = Reader.Read("/" + Pair.Key);
                Assert.NotNull(Data2);
                Assert.Equal(Pair.Value.Size, Data2.Length);
                Assert.Equal(Pair.Value.Hash, Hash(Data2));
            }
        }

        private static Dictionary<string, (int Size, string Hash)> Head1Files() =>
            new Dictionary<string, (int Size, string Hash)>
            {
                ["EXPORT2.CMD"] = (1066, "d5618edf16aa4d0847939649e85f7b3f47ab54495c585d639358f50e34c84556"),
                ["FUPDATE.CMD"] = (831, "08ae4341fd1ac30c300f16644ef40dd4d7b3797f840fbe0b6ebf6a7518879076"),
                ["IMPORT2.CMD"] = (1068, "b4bf5ccaa1aefa5f46048f5780cd1971466ec6e9f294b7a032cf15f35fdaaae1"),
                ["VHDUTL.CMD"] = (2570, "4cb60eff07b66690992512e1cf67e842f6ef522216f28c6d72d5552a80e6c117"),
            };

        [Fact]
        public void Newdos80Hd_ReadsSmallFixture()
        {
            var Image = ImageData.OpenFile(
                Path.Combine(AppContext.BaseDirectory, "Fixtures", "hdv", "newdos80.hdv"));
            try
            {
                var Images = new HdvImagePlugin().GetImages(Image);
                Assert.Single(Images);
                Assert.Equal("NEWDOS80", Images[0].Name);

                var ChildData = Images[0].Open();
                Assert.Equal("newdos80:spg=5:gpl=8", ChildData.SourceName);
                var Data = ChildData.Materialize();
                Assert.Equal(12 * 32 * 256, Data.Length);
                Assert.True(Newdos80Reader.TryReadHardDisk(Data, ChildData.SourceName,
                    out var Reader));

                Assert.Equal(1280, Reader.Read("/BOOT.SYS").Length);
                Assert.Equal(8448, Reader.Read("/DIR.SYS").Length);
                foreach (var Pair in Newdos25Files())
                {
                    var Data2 = Reader.Read("/" + Pair.Key);
                    Assert.NotNull(Data2);
                    Assert.Equal(Pair.Value.Size, Data2.Length);
                    Assert.Equal(Pair.Value.Hash, Hash(Data2));
                }
            }
            finally
            {
                Image.Dispose();
            }
        }

        [Fact]
        public void Newdos80Hd_LoadsViaPipeline()
        {
            var Source = Path.Combine(AppContext.BaseDirectory, "Fixtures", "hdv",
                "newdos80.hdv");
            var TempPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "nyafs_newdos80.hdv");
            File.Copy(Source, TempPath, true);

            var Previous = NyaFs.ImageFormat.Plugins.PluginHost.Current;
            try
            {
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new HdvImagePlugin());
                Proc.Plugins.Load(new TrsDosFilesystemPlugin());

                Proc.Process(Parser.ParseScript("t", new[] { "load \"" + TempPath + "\"" }));

                var Fs = Proc.GetFs();
                Assert.NotNull(Fs);
                Assert.True(Fs.Loaded);
                Assert.Equal("trsdos", Fs.FilesystemFormat);
                Assert.NotNull(Fs.GetElement("SUPERZAP.CMD"));
                Assert.Equal(7680, Fs.GetElement("SUPERZAP.CMD").Size);
                Assert.NotNull(Fs.GetElement("PARK306.SRC"));
                Assert.Equal(1138, Fs.GetElement("PARK306.SRC").Size);
            }
            finally
            {
                File.Delete(TempPath);
                NyaFs.ImageFormat.Plugins.PluginHost.SetCurrent(Previous);
            }
        }

        private static Dictionary<string, (int Size, string Hash)> Newdos25Files() =>
            new Dictionary<string, (int Size, string Hash)>
            {
                ["BASIC.CMD"] = (4608, "54fe74180ef0fcfc9182cbdc43964b0e1fa50ccc2a3933a6c372fe4f18d3df3e"),
                ["CHAINBLD.BAS"] = (4927, "bd32922cf1cabcaba6711d5d0df02766adb34d127774791fb2ca70f5ab806190"),
                ["DIRCHECK.CMD"] = (3840, "14a72eaea48f196aab31c85f467a90e4566071b29c4a60639c07e5174ef527e7"),
                ["EXTPDAPP.DAT"] = (188, "6afabe8b7fdd4309f47a071f19de5d46987e4d04edb97e0fad6f3e9bdd4ac96e"),
                ["EXTPDRIV.BAS"] = (735, "8f5f6618f9f16db48045ccc69c410b4c992ee4aeec8f945fe4babea321efc5e6"),
                ["HDBACKUP.CMD"] = (11520, "281862dd66bbb3367a2002327e7b4d0e530312d6af3c9a1b1678fcb2da41fcf0"),
                ["HDFMTAPP.CMD"] = (2816, "7b9e440917ace931db34eb1f566b26ed31a2b0b50f1efff7119e95791fc3f926"),
                ["LMOFFSET.CMD"] = (2560, "18cbf6b73c42b63a7ed9eb9bc988e0cef2af11a9d0e2765975e0e0b707323cce"),
                ["NWD80V2.ILF"] = (553, "c3bf1897ccd6e3ef91ea5f5d56dc6ae50657feb5609bb9e079e554eaec6d1e33"),
                ["NWD80V2.XLF"] = (566, "67a4c5da6929b11a336fde47de96760e7d6625d8da77f5446bb6e45d2c584d5c"),
                ["PARK306.SRC"] = (1138, "79e74fd8132c2c9e8283400309f4c8694d7aae48a5f98904a13ece22b64deee8"),
                ["SUPERZAP.CMD"] = (7680, "9a1edc56de8f50a1cc123e9ca6fd854f98cfd8ef15fecfbfc1d49847ac4c291a"),
            };

        [Fact]
        public void Newdos80Hd_InspectShowsAllPartitions()
        {
            if (!File.Exists(Path.Combine(RealRoot, "hard4-0.hdv")))
                return;

            var Image = ImageData.OpenFile(Path.Combine(RealRoot, "hard4-0.hdv"));
            try
            {
                var Plugin = new HdvImagePlugin();
                var Images = Plugin.GetImages(Image);
                Assert.Equal(6, Images.Length);
                Assert.Equal("HARDA", Images[0].Name);
                Assert.All(Images, E => Assert.StartsWith("newdos80:",
                    E.Open().SourceName));
            }
            finally
            {
                Image.Dispose();
            }
        }

        private static string Hash(byte[] Data) =>
            Convert.ToHexString(SHA256.HashData(Data)).ToLowerInvariant();
    }
}
