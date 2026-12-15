using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsDLink;
using System;
using System.IO;
using System.Linq;
using Xunit;

namespace NyaFsTests
{
    public class BdcoTests
    {
        private static string Sample(string Name)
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
                if (File.Exists(Path))
                    return Path;
            }
            return null;
        }

        private static ImageNode Inspect(string Name, byte[] Data)
        {
            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsBdcoPlugin());
            return new ImageInspector(Proc.Plugins).Inspect(Name, Data, Name);
        }

        [Fact]
        public void Parses_Real_Di2630()
        {
            var Path = Sample("bdco-di2630.bin");
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            var Bdco = BdcoImage.TryParse(Data);
            Assert.NotNull(Bdco);
            Assert.Equal(1u, Bdco.Version);
            Assert.Equal(0x6000u, Bdco.BlockSize);
            Assert.Equal(0x6004u, Bdco.BlockSizeWithHeader);
            Assert.Equal(0x840, Bdco.HeaderSize);
            Assert.Equal(0x5E7FC1, Bdco.PayloadSize);
            Assert.Equal(0x840 + 0x5E7FC1, Data.Length);
            Assert.Equal("1.3.1S", Bdco.Firmware);
            Assert.StartsWith("f10301", Bdco.VersionTag);

            var Node = Inspect("bdco-di2630.bin", Data);
            Assert.Equal("bdco", Node.Format);
            Assert.Single(Node.Children);
            Assert.Equal("payload", Node.Children[0].Name);
            Assert.Equal(0x5E7FC1, Node.Children[0].Size);
        }

        [Fact]
        public void Parses_Real_Di1750()
        {
            var Path = Sample("bdco-di1750.bin");
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            var Bdco = BdcoImage.TryParse(Data);
            Assert.NotNull(Bdco);
            Assert.Equal(0x840, Bdco.HeaderSize);
            Assert.Equal(0x5A919F, Bdco.PayloadSize);
            Assert.Equal("1.3.1L", Bdco.Firmware);

            var Node = Inspect("bdco-di1750.bin", Data);
            Assert.Equal("bdco", Node.Format);
            Assert.Single(Node.Children);
            Assert.Equal(0x5A919F, Node.Children[0].Size);
        }

        [Fact]
        public void Rejects_Random_And_Broken()
        {
            var Random = new byte[0x2000];
            new System.Random(419).NextBytes(Random);
            Assert.False(BdcoImage.Detect(Random));
            Assert.False(BdcoImage.Detect(Array.Empty<byte>()));

            var Path = Sample("bdco-di2630.bin");
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            Assert.False(BdcoImage.Detect(Data.Take(0x1000).ToArray()));

            // Declared payload size no longer matches the file size.
            var Broken = (byte[])Data.Clone();
            Broken[0x10] ^= 0x01;
            Assert.Null(BdcoImage.TryParse(Broken));

            // Wrong magic.
            var BadMagic = (byte[])Data.Clone();
            BadMagic[0] = (byte)'X';
            Assert.False(BdcoImage.Detect(BadMagic));
        }
    }
}
