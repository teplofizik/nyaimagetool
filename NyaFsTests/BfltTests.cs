using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsBflt;
using System;
using System.IO;
using System.Linq;
using Xunit;

namespace NyaFsTests
{
    public class BfltTests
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

                foreach (var Dir in new[] { "test/bflt", "private/vendor-raw" })
                {
                    var Corpus = System.IO.Path.Combine(Root, Dir.Replace('/', System.IO.Path.DirectorySeparatorChar), Name);
                    if (System.IO.File.Exists(Corpus))
                        return Corpus;
                }
            }

            return null;
        }

        [Fact]
        public void Parses_Real_Plain_Bflt_If_Available()
        {
            var Path = Sample("bflt-e1512.bin");
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            var Image = BfltImage.TryParse(new ImageData(Data));
            Assert.NotNull(Image);
            Assert.Equal(4, Image.Version);
            Assert.Equal(0x50u, Image.Entry);
            Assert.True(Image.Ram);
            Assert.False(Image.Gzip);
            Assert.Equal(44272, Image.Text.Length);
            Assert.Equal(2176, Image.Data.Length);
            Assert.Equal(498 * 4, Image.Relocations.Length);

            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsBfltPlugin());
            var Root = new ImageInspector(Proc.Plugins).Inspect("bflt.bin", Data, "bflt.bin");
            Assert.Equal("bflt", Root.Format);
            Assert.Equal(new[] { "text", "data", "relocations" }, Root.Children.Select(C => C.Name).ToArray());
        }

        [Fact]
        public void Parses_Real_Gzip_Bflt_If_Available()
        {
            var Path = Sample("bflt-c05f2.bin");
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            var Image = BfltImage.TryParse(new ImageData(Data));
            Assert.NotNull(Image);
            Assert.Equal(4, Image.Version);
            Assert.True(Image.Gzip);
            Assert.Equal(69936, Image.Text.Length);
            Assert.Equal(9712, Image.Data.Length);
            Assert.Equal(693 * 4, Image.Relocations.Length);
        }

        [Fact]
        public void Parses_Synthetic_Bflt()
        {
            const int Text = 0x20;
            const int Data = 0x10;
            const int Relocs = 2;
            var FileSize = 64 + Text + Data + Relocs * 4;
            var Raw = new byte[FileSize];

            Raw[0] = (byte)'b';
            Raw[1] = (byte)'F';
            Raw[2] = (byte)'L';
            Raw[3] = (byte)'T';
            WriteBe32(Raw, 4, 4);
            WriteBe32(Raw, 8, 64);
            WriteBe32(Raw, 12, 64 + Text);
            WriteBe32(Raw, 16, 64 + Text + Data);
            WriteBe32(Raw, 20, 64 + Text + Data + 0x100);
            WriteBe32(Raw, 24, 0x400);
            WriteBe32(Raw, 28, 64 + Text + Data);
            WriteBe32(Raw, 32, Relocs);
            WriteBe32(Raw, 36, 1);
            WriteBe32(Raw, 40, 0x12345678);

            var Image = BfltImage.TryParse(new ImageData(Raw));
            Assert.NotNull(Image);
            Assert.Equal(Text, Image.Text.Length);
            Assert.Equal(Data, Image.Data.Length);
            Assert.Equal(Relocs * 4, Image.Relocations.Length);
            Assert.Equal("bflt", InspectFormat(Raw));
        }

        [Fact]
        public void Rejects_Random()
        {
            var Random = new byte[0x1000];
            new System.Random(53).NextBytes(Random);
            Assert.False(BfltImage.Detect(new ImageData(Random)));
        }

        private static string InspectFormat(byte[] Data)
        {
            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsBfltPlugin());
            var Root = new ImageInspector(Proc.Plugins).Inspect("bflt.bin", Data, "bflt.bin");
            return Root.Format;
        }

        private static void WriteBe32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)(Value >> 24);
            Data[Offset + 1] = (byte)(Value >> 16);
            Data[Offset + 2] = (byte)(Value >> 8);
            Data[Offset + 3] = (byte)Value;
        }
    }
}
