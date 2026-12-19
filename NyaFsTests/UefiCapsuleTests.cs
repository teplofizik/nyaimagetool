using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsUefi;
using Xunit;

namespace NyaFsTests
{
    public class UefiCapsuleTests
    {
        private static byte[] ReadGzip(string Relative)
        {
            var Path = System.IO.Path.Combine(AppContext.BaseDirectory, Relative);
            using (var Input = new GZipStream(File.OpenRead(Path), CompressionMode.Decompress))
            using (var Memory = new MemoryStream())
            {
                Input.CopyTo(Memory);
                return Memory.ToArray();
            }
        }

        private static byte[] Fixture(string Name) =>
            ReadGzip(System.IO.Path.Combine("Fixtures", "ueficapsule", Name));

        private static NyaFs.ImageFormat.ImageNode Search(NyaFs.ImageFormat.ImageNode Node, string Format)
        {
            if (Node.Format == Format)
                return Node;
            foreach (var Child in Node.Children)
            {
                var Found = Search(Child, Format);
                if (Found != null)
                    return Found;
            }
            return null;
        }

        [Fact]
        public void Fmp_Capsule_Parses_Embedded_Driver_And_Payload_Items()
        {
            var Bytes = Fixture("fmp-capsule.cap.gz");
            var Capsule = UefiCapsuleImage.TryParse(Bytes);
            Assert.NotNull(Capsule);
            Assert.True(Capsule.Correct);
            Assert.Equal("fmp", Capsule.Kind);
            Assert.Equal(UefiCapsuleImage.FmpCapsuleGuid, Capsule.CapsuleGuid);
            Assert.Equal(32u, Capsule.HeaderSize);
            Assert.Equal(0x00010000u, Capsule.Flags);
            Assert.Equal((uint)Bytes.Length, Capsule.ImageSize);
            Assert.Equal(1u, Capsule.FmpVersion);
            Assert.Equal(1, Capsule.EmbeddedDriverCount);
            Assert.Equal(2, Capsule.PayloadItemCount);
            Assert.Equal(3, Capsule.Children.Count);

            var Driver = Capsule.Children.Single(C => C.IsDriver);
            Assert.Equal("driver_0.bin", Driver.Name);
            Assert.Equal(64L, Driver.Offset);
            Assert.Equal(20L, Driver.Length);

            var First = Capsule.Children.Single(C => !C.IsDriver && C.ImageIndex == 1);
            Assert.Equal("aaaaaaaa-1111-2222-3333-444444444444", First.TypeGuid);
            Assert.True(First.Authenticated);
            Assert.Equal(0x1122334455667788ul, First.MonotonicCount);
            Assert.True(First.HasPayloadHeader);
            Assert.Equal(0x01020304u, First.FwVersion);
            Assert.Equal(0x00000100u, First.LowestSupportedVersion);
            Assert.Equal(1ul, First.CapsuleSupport);
            Assert.Equal(11u, First.VendorCodeSize);
            var InnerFv = new byte[First.Length];
            Array.Copy(Bytes, First.Offset, InnerFv, 0, InnerFv.Length);
            var Fv = UefiFirmwareImage.TryParse(InnerFv);
            Assert.NotNull(Fv);
            Assert.Equal(2, Fv.Volumes.Length);
            Assert.Equal(8, Fv.FileCount);

            var Second = Capsule.Children.Single(C => !C.IsDriver && C.ImageIndex == 2);
            Assert.Equal("bbbbbbbb-2222-3333-4444-555555555555", Second.TypeGuid);
            Assert.False(Second.Authenticated);
            Assert.False(Second.HasPayloadHeader);
            Assert.Equal(0ul, Second.CapsuleSupport);
            var SecondData = Encoding.ASCII.GetString(Bytes, (int)Second.Offset, (int)Second.Length);
            Assert.Equal("SECOND-PAYLOAD-DATA", SecondData);

            var Plugin = new NyaFsUefiCapsulePlugin();
            using (var Data = new ImageData(Bytes, "fmp.cap"))
            {
                Assert.True(Plugin.DetectImage(Data));
                var Options = Plugin.ReadOptions(Data).ToDictionary(P => P.Key, P => P.Value);
                Assert.Equal("fmp", Options["type"]);
                Assert.Equal(UefiCapsuleImage.FmpCapsuleGuid, Options["capsule-guid"]);
                Assert.Equal("1", Options["fmp-version"]);
                Assert.Equal("1", Options["embedded-drivers"]);
                Assert.Equal("2", Options["payload-items"]);
                Assert.Contains("auth=yes", Options["item1"]);
                Assert.Contains("fmp-payload=yes", Options["item1"]);
                Assert.Contains("fw=0x01020304", Options["item1"]);
                Assert.Contains("FMP capsule", Plugin.ReadDescription(Data));
                var Children = Plugin.GetImages(Data);
                Assert.Equal(3, Children.Length);
                var DriverChild = Children.Single(C => C.Name == "driver_0.bin");
                using (var DriverData = DriverChild.Open())
                    Assert.Equal("EMBEDDED-DRIVER-TEST", Encoding.ASCII.GetString(DriverData.ReadArray(0, 20)));
                var FirstChild = Children.Single(C => C.Name.StartsWith("image_1_"));
                using (var PayloadData = FirstChild.Open())
                {
                    var Content = PayloadData.Materialize();
                    Assert.NotNull(UefiFirmwareImage.TryParse(Content));
                }
                var SecondChild = Children.Single(C => C.Name.StartsWith("image_2_"));
                using (var PayloadData = SecondChild.Open())
                    Assert.Equal("SECOND-PAYLOAD-DATA", Encoding.ASCII.GetString(
                        PayloadData.ReadArray(0, (int)SecondChild.Size)));

                var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
                Proc.Plugins.Load(Plugin);
                Proc.Plugins.Load(new UefiFirmwarePlugin());
                var Tree = new ImageInspector(Proc.Plugins).Inspect("fmp.cap", Bytes, "fmp.cap");
                Assert.Equal("uefi-capsule", Tree.Format);
                Assert.Equal(3, Tree.Children.Count);
                Assert.NotNull(Search(Tree, "uefi-fv"));
            }
        }

        [Fact]
        public void Ux_And_Generic_Capsules_Expose_Display_And_Payload()
        {
            var UxBytes = Fixture("ux-capsule.cap.gz");
            var Ux = UefiCapsuleImage.TryParse(UxBytes);
            Assert.NotNull(Ux);
            Assert.Equal("ux", Ux.Kind);
            Assert.Equal(28u, Ux.HeaderSize);
            Assert.Equal(0u, Ux.Flags);
            Assert.Equal(1, Ux.DisplayVersion);
            Assert.Equal(0, Ux.DisplayImageType);
            Assert.Equal(0u, Ux.DisplayMode);
            Assert.Equal(10u, Ux.DisplayOffsetX);
            Assert.Equal(20u, Ux.DisplayOffsetY);
            var DisplayChild = Assert.Single(Ux.Children);
            Assert.Equal("display.bmp", DisplayChild.Name);
            Assert.Equal("BMUX-BMP-DATA", Encoding.ASCII.GetString(UxBytes,
                (int)DisplayChild.Offset, (int)DisplayChild.Length));

            var UxPlugin = new NyaFsUefiCapsulePlugin();
            using (var Data = new ImageData(UxBytes, "ux.cap"))
            {
                Assert.True(UxPlugin.DetectImage(Data));
                var Options = UxPlugin.ReadOptions(Data).ToDictionary(P => P.Key, P => P.Value);
                Assert.Equal("ux", Options["type"]);
                Assert.Equal("0", Options["display-mode"]);
                Assert.Equal("10", Options["display-offset-x"]);
                Assert.Equal("20", Options["display-offset-y"]);
                Assert.Contains("Windows UX", UxPlugin.ReadDescription(Data));
                var Child = Assert.Single(UxPlugin.GetImages(Data));
                Assert.Equal("display.bmp", Child.Name);
                Assert.Equal(13L, Child.Size);
            }

            var GenericBytes = Fixture("generic-capsule.cap.gz");
            var Generic = UefiCapsuleImage.TryParse(GenericBytes);
            Assert.NotNull(Generic);
            Assert.Equal("generic", Generic.Kind);
            Assert.Equal(UefiCapsuleImage.GenericCapsuleGuid, Generic.CapsuleGuid);
            Assert.Equal(28u, Generic.HeaderSize);
            var GenericChild = Assert.Single(Generic.Children);
            Assert.Equal("payload", GenericChild.Name);
            Assert.Equal("GENERIC-CAPSULE-BODY", Encoding.ASCII.GetString(GenericBytes,
                (int)GenericChild.Offset, (int)GenericChild.Length));

            var GenericPlugin = new NyaFsUefiCapsulePlugin();
            using (var Data = new ImageData(GenericBytes, "generic.cap"))
            {
                Assert.True(GenericPlugin.DetectImage(Data));
                var Options = GenericPlugin.ReadOptions(Data).ToDictionary(P => P.Key, P => P.Value);
                Assert.Equal("generic", Options["type"]);
                Assert.Equal("0x00010000", Options["flags"]);
                Assert.Contains("generic capsule", GenericPlugin.ReadDescription(Data));
                var Child = Assert.Single(GenericPlugin.GetImages(Data));
                Assert.Equal("payload", Child.Name);
            }

            var Bad = (byte[])UxBytes.Clone();
            Bad[16] = (byte)(UxBytes.Length + 1); // HeaderSize > file size
            Bad[17] = 0; Bad[18] = 0; Bad[19] = 0;
            Assert.Null(UefiCapsuleImage.TryParse(Bad));
        }
    }
}
