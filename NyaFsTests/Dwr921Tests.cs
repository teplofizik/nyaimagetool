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
    public class Dwr921Tests
    {
        private static string Sample()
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
                var Path = System.IO.Path.Combine(Root, "private", "vendor-raw", "dwr921-4.0.2.bin");
                if (System.IO.File.Exists(Path))
                    return Path;
            }
            return null;
        }

        [Fact]
        public void Parses_Real_Dwr921_If_Available()
        {
            var Path = Sample();
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            var Dwr = Dwr921Image.TryParse(Data);
            Assert.NotNull(Dwr);
            Assert.Equal("DWR_921", Dwr.Name);
            Assert.Equal(0x1A6D06u, Dwr.PayloadSize);
            Assert.Equal(0x80000000u, Dwr.LoadAddress);
            Assert.Equal("lzma", Dwr.CompressionName);
            Assert.Equal(0x1B0000L, Dwr.RootfsOffset);
            Assert.Equal(7752351, Dwr.Rootfs.Length);
            Assert.Equal(0x1A6D46, Dwr.KernelImage.Length);
            Assert.Equal("hsqs", System.Text.Encoding.ASCII.GetString(Dwr.Rootfs, 0, 4));

            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsDwr921Plugin());
            var Root = new ImageInspector(Proc.Plugins).Inspect("dwr921.bin", Data, "dwr921.bin");
            Assert.Equal("dlink-dwr921", Root.Format);
            Assert.Equal(2, Root.Children.Count);
            Assert.Equal("kernel", Root.Children[0].Name);
            Assert.Equal("rootfs", Root.Children[1].Name);
            Assert.Equal("squashfs", Root.Children[1].Format);

            var Options = new NyaFsDwr921Plugin().ReadOptions(new ImageData(Data))
                .ToDictionary(O => O.Key, O => O.Value);
            Assert.Equal("DWR_921", Options["name"]);
            Assert.Equal("lzma", Options["kernel-compression"]);
            Assert.Equal("0x1b0000", Options["rootfs-offset"]);
        }

        [Fact]
        public void Rejects_Random_And_Truncated()
        {
            var Random = new byte[0x1000];
            new System.Random(107).NextBytes(Random);
            Assert.False(Dwr921Image.Detect(Random));
            Assert.False(Dwr921Image.Detect(Array.Empty<byte>()));

            var Path = Sample();
            if (Path == null)
                return;
            var Data = File.ReadAllBytes(Path);
            Assert.False(Dwr921Image.Detect(Data.Take(0x400).ToArray()));
        }
    }
}
