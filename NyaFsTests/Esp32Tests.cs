using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsMcuImage;
using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Xunit;

namespace NyaFsTests
{
    public class Esp32Tests
    {
        private static byte[] Pattern(int Length, params byte[] Prefix)
        {
            var Data = new byte[Length];
            for (var I = 0; I < Length; I++)
                Data[I] = (byte)((I * 23 + 3) & 0xFF);
            Buffer.BlockCopy(Prefix, 0, Data, 0, Math.Min(Prefix.Length, Length));
            return Data;
        }

        private static byte[] BuildEsp32(byte[] Seg0, byte[] Seg1, uint Entry = 0x403C0000)
        {
            using (var Stream = new MemoryStream())
            {
                var Header = new byte[24];
                Header[0] = 0xE9;
                Header[1] = 2;
                Header[2] = 2;
                Header[3] = 0x4F;
                Buffer.BlockCopy(BitConverter.GetBytes(Entry), 0, Header, 4, 4);
                Header[8] = 0xEE;
                Header[12] = 9; // ESP32-S3
                Header[17] = 0xFF;
                Header[18] = 0xFF;
                Header[23] = 1; // hash appended
                Stream.Write(Header, 0, Header.Length);

                byte Xor = 0xEF;
                foreach (var Seg in new[] { (Addr: 0x3C130020u, Data: Seg0), (Addr: 0x40370000u, Data: Seg1) })
                {
                    var SegHead = new byte[8];
                    Buffer.BlockCopy(BitConverter.GetBytes(Seg.Addr), 0, SegHead, 0, 4);
                    Buffer.BlockCopy(BitConverter.GetBytes((uint)Seg.Data.Length), 0, SegHead, 4, 4);
                    Stream.Write(SegHead, 0, 8);
                    foreach (var B in Seg.Data)
                        Xor ^= B;
                    Stream.Write(Seg.Data, 0, Seg.Data.Length);
                    var Pad = (4 - (Seg.Data.Length & 3)) & 3;
                    if (Pad > 0)
                        Stream.Write(new byte[Pad], 0, Pad);
                }

                var Pos = Stream.Position;
                var HashStart = (Pos + 16) & ~15L;
                if (HashStart - 1 > Pos)
                    Stream.Write(new byte[HashStart - 1 - Pos], 0, (int)(HashStart - 1 - Pos));
                Stream.WriteByte(Xor);
                var BeforeHash = Stream.ToArray();
                var Hash = SHA256.HashData(BeforeHash);
                Stream.Write(Hash, 0, Hash.Length);
                return Stream.ToArray();
            }
        }

        private static ImageNode Inspect(string Name, byte[] Data, CompositeImagePlugin Plugin)
        {
            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(Plugin);
            return new ImageInspector(Proc.Plugins).Inspect(Name, Data, Name);
        }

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
                var Full = Path.Combine(Root, "private", "vendor-raw", Name);
                if (File.Exists(Full))
                    return Full;
            }
            return null;
        }

        [Fact]
        public void Esp32_Synthetic_RoundTrip_And_Plugin()
        {
            var S0 = Pattern(0x100, (byte)0x12, 0, 0, 0xEA);
            var S1 = Pattern(0x80, (byte)0x50, (byte)0x00);
            var Image = BuildEsp32(S0, S1);

            var Parsed = Esp32Image.TryParse(Image);
            Assert.NotNull(Parsed);
            Assert.Equal(2, Parsed.Segments.Length);
            Assert.Equal(0x403C0000u, Parsed.EntryAddress);
            Assert.Equal(9, Parsed.ChipId);
            Assert.True(Parsed.ChecksumValid);
            Assert.True(Parsed.HashValid);
            Assert.Equal(0x3C130020u, Parsed.Segments[0].LoadAddress);
            Assert.Equal(S0.Length, Parsed.Segments[0].Size);

            var Plugin = new NyaFsEsp32Plugin();
            var Children = Plugin.GetImages(new ImageData(Image));
            Assert.Equal(2, Children.Length);
            Assert.Equal("segment0_0x3c130020.bin", Children[0].Name);
            Assert.Equal(S0, Children[0].Open().Materialize());
            Assert.Equal(S1, Children[1].Open().Materialize());

            var Node = Inspect("firmware.bin", Image, Plugin);
            Assert.Equal("esp32", Node.Format);
            Assert.Equal(2, Node.Children.Count);
            Assert.Null(Esp32Image.TryParse(new byte[0x40]));
        }

        [Fact]
        public void Esp32_Merged_Image_Finds_Nested_App()
        {
            var Boot = BuildEsp32(Pattern(0x40, (byte)0x11), Pattern(0x20, (byte)0x22), 0x403C0000);
            var AppSeg0 = Pattern(0x100, (byte)0x33);
            var AppSeg1 = Pattern(0x40, (byte)0x44);
            var App = BuildEsp32(AppSeg0, AppSeg1, 0x40370000);
            var Merged = new byte[0x1000 + App.Length];
            Buffer.BlockCopy(Boot, 0, Merged, 0, Boot.Length);
            Buffer.BlockCopy(App, 0, Merged, 0x1000, App.Length);

            var Parsed = Esp32Image.TryParse(Merged);
            Assert.NotNull(Parsed);
            Assert.Equal(2, Parsed.Segments.Length);
            var Plugin = new NyaFsEsp32Plugin();
            var Children = Plugin.GetImages(new ImageData(Merged));
            Assert.Equal(3, Children.Length);
            Assert.Equal("image@0x1000", Children[2].Name);
            Assert.Equal(App.Length, Children[2].Size);
            Assert.Equal((byte)0xE9, Children[2].Open().ReadByte(0));
        }

        [Fact]
        public void Esp32_Real_InkTavla_Firmware_IfAvailable()
        {
            var FirmwarePath = Sample("inktavla-firmware.bin");
            if (FirmwarePath == null)
                return;

            var Raw = File.ReadAllBytes(FirmwarePath);
            var Parsed = Esp32Image.TryParse(Raw);
            Assert.NotNull(Parsed);
            Assert.Equal(6, Parsed.Segments.Length);
            Assert.Equal(0x40375EDCu, Parsed.EntryAddress);
            Assert.Equal(9, Parsed.ChipId);
            Assert.True(Parsed.ChecksumValid);
            Assert.True(Parsed.HashValid);
            Assert.Equal(new long[] { 0x9F248, 0xDA8, 0x1269C8, 0x4E4C, 0x12E30, 0x20 },
                Parsed.Segments.Select(S => S.Size).ToArray());
            Assert.Equal("41f37a842ae395b49d37a6e628155b311349c4b2ad836e98c1c291a03f62f945",
                Convert.ToHexString(Parsed.Sha256).ToLowerInvariant());

            var Plugin = new NyaFsEsp32Plugin();
            var Children = Plugin.GetImages(new ImageData(Raw));
            Assert.Equal(6, Children.Length);
            Assert.Equal(0x9F248, Children[0].Size);
            var Node = Inspect("firmware.bin", Raw, Plugin);
            Assert.Equal("esp32", Node.Format);

            var FullPath = Sample("inktavla-firmware-full.bin");
            if (FullPath != null)
            {
                var Full = File.ReadAllBytes(FullPath);
                var Boot = Esp32Image.TryParse(Full);
                Assert.NotNull(Boot);
                Assert.Equal(3, Boot.Segments.Length);
                Assert.Equal(0x403C88A4u, Boot.EntryAddress);
                Assert.Equal(new long[] { 0x1120, 0xC00, 0x30A0 }, Boot.Segments.Select(S => S.Size).ToArray());
                var FullChildren = Plugin.GetImages(new ImageData(Full));
                Assert.Equal(4, FullChildren.Length);
                Assert.Equal("image@0x10000", FullChildren[3].Name);
                Assert.Equal(Raw.Length, FullChildren[3].Size);
                var App = Esp32Image.TryParse(FullChildren[3].Open(), 0, out _);
                Assert.NotNull(App);
                Assert.Equal(6, App.Segments.Length);
                Assert.Equal(0x40375EDCu, App.EntryAddress);
            }
        }
    }
}
