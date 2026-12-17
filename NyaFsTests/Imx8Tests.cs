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
    public class Imx8Tests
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

        private static void AssertPayloadText(byte[] Data) =>
            Assert.StartsWith("PAYLOAD-START-1234", Encoding.ASCII.GetString(Data));

        [Fact]
        public void Imx8M_V3_Ivt_Is_Parsed_By_The_Imx_Mkimage_Plugin()
        {
            var Bytes = Fixture("imx8m.imx.gz");
            Assert.Equal(12288, Bytes.Length);
            var Img = ImxImage.TryParse(Bytes);
            Assert.NotNull(Img);
            Assert.True(Img.Correct);
            Assert.Equal(3, Img.Version);
            Assert.Equal(0x7e1000u, Img.EntryPoint);
            Assert.Equal(0x7e0bc0u, Img.LoadAddress);
            Assert.Equal(0x7e0fe0u, Img.BootDataPtr);
            Assert.Equal(0x7e0fc0u, Img.Self);
            Assert.Equal(0x3400u, Img.BootDataSize);
            Assert.Equal(0x40L, Img.PayloadOffset);
            Assert.Equal(0x41u, Img.Barker);
            Assert.False(Img.Plugin);
            Assert.Equal(12224, Img.Payload.Length);
            AssertPayloadText(Img.Payload);

            var Plugin = new NyaFsImxImagePlugin();
            Assert.Contains("imx8mimage", Plugin.Aliases);
            using (var Data = new ImageData(Bytes, "u-boot.imx"))
            {
                Assert.True(Plugin.DetectImage(Data));
                var Options = Plugin.ReadOptions(Data).ToDictionary(P => P.Key, P => P.Value);
                Assert.Equal("3", Options["version"]);
                Assert.Equal("0x007e1000", Options["entry-point"]);
                Assert.Equal("0x007e0bc0", Options["load-address"]);
                Assert.Equal("64", Options["payload-offset"]);
                Assert.Equal("12224", Options["payload-size"]);
                Assert.Equal("0x007e0fc0", Options["ivt-self"]);
                Assert.Equal("0x007e0fe0", Options["boot-data-pointer"]);
                Assert.Equal("13312", Options["boot-data-size"]);
                Assert.Contains("i.MX image V3", Plugin.ReadDescription(Data));
                var Child = Assert.Single(Plugin.GetImages(Data));
                Assert.Equal("payload", Child.Name);
                Assert.Equal(0x40L, Child.Offset);
                Assert.Equal(12224L, Child.Size);
                using (var Payload = Child.Open())
                    AssertPayloadText(Payload.ReadArray(0, 18));
            }
        }

        [Fact]
        public void Imx8_Containers_Parse_Images_Hashes_And_Offsets()
        {
            var Bytes = Fixture("imx8-two.imx8.gz");
            Assert.Equal(20480, Bytes.Length);
            var Img = Imx8Image.TryParse(Bytes);
            Assert.NotNull(Img);
            Assert.True(Img.Correct);
            Assert.Equal(2, Img.Containers.Count);

            var C0 = Img.Containers[0];
            Assert.Equal(0L, C0.Offset);
            Assert.Equal(0, C0.Version);
            Assert.Equal(0x120, C0.Length);
            Assert.Equal(0x10u, C0.Flags);
            Assert.Equal(2, C0.NumImages);
            Assert.Equal(0x110, C0.SigBlkOffset);
            Assert.Equal(0x90, C0.SigBlkTag);
            Assert.Equal("scfw", C0.Images[0].Label);
            Assert.Equal(3, C0.Images[0].Type);
            Assert.Equal(1, C0.Images[0].CoreId);
            Assert.Equal(0x2000u, C0.Images[0].Offset);
            Assert.Equal(0x2000L, C0.Images[0].AbsoluteOffset);
            Assert.Equal(0x1000u, C0.Images[0].Size);
            Assert.Equal(0x1ffe0000ul, C0.Images[0].Dst);
            Assert.Equal(0x1ffe0000ul, C0.Images[0].Entry);
            Assert.Equal(384, C0.Images[0].HashAlgorithm);
            Assert.True(C0.Images[0].HashValid);
            Assert.Equal(0u, C0.Images[1].Size);
            Assert.Equal("dcd", C0.Images[1].Label);

            var C1 = Img.Containers[1];
            Assert.Equal(0x400L, C1.Offset);
            Assert.Equal(0x120, C1.Length);
            Assert.Equal(2, C1.NumImages);
            Assert.Equal("ap", C1.Images[0].Label);
            Assert.Equal(3, C1.Images[0].Type);
            Assert.Equal(4, C1.Images[0].CoreId);
            Assert.Equal(0x2c00u, C1.Images[0].Offset);
            Assert.Equal(0x3000L, C1.Images[0].AbsoluteOffset);
            Assert.Equal(0x1000u, C1.Images[0].Size);
            Assert.True(C1.Images[0].HashValid);
            Assert.Equal("data", C1.Images[1].Label);
            Assert.Equal(4, C1.Images[1].Type);
            Assert.Equal(4, C1.Images[1].CoreId);
            Assert.Equal(0x3c00u, C1.Images[1].Offset);
            Assert.Equal(0x4000L, C1.Images[1].AbsoluteOffset);
            Assert.Equal(0x1000u, C1.Images[1].Size);
            Assert.Equal(0x200000ul, C1.Images[1].Dst);
            Assert.True(C1.Images[1].HashValid);

            var Plugin = new NyaFsImx8ImagePlugin();
            using (var Data = new ImageData(Bytes, "flash.bin"))
            {
                Assert.True(Plugin.DetectImage(Data));
                var Options = Plugin.ReadOptions(Data).ToDictionary(P => P.Key, P => P.Value);
                Assert.Equal("2", Options["containers"]);
                Assert.Contains("flags=0x10", Options["container0"]);
                Assert.Contains("images=2", Options["container1"]);
                Assert.Contains("scfw", Options["c0_i0"]);
                Assert.Contains("hash-valid=true", Options["c0_i0"]);
                Assert.Contains("ap", Options["c1_i0"]);
                Assert.Contains("data", Options["c1_i1"]);
                Assert.Contains("2 containers, 4 images", Plugin.ReadDescription(Data));

                var Children = Plugin.GetImages(Data);
                Assert.Equal(3, Children.Length);
                var Names = Children.Select(C => C.Name).ToArray();
                Assert.Contains("c0_i0_scfw.bin", Names);
                Assert.Contains("c1_i0_ap.bin", Names);
                Assert.Contains("c1_i1_data.bin", Names);
                foreach (var Child in Children)
                {
                    Assert.Equal(0x1000L, Child.Size);
                    using (var Payload = Child.Open())
                        AssertPayloadText(Payload.ReadArray(0, 18));
                }

                var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
                Proc.Plugins.Load(Plugin);
                var Tree = new ImageInspector(Proc.Plugins).Inspect("flash.bin", Bytes, "flash.bin");
                Assert.Equal("imx8", Tree.Format);
                Assert.Equal(3, Tree.Children.Count);
                Assert.Equal("c0_i0_scfw.bin", Tree.Children[0].Name);
            }

            var Corrupt = (byte[])Bytes.Clone();
            Corrupt[0x3000] ^= 0x01;
            var CorruptImg = Imx8Image.TryParse(Corrupt);
            Assert.NotNull(CorruptImg);
            Assert.True(CorruptImg.Containers[0].Images[0].HashValid);
            Assert.False(CorruptImg.Containers[1].Images[0].HashValid);
            using (var Data = new ImageData(Corrupt, "flash.bin"))
            {
                var Options = Plugin.ReadOptions(Data).ToDictionary(P => P.Key, P => P.Value);
                Assert.Contains("hash-valid=false", Options["c1_i0"]);
            }

            var BadMagic = (byte[])Bytes.Clone();
            BadMagic[3] = 0x88;
            Assert.Null(Imx8Image.TryParse(BadMagic));
            using (var Data = new ImageData(BadMagic, "flash.bin"))
                Assert.False(Plugin.DetectImage(Data));
        }
    }
}
