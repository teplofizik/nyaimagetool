using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsAndroid;
using System;
using System.IO;
using System.Linq;
using Xunit;

namespace NyaFsTests
{
    public class Dwr956Tests
    {
        private static string Sample(string Name = "dwr956-4.0.1.bin")
        {
            foreach (var Root in new[]
            {
                Environment.GetEnvironmentVariable("NYAIMAGETOOL_TEST_ROOT"),
                Environment.GetEnvironmentVariable("NYAIMAGETOOL_IMAGES"),
                @"F:\NYAFS\Images"
            })
            {
                if (String.IsNullOrEmpty(Root))
                    continue;
                var Path = System.IO.Path.Combine(Root, "private", "vendor-raw", Name);
                if (System.IO.File.Exists(Path))
                    return Path;
            }
            return null;
        }

        [Fact]
        public void Parses_Real_Dwr956_If_Available()
        {
            var Path = Sample();
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            var Dwr = Dwr956Image.TryParse(Data);
            Assert.NotNull(Dwr);
            Assert.Equal(11348928, Dwr.Kernel.Length);
            Assert.Equal(0x320000L, Dwr.RootfsOffset);
            Assert.Equal(7231275, Dwr.Rootfs.Length);
            Assert.Equal(new byte[] { 0x08, 0x1D, 0xD7, 0xB8 }, Dwr.Kernel.Take(4).ToArray());
            Assert.Equal("hsqs", System.Text.Encoding.ASCII.GetString(Dwr.Rootfs, 0, 4));

            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsDwr956Plugin());
            var Root = new ImageInspector(Proc.Plugins).Inspect("dwr956.bin", Data, "dwr956.bin");
            Assert.Equal("dlink-rtl", Root.Format);
            Assert.Equal(2, Root.Children.Count);
            Assert.Equal("kernel.bin", Root.Children[0].Name);
            Assert.Equal("rootfs", Root.Children[1].Name);
            Assert.Equal("squashfs", Root.Children[1].Format);

            var Options = new NyaFsDwr956Plugin().ReadOptions(new ImageData(Data))
                .ToDictionary(O => O.Key, O => O.Value);
            Assert.Equal("11348928", Options["kernel-size"]);
            Assert.Equal("0x320000", Options["rootfs-offset"]);
            Assert.Equal("7231275", Options["rootfs-size"]);
        }

        [Fact]
        public void Parses_Real_Dwr953_If_Available()
        {
            var Path = Sample("dwr953-4.0.1.bin");
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            var Dwr = Dwr956Image.TryParse(Data);
            Assert.NotNull(Dwr);
            Assert.Equal(10906560, Dwr.Kernel.Length);
            Assert.Equal(0x300000L, Dwr.RootfsOffset);
            Assert.Equal(6364101, Dwr.Rootfs.Length);
            Assert.Equal("hsqs", System.Text.Encoding.ASCII.GetString(Dwr.Rootfs, 0, 4));

            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsDwr956Plugin());
            var Root = new ImageInspector(Proc.Plugins).Inspect("dwr953.bin", Data, "dwr953.bin");
            Assert.Equal("dlink-rtl", Root.Format);
            Assert.Equal(2, Root.Children.Count);
        }

        [Fact]
        public void Parses_Real_Dir400_If_Available()
        {
            var Path = Sample("dir400.bin");
            if (Path == null)
                return;
            var Data = File.ReadAllBytes(Path);
            var Dwr = Dwr956Image.TryParse(Data);
            Assert.NotNull(Dwr);
            Assert.Equal(1777664, Dwr.Kernel.Length);
            Assert.Equal(0x90000L, Dwr.RootfsOffset);
            Assert.Equal(2371608, Dwr.Rootfs.Length);
            Assert.Equal("sqsh", System.Text.Encoding.ASCII.GetString(Dwr.Rootfs, 0, 4));

            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsDwr956Plugin());
            var Root = new ImageInspector(Proc.Plugins).Inspect("dir400.bin", Data, "dir400.bin");
            Assert.Equal("dlink-rtl", Root.Format);
            Assert.Equal(2, Root.Children.Count);
        }

        [Fact]
        public void Rejects_Random_And_Truncated()
        {
            var Random = new byte[0x1000];
            new System.Random(103).NextBytes(Random);
            Assert.False(Dwr956Image.Detect(Random));
            Assert.False(Dwr956Image.Detect(Array.Empty<byte>()));

            var Path = Sample();
            if (Path == null)
                return;
            var Data = File.ReadAllBytes(Path);
            Assert.False(Dwr956Image.Detect(Data.Take(0x800).ToArray()));
        }
    }
}
