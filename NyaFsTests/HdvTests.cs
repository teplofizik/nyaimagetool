using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsAncientFs;
using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class HdvTests
    {
        private static string Fixture(string Name) =>
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "hdv", Name);

        private static byte[] Partition(string Name, out string PartitionName,
            long ExpectedLength = -1)
        {
            var Image = ImageData.OpenFile(Fixture(Name));
            try
            {
                var Plugin = new HdvImagePlugin();
                Assert.True(Plugin.DetectImage(Image));

                var Images = Plugin.GetImages(Image);
                Assert.Single(Images);

                PartitionName = Images[0].Name;
                Assert.NotNull(Images[0].Open());
                var Result = Images[0].Open().Materialize();
                if (ExpectedLength >= 0)
                    Assert.Equal(ExpectedLength, Result.Length);
                return Result;
            }
            finally
            {
                Image.Dispose();
            }
        }

        [Fact]
        public void Hdv_LdosPartitionIsExposed()
        {
            var Data = Partition("ldos53.hdv", out string Name);
            Assert.Equal("LDOS53", Name);
            Assert.True(TrsDosReader.TryDetect(Data, Name));

            var Reader = new TrsDosReader(Data);
            var Root = Reader.ReadDir("/");
            Assert.Equal(6, Root.Length);
            Assert.Contains(Root, E => E.ShortName == "BOOT.SYS");
            Assert.Contains(Root, E => E.ShortName == "DIR.SYS");
            Assert.Contains(Root, E => E.ShortName == "HELLO.TXT");
            Assert.Contains(Root, E => E.ShortName == "BIG.BIN");
        }

        [Fact]
        public void Hdv_LdosFilesMatchReference()
        {
            var Data = Partition("ldos53.hdv", out _);
            var Reader = new TrsDosReader(Data);

            Assert.Equal(1024, Reader.Read("/BOOT.SYS").Length);
            Assert.Equal(8192, Reader.Read("/DIR.SYS").Length);
            Assert.Equal(10, Reader.Read("/HELLO.TXT").Length);
            Assert.Equal("Hello HDV!", Encoding.ASCII.GetString(Reader.Read("/HELLO.TXT")));
            Assert.Equal(5000, Reader.Read("/BIG.BIN").Length);
            Assert.Equal(0, Reader.Read("/EMPTY.DAT").Length);
            Assert.Equal(440, Reader.Read("/TEXT.TXT").Length);

            Assert.Equal("6aeaf4abaa1661b9edd3d15ad9c1882f076368cc5e40826269137776ec47665a",
                Hash(Reader.Read("/BOOT.SYS")));
            Assert.Equal("06c5f14ebeb3d07c19b1d81da5f57f513ec09633f2b6889d07674b13c6d8198f",
                Hash(Reader.Read("/DIR.SYS")));
            Assert.Equal("34398b85297bf7d9dfb59b8d511d8bbb44ab23e891570e4395e7871475fc8afb",
                Hash(Reader.Read("/BIG.BIN")));
            Assert.Equal("4ebe8eb2e4cbb16fc5ac880ec8ca01f470b3deffea11a50831c8b7b6961e1317",
                Hash(Reader.Read("/TEXT.TXT")));
        }

        [Fact]
        public void Hdv_LsDosFilesMatchReference()
        {
            var Data = Partition("lsdos63.hdv", out string Name);
            Assert.Equal("LSDOS63", Name);
            Assert.True(TrsDosReader.TryDetect(Data, Name));

            var Reader = new TrsDosReader(Data);
            Assert.Equal(6, Reader.ReadDir("/").Length);
            Assert.Equal(1024, Reader.Read("/BOOT.SYS").Length);
            Assert.Equal(8192, Reader.Read("/DIR.SYS").Length);
            Assert.Equal(5000, Reader.Read("/BIG.BIN").Length);
            Assert.Equal(440, Reader.Read("/TEXT.TXT").Length);
            Assert.Equal("dd637f0a94c43a19a48b545cc78d84edc4805ef544e2cbad76f72587acea4b3e",
                Hash(Reader.Read("/BOOT.SYS")));
            Assert.Equal("fe29351447650b5936cc24a323ed73d0861b7fe21a66bd4e7fb9cd412e6a3e77",
                Hash(Reader.Read("/DIR.SYS")));
        }

        [Fact]
        public void Hdv_MultiHeadFilesMatchReference()
        {
            var Data = Partition("ldos53-2h.hdv", out string Name,
                35L * 2 * 32 * 256);
            Assert.Equal("LDOS2H", Name);
            Assert.True(TrsDosReader.TryDetect(Data, Name));

            var Reader = new TrsDosReader(Data);
            Assert.Equal(6, Reader.ReadDir("/").Length);
            Assert.Equal(1280, Reader.Read("/BOOT.SYS").Length);
            Assert.Equal(8704, Reader.Read("/DIR.SYS").Length);
            Assert.Equal(5000, Reader.Read("/BIG.BIN").Length);
            Assert.Equal(440, Reader.Read("/TEXT.TXT").Length);
            Assert.Equal("9283dc8a0d77dded365c19b605631bfa4f23332b5172a14d9a6bac95d7f8ac98",
                Hash(Reader.Read("/BOOT.SYS")));
            Assert.Equal("1dce78d1908464b724ac8ad4c464e7e25d4d30c14964e908030a685ced37502d",
                Hash(Reader.Read("/DIR.SYS")));
            Assert.Equal("34398b85297bf7d9dfb59b8d511d8bbb44ab23e891570e4395e7871475fc8afb",
                Hash(Reader.Read("/BIG.BIN")));
        }

        [Fact]
        public void Hdv_HeadSplitPartitionIsFound()
        {
            // The disk has one partition on head 1 and nothing on head 0.
            var Image = ImageData.OpenFile(Fixture("hd.hdv"));
            try
            {
                var Plugin = new HdvImagePlugin();
                var Images = Plugin.GetImages(Image);
                Assert.Single(Images);
                Assert.Equal("HEAD1", Images[0].Name);

                var Data = Images[0].Open().Materialize();
                Assert.Equal(35L * 32 * 256, Data.Length);
                Assert.True(TrsDosReader.TryDetect(Data, "HEAD1"));

                var Reader = new TrsDosReader(Data);
                Assert.Equal(6, Reader.ReadDir("/").Length);
                Assert.Equal(1024, Reader.Read("/BOOT.SYS").Length);
                Assert.Equal(8192, Reader.Read("/DIR.SYS").Length);
                Assert.Equal(5000, Reader.Read("/BIG.BIN").Length);
                Assert.Equal("49a8f2cded7af6dc545f8d5d8a6d0493274637801d7731c547d66c7b22d76b18",
                    Hash(Reader.Read("/BOOT.SYS")));
                Assert.Equal("8cf9519365b2b5b0b7921692f7dfa7903a392738f43a7768e7f795b84cd69c82",
                    Hash(Reader.Read("/DIR.SYS")));
                Assert.Equal("34398b85297bf7d9dfb59b8d511d8bbb44ab23e891570e4395e7871475fc8afb",
                    Hash(Reader.Read("/BIG.BIN")));
            }
            finally
            {
                Image.Dispose();
            }
        }

        [Fact]
        public void Hdv_IsNotMistakenForAVolume()
        {
            var Data = Partition("ldos53.hdv", out _);
            // A partition is a hard disk volume, not a DMK floppy.
            Assert.False(TrsDosReader.TryDetect(Data, "volume.dmk"));
        }

        [Fact]
        public void Hdv_LoadsViaPipeline()
        {
            var Source = Fixture("ldos53.hdv");
            var Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nyafs_hdv.hdv");
            File.Copy(Source, Path, true);

            var Previous = NyaFs.ImageFormat.Plugins.PluginHost.Current;
            try
            {
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new HdvImagePlugin());
                Proc.Plugins.Load(new TrsDosFilesystemPlugin());

                Proc.Process(Parser.ParseScript("t", new[] { "load \"" + Path + "\"" }));

                var Fs = Proc.GetFs();
                Assert.NotNull(Fs);
                Assert.True(Fs.Loaded);
                Assert.Equal("trsdos", Fs.FilesystemFormat);
                Assert.NotNull(Fs.GetElement("HELLO.TXT"));
                Assert.Equal(10, Fs.GetElement("HELLO.TXT").Size);
                Assert.Equal(5000, Fs.GetElement("BIG.BIN").Size);
            }
            finally
            {
                File.Delete(Path);
                NyaFs.ImageFormat.Plugins.PluginHost.SetCurrent(Previous);
            }
        }

        private static string Hash(byte[] Data) =>
            Convert.ToHexString(SHA256.HashData(Data)).ToLowerInvariant();
    }
}
