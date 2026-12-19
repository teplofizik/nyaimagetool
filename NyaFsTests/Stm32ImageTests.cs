using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsUboot;
using Xunit;

namespace NyaFsTests
{
    public class Stm32ImageTests
    {
        private static byte[] Fixture(string Name)
        {
            var Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "uboot", Name);
            using (var Input = new GZipStream(File.OpenRead(Path), CompressionMode.Decompress))
            using (var Memory = new MemoryStream())
            {
                Input.CopyTo(Memory);
                return Memory.ToArray();
            }
        }

        [Fact]
        public void Stm32_V1_Mkimage_Image_Parses_And_Exposes_Payload()
        {
            var Bytes = Fixture("stm32-v1.stm32.gz");
            Assert.Equal(4274, Bytes.Length);
            var Image = Stm32Image.TryParse(Bytes);
            Assert.NotNull(Image);
            Assert.True(Image.Correct);
            Assert.True(Image.ChecksumValid);
            Assert.Equal(1, Image.HeaderVersion);
            Assert.Equal(Stm32Image.V1HeaderSize, Image.HeaderSize);
            Assert.Equal(4018u, Image.ImageLength);
            Assert.Equal(0xc0100000u, Image.LoadAddress);
            Assert.Equal(0xc0100000u, Image.EntryPoint);
            Assert.Equal(0x000004bcu, Image.Checksum);
            Assert.Equal(0x00000001u, Image.OptionFlags);
            Assert.Equal(1u, Image.EcdsaAlgorithm);
            Assert.Equal(0u, Image.BinaryType);
            Assert.Equal(4018, Image.Payload.Length);
            Assert.StartsWith("PAYLOAD-START-1234", Encoding.ASCII.GetString(Image.Payload));

            var Plugin = new NyaFsStm32ImagePlugin();
            using (var Data = new ImageData(Bytes, "u-boot.stm32"))
            {
                Assert.True(Plugin.DetectImage(Data));
                var Options = Plugin.ReadOptions(Data).ToDictionary(P => P.Key, P => P.Value);
                Assert.Equal("1.0", Options["version"]);
                Assert.Equal("256", Options["header-size"]);
                Assert.Equal("4018", Options["image-size"]);
                Assert.Equal("0xc0100000", Options["load-address"]);
                Assert.Equal("0xc0100000", Options["entry-point"]);
                Assert.Equal("0x000004bc", Options["checksum"]);
                Assert.Equal("true", Options["checksum-valid"]);
                Assert.Equal("0x00000001", Options["option"]);
                Assert.Contains("STM32MP image V1.0", Plugin.ReadDescription(Data));

                var Child = Assert.Single(Plugin.GetImages(Data));
                Assert.Equal("payload", Child.Name);
                Assert.Equal(256L, Child.Offset);
                Assert.Equal(4018L, Child.Size);
                using (var PayloadData = Child.Open())
                {
                    var Payload = PayloadData.ReadArray(0, 18);
                    Assert.Equal("PAYLOAD-START-1234", Encoding.ASCII.GetString(Payload));
                }

                var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
                Proc.Plugins.Load(Plugin);
                var Tree = new ImageInspector(Proc.Plugins).Inspect("u-boot.stm32", Bytes, "u-boot.stm32");
                Assert.Equal("stm32image", Tree.Format);
                var Node = Assert.Single(Tree.Children);
                Assert.Equal("payload", Node.Name);
            }
        }

        [Fact]
        public void Stm32_V2_Mkimage_Image_Header_And_Checksum_Validation()
        {
            var Bytes = Fixture("stm32-v2.stm32.gz");
            Assert.Equal(4530, Bytes.Length);
            var Image = Stm32Image.TryParse(Bytes);
            Assert.NotNull(Image);
            Assert.True(Image.ChecksumValid);
            Assert.Equal(2, Image.HeaderVersion);
            Assert.Equal(Stm32Image.V2HeaderSize, Image.HeaderSize);
            Assert.Equal(4018u, Image.ImageLength);
            Assert.Equal(0xc0100000u, Image.LoadAddress);
            Assert.Equal(0xc0100000u, Image.EntryPoint);
            Assert.Equal(0x80000000u, Image.ExtensionFlags);
            Assert.Equal(0x180u, Image.ExtensionHeadersLength);
            Assert.Equal(0xffff5453u, Image.ExtensionHeaderType);
            Assert.Equal(0x180u, Image.ExtensionHeaderLength);
            Assert.StartsWith("PAYLOAD-START-1234", Encoding.ASCII.GetString(Image.Payload));

            var Plugin = new NyaFsStm32ImagePlugin();
            using (var Data = new ImageData(Bytes, "u-boot-v2.stm32"))
            {
                Assert.True(Plugin.DetectImage(Data));
                var Options = Plugin.ReadOptions(Data).ToDictionary(P => P.Key, P => P.Value);
                Assert.Equal("2.0", Options["version"]);
                Assert.Equal("512", Options["header-size"]);
                Assert.Equal("true", Options["checksum-valid"]);
                Assert.Equal("0x80000000", Options["extension-flags"]);
                Assert.Equal("384", Options["extension-headers-length"]);
                var Child = Assert.Single(Plugin.GetImages(Data));
                Assert.Equal(512L, Child.Offset);
                Assert.Equal(4018L, Child.Size);
                using (var PayloadData = Child.Open())
                    Assert.StartsWith("PAYLOAD-START-1234", Encoding.ASCII.GetString(PayloadData.ReadArray(0, 18)));
            }

            var Corrupted = (byte[])Bytes.Clone();
            Corrupted[0x44] ^= 0x01;
            var BadChecksum = Stm32Image.TryParse(Corrupted);
            Assert.NotNull(BadChecksum);
            Assert.False(BadChecksum.ChecksumValid);
            using (var Data = new ImageData(Corrupted, "bad.stm32"))
            {
                var Options = Plugin.ReadOptions(Data).ToDictionary(P => P.Key, P => P.Value);
                Assert.Equal("false", Options["checksum-valid"]);
            }

            var BadMagic = (byte[])Bytes.Clone();
            BadMagic[0] = (byte)'X';
            Assert.Null(Stm32Image.TryParse(BadMagic));
            using (var Data = new ImageData(BadMagic, "bad.stm32"))
                Assert.False(Plugin.DetectImage(Data));
            using (var Data = new ImageData(Bytes.Take(0x100).ToArray(), "short.stm32"))
                Assert.False(Plugin.DetectImage(Data));
        }
    }
}
