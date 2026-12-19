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
    public class UbootMkimageTests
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
        public void Imx_V1_And_V2_Mkimage_Images_Expose_Padded_Payload()
        {
            var V1Bytes = Fixture("imx-v1.imx.gz");
            Assert.Equal(7168, V1Bytes.Length);
            var V1 = ImxImage.TryParse(V1Bytes);
            Assert.NotNull(V1);
            Assert.True(V1.Correct);
            Assert.Equal(1, V1.Version);
            Assert.Equal(0x87800000u, V1.EntryPoint);
            Assert.Equal(0x877ff000u, V1.LoadAddress);
            Assert.Equal(0xC00L, V1.PayloadOffset);
            Assert.Equal(0xB1u, V1.Barker);
            Assert.Equal(0x877ff414u, V1.DcdPtrPtr);
            Assert.Equal(4096, V1.Payload.Length);
            AssertPayloadText(V1.Payload);

            var V1Plugin = new NyaFsImxImagePlugin();
            using (var Data = new ImageData(V1Bytes, "u-boot-v1.imx"))
            {
                Assert.True(V1Plugin.DetectImage(Data));
                var Options = V1Plugin.ReadOptions(Data).ToDictionary(P => P.Key, P => P.Value);
                Assert.Equal("1", Options["version"]);
                Assert.Equal("0x87800000", Options["entry-point"]);
                Assert.Equal("0x877ff000", Options["load-address"]);
                Assert.Equal("3072", Options["payload-offset"]);
                Assert.Equal("4096", Options["payload-size"]);
                Assert.Equal("0x877ff414", Options["dcd-pointer-pointer"]);
                Assert.Equal("0xb1", Options["barker"]);
                var Child = Assert.Single(V1Plugin.GetImages(Data));
                Assert.Equal("payload", Child.Name);
                Assert.Equal(3072L, Child.Offset);
                Assert.Equal(4096L, Child.Size);
                using (var Payload = Child.Open())
                    AssertPayloadText(Payload.ReadArray(0, 18));
            }

            var V2Bytes = Fixture("imx-v2.imx.gz");
            Assert.Equal(7168, V2Bytes.Length);
            var V2 = ImxImage.TryParse(V2Bytes);
            Assert.NotNull(V2);
            Assert.Equal(2, V2.Version);
            Assert.Equal(0x87800000u, V2.EntryPoint);
            Assert.Equal(0x877ff000u, V2.LoadAddress);
            Assert.Equal(0xC00L, V2.PayloadOffset);
            Assert.Equal(0x877ff400u, V2.Self);
            Assert.Equal(0x877ff420u, V2.BootDataPtr);
            Assert.Equal(0x2000u, V2.BootDataSize);
            Assert.False(V2.Plugin);
            Assert.Equal(4096, V2.Payload.Length);
            AssertPayloadText(V2.Payload);

            var V2Plugin = new NyaFsImxImagePlugin();
            using (var Data = new ImageData(V2Bytes, "u-boot-v2.imx"))
            {
                Assert.True(V2Plugin.DetectImage(Data));
                var Options = V2Plugin.ReadOptions(Data).ToDictionary(P => P.Key, P => P.Value);
                Assert.Equal("2", Options["version"]);
                Assert.Equal("0x877ff400", Options["ivt-self"]);
                Assert.Equal("0x877ff420", Options["boot-data-pointer"]);
                Assert.Equal("8192", Options["boot-data-size"]);
                Assert.Equal("3072", Options["payload-offset"]);
                Assert.Contains("i.MX image V2", V2Plugin.ReadDescription(Data));
                var Child = Assert.Single(V2Plugin.GetImages(Data));
                Assert.Equal(3072L, Child.Offset);
                using (var Payload = Child.Open())
                    AssertPayloadText(Payload.ReadArray(0, 18));
            }

            var Truncated = V2Bytes.Take(0x100).ToArray();
            Assert.Null(ImxImage.TryParse(Truncated));
        }

        [Fact]
        public void Kwb_V0_And_V1_Mkimage_Images_Validate_Checksums_And_Expose_Payload()
        {
            foreach (var Case in new[]
            {
                (Fixture: "kwb-v0.kwb.gz", Version: 0),
                (Fixture: "kwb-v1.kwb.gz", Version: 1)
            })
            {
                var Bytes = Fixture(Case.Fixture);
                Assert.Equal(4096, Bytes.Length);
                var Img = KwbImage.TryParse(Bytes);
                Assert.NotNull(Img);
                Assert.True(Img.Correct);
                Assert.Equal(Case.Version, Img.Version);
                Assert.Equal("spi", Img.BootMode);
                Assert.Equal(0x5Au, Img.BlockId);
                Assert.Equal(4024u, Img.BlockSize);
                Assert.Equal(4020u, Img.DataSize);
                Assert.Equal(32L, Img.DataOffset);
                Assert.Equal(32u, Img.HeaderSize);
                Assert.True(Img.HeaderChecksumValid);
                Assert.True(Img.DataChecksumValid);
                Assert.Equal(4020, Img.Payload.Length);
                AssertPayloadText(Img.Payload);

                var Plugin = new NyaFsKwbImagePlugin();
                using (var Data = new ImageData(Bytes, "u-boot.kwb"))
                {
                    Assert.True(Plugin.DetectImage(Data));
                    var Options = Plugin.ReadOptions(Data).ToDictionary(P => P.Key, P => P.Value);
                    Assert.Equal(Case.Version.ToString(), Options["version"]);
                    Assert.Equal("spi", Options["boot-mode"]);
                    Assert.Equal("32", Options["data-offset"]);
                    Assert.Equal("4020", Options["data-size"]);
                    Assert.Equal("true", Options["header-checksum-valid"]);
                    Assert.Equal("true", Options["data-checksum-valid"]);
                    Assert.Contains($"MVEBU V{Case.Version}", Plugin.ReadDescription(Data));
                    var Child = Assert.Single(Plugin.GetImages(Data));
                    Assert.Equal("payload", Child.Name);
                    Assert.Equal(32L, Child.Offset);
                    Assert.Equal(4020L, Child.Size);
                    using (var Payload = Child.Open())
                        AssertPayloadText(Payload.ReadArray(0, 18));
                }
            }

            var CorruptedData = Fixture("kwb-v0.kwb.gz");
            CorruptedData[32] ^= 0x01;
            Assert.Null(KwbImage.TryParse(CorruptedData));

            var CorruptedHeader = Fixture("kwb-v0.kwb.gz");
            CorruptedHeader[0x1F] ^= 0x02;
            var HeaderBad = KwbImage.TryParse(CorruptedHeader);
            Assert.NotNull(HeaderBad);
            Assert.False(HeaderBad.HeaderChecksumValid);
        }

        [Fact]
        public void SocFpga_V0_And_V1_Mkimage_Images_Validate_Crc_And_Header()
        {
            var V0Bytes = Fixture("socfpga-v0.sfp.gz");
            Assert.Equal(4032, V0Bytes.Length);
            var V0 = SocFpgaImage.TryParse(V0Bytes);
            Assert.NotNull(V0);
            Assert.True(V0.Correct);
            Assert.Equal(0, V0.Version);
            Assert.Equal(0xFC0u, V0.ProgramLength);
            Assert.Equal(0x1E8, V0.HeaderChecksum);
            Assert.True(V0.HeaderChecksumValid);
            Assert.True(V0.CrcValid);
            Assert.Equal(4028, V0.Payload.Length);
            AssertPayloadText(V0.Payload);

            var V0Plugin = new NyaFsSocFpgaImagePlugin();
            using (var Data = new ImageData(V0Bytes, "u-boot-v0.sfp"))
            {
                Assert.True(V0Plugin.DetectImage(Data));
                var Options = V0Plugin.ReadOptions(Data).ToDictionary(P => P.Key, P => P.Value);
                Assert.Equal("0", Options["version"]);
                Assert.Equal("4032", Options["program-length"]);
                Assert.Equal("0x1e8", Options["header-checksum"]);
                Assert.Equal("true", Options["header-checksum-valid"]);
                Assert.Equal("true", Options["crc-valid"]);
                Assert.Contains("CycloneV/ArriaV", V0Plugin.ReadDescription(Data));
                var Child = Assert.Single(V0Plugin.GetImages(Data));
                Assert.Equal("payload", Child.Name);
                Assert.Equal(4028L, Child.Size);
                using (var Payload = Child.Open())
                    AssertPayloadText(Payload.ReadArray(0, 18));
            }

            var V1Bytes = Fixture("socfpga-v1.sfp.gz");
            var V1 = SocFpgaImage.TryParse(V1Bytes);
            Assert.NotNull(V1);
            Assert.Equal(1, V1.Version);
            Assert.Equal(20, V1.HeaderSize);
            Assert.Equal(0xFC0u, V1.ProgramLength);
            Assert.Equal(0x100u, V1.EntryOffset);
            Assert.Equal(0x1DA, V1.HeaderChecksum);
            Assert.True(V1.HeaderChecksumValid);
            Assert.True(V1.CrcValid);
            AssertPayloadText(V1.Payload);

            var V1Plugin = new NyaFsSocFpgaImagePlugin();
            using (var Data = new ImageData(V1Bytes, "u-boot-v1.sfp"))
            {
                Assert.True(V1Plugin.DetectImage(Data));
                var Options = V1Plugin.ReadOptions(Data).ToDictionary(P => P.Key, P => P.Value);
                Assert.Equal("0x00000100", Options["entry-offset"]);
                Assert.Equal("20", Options["header-size"]);
                Assert.Contains("Arria10", V1Plugin.ReadDescription(Data));
            }

            var BadCrc = (byte[])V0Bytes.Clone();
            BadCrc[4031] ^= 0x01;
            var BadCrcImage = SocFpgaImage.TryParse(BadCrc);
            Assert.NotNull(BadCrcImage);
            Assert.False(BadCrcImage.CrcValid);
            using (var Data = new ImageData(BadCrc, "bad.sfp"))
            {
                var Plugin = new NyaFsSocFpgaImagePlugin();
                var Options = Plugin.ReadOptions(Data).ToDictionary(P => P.Key, P => P.Value);
                Assert.Equal("false", Options["crc-valid"]);
            }

            var BadHeader = (byte[])V0Bytes.Clone();
            BadHeader[0x40 + 8] = 1;
            var BadHeaderImage = SocFpgaImage.TryParse(BadHeader);
            Assert.NotNull(BadHeaderImage);
            Assert.False(BadHeaderImage.HeaderChecksumValid);
        }

        [Fact]
        public void Omap_And_Gp_Mkimage_Images_Expose_Payload()
        {
            var OmapBytes = Fixture("omapimage.omap.gz");
            Assert.Equal(4538, OmapBytes.Length);
            var Omap = OmapImage.TryParse(OmapBytes);
            Assert.NotNull(Omap);
            Assert.True(Omap.Correct);
            Assert.Equal(0x0FBAu, Omap.GpSize);
            Assert.Equal(0x402F0400u, Omap.LoadAddress);
            Assert.Equal(0xC0C0C0C1u, Omap.SectionKey);
            Assert.Equal("CHSETTINGS", Omap.SectionName);
            Assert.Equal(4018, Omap.Payload.Length);
            AssertPayloadText(Omap.Payload);

            var OmapPlugin = new NyaFsOmapImagePlugin();
            using (var Data = new ImageData(OmapBytes, "spl.omap"))
            {
                Assert.True(OmapPlugin.DetectImage(Data));
                var Options = OmapPlugin.ReadOptions(Data).ToDictionary(P => P.Key, P => P.Value);
                Assert.Equal("CHSETTINGS", Options["section-name"]);
                Assert.Equal("520", Options["payload-offset"]);
                Assert.Equal("4018", Options["payload-size"]);
                Assert.Equal("0x402f0400", Options["load-address"]);
                Assert.Contains("OMAP GP image", OmapPlugin.ReadDescription(Data));
                var Child = Assert.Single(OmapPlugin.GetImages(Data));
                Assert.Equal(520L, Child.Offset);
                Assert.Equal(4018L, Child.Size);
                using (var Payload = Child.Open())
                    AssertPayloadText(Payload.ReadArray(0, 18));
            }

            var GpBytes = Fixture("gpimage.gp.gz");
            Assert.Equal(4026, GpBytes.Length);
            var Gp = GpImage.TryParse(GpBytes);
            Assert.NotNull(Gp);
            Assert.True(Gp.Correct);
            Assert.Equal(4018u, Gp.Size);
            Assert.Equal(0x0C100000u, Gp.LoadAddress);
            Assert.Equal(4018, Gp.Payload.Length);
            AssertPayloadText(Gp.Payload);

            var GpPlugin = new NyaFsGpImagePlugin();
            using (var Data = new ImageData(GpBytes, "spl.gp"))
            {
                Assert.True(GpPlugin.DetectImage(Data));
                var Options = GpPlugin.ReadOptions(Data).ToDictionary(P => P.Key, P => P.Value);
                Assert.Equal("4018", Options["payload-size"]);
                Assert.Equal("0x0c100000", Options["load-address"]);
                Assert.Contains("Keystone GP image", GpPlugin.ReadDescription(Data));
                var Child = Assert.Single(GpPlugin.GetImages(Data));
                Assert.Equal(8L, Child.Offset);
                Assert.Equal(4018L, Child.Size);
                using (var Payload = Child.Open())
                    AssertPayloadText(Payload.ReadArray(0, 18));
            }

            var BadGp = (byte[])GpBytes.Clone();
            BadGp[0] ^= 0x01;
            Assert.Null(GpImage.TryParse(BadGp));
        }

        [Fact]
        public void Uboot_Mkimage_Plugins_Are_Detected_By_ImageInspector()
        {
            foreach (var Case in new (string Name, string Fixture, CompositeImagePluginAdapter Plugin, string Format)[]
            {
                ("imx", "imx-v2.imx.gz", new CompositeImagePluginAdapter(new NyaFsImxImagePlugin()), "imx"),
                ("kwb", "kwb-v0.kwb.gz", new CompositeImagePluginAdapter(new NyaFsKwbImagePlugin()), "kwb"),
                ("socfpga", "socfpga-v0.sfp.gz", new CompositeImagePluginAdapter(new NyaFsSocFpgaImagePlugin()), "socfpga"),
                ("omap", "omapimage.omap.gz", new CompositeImagePluginAdapter(new NyaFsOmapImagePlugin()), "omapimage"),
                ("gp", "gpimage.gp.gz", new CompositeImagePluginAdapter(new NyaFsGpImagePlugin()), "gpimage")
            })
            {
                var Bytes = Fixture(Case.Fixture);
                var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
                Case.Plugin.Load(Proc);
                var Tree = new ImageInspector(Proc.Plugins).Inspect(Case.Name, Bytes, Case.Name);
                Assert.Equal(Case.Format, Tree.Format);
                var Child = Assert.Single(Tree.Children);
                Assert.Equal("payload", Child.Name);
            }
        }

        private sealed class CompositeImagePluginAdapter
        {
            private readonly NyaFs.ImageFormat.Plugins.Base.CompositeImagePlugin Plugin;
            public CompositeImagePluginAdapter(NyaFs.ImageFormat.Plugins.Base.CompositeImagePlugin Plugin) { this.Plugin = Plugin; }
            public void Load(ImageProcessor Proc) => Proc.Plugins.Load(Plugin);
        }
    }
}
