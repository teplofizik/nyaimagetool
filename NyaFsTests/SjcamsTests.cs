using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsAllwinner;
using NyaFsNovatek;
using System;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class SjcamsTests
    {
        private static string Sample(string Name)
        {
            var File = Path.Combine(TestCorpus.Sample("sjcam"), Name);
            return System.IO.File.Exists(File) ? File : null;
        }

        [Fact]
        public void Egon_Parses_Allwinner_FullImg_If_Available()
        {
            var Path = Sample("full_img.fex");
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            var Egon = EgonImage.TryParse(new ImageData(Data));
            Assert.NotNull(Egon);
            Assert.Equal(0x4000u, Egon.Boot0Length);

            var Boot0 = Egon.Partitions.FirstOrDefault(P => P.Name == "boot0");
            var Boot = Egon.Partitions.Single(P => P.Name == "boot");
            var Rootfs = Egon.Partitions.Single(P => P.Name == "rootfs");
            Assert.Null(Boot0); // boot0 is the eGON header itself, not a child
            Assert.Equal(0x40000, Boot.Offset);
            Assert.Equal("ANDROID!", Encoding.ASCII.GetString(Data, (int)Boot.Offset, 8));
            Assert.Equal("hsqs", Encoding.ASCII.GetString(Data, (int)Rootfs.Offset, 4));

            var Plugin = new NyaFsEgonPlugin();
            Assert.True(Plugin.DetectImage(new ImageData(Data)));
            var Names = Plugin.GetImages(new ImageData(Data)).Select(C => C.Name).ToArray();
            Assert.DoesNotContain("boot0", Names);
            Assert.Contains("boot", Names);
            Assert.Contains("rootfs", Names);
            Assert.Contains("data", Names);
        }

        [Fact]
        public void Egon_Is_Detected_Inside_ImagEWTY()
        {
            var Path = Sample("allwinner.img");
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsAllwinnerCompositeImagePlugin());
            Proc.Plugins.Load(new NyaFsEgonPlugin());
            Proc.Plugins.Load(new NyaFsNovatek.NyaFsBcl1Plugin());

            var Root = new ImageInspector(Proc.Plugins).Inspect("allwinner.img", Data, "allwinner.img");
            var Full = Root.Children.Single(C => C.Name == "full_img.fex");
            Assert.Equal("egon", Full.Format);
            Assert.Contains(Full.Children, C => C.Name == "rootfs");
        }

        [Fact]
        public void Bcl1_Decompresses_Real_Firmware_If_Available()
        {
            var Path = Sample("SJCAM001.bin");
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            var Firmware = Bcl1Image.TryParse(new ImageData(Data));
            Assert.NotNull(Firmware);
            Assert.Equal(5357316u, Firmware.UncompressedSize);
            Assert.Equal(2731132u, Firmware.CompressedSize);

            var Plain = Firmware.Decompress();
            Assert.NotNull(Plain);
            Assert.Equal(5357316, Plain.Length);

            var Plugin = new NyaFsBcl1Plugin();
            Assert.True(Plugin.DetectImage(new ImageData(Data)));
            var Children = Plugin.GetImages(new ImageData(Data));
            Assert.Single(Children);
            Assert.Equal("firmware.bin", Children[0].Name);
        }

        [Fact]
        public void Bcl1_Decompresses_Literals()
        {
            var Payload = Encoding.ASCII.GetBytes("SJCAM-BCL1-TEST-PAYLOAD");
            var Compressed = new byte[1 + Payload.Length];
            Compressed[0] = 0xFF; // escape
            Buffer.BlockCopy(Payload, 0, Compressed, 1, Payload.Length);

            var Data = new byte[0x10 + Compressed.Length];
            Encoding.ASCII.GetBytes("BCL1").CopyTo(Data, 0);
            WriteBe16(Data, 4, 0x1234);
            WriteBe16(Data, 6, 9);
            WriteBe32(Data, 8, (uint)Payload.Length);
            WriteBe32(Data, 12, (uint)Compressed.Length);
            Buffer.BlockCopy(Compressed, 0, Data, 0x10, Compressed.Length);

            var Firmware = Bcl1Image.TryParse(new ImageData(Data));
            Assert.NotNull(Firmware);
            Assert.Equal(Payload, Firmware.Decompress());
        }

        [Fact]
        public void Egon_Android_Boot_Dtb_Only_Counted_For_V2()
        {
            var Data = new byte[0x40000 + 0x4000];
            Encoding.ASCII.GetBytes("eGON.BT0").CopyTo(Data, 4);
            WriteLe32(Data, 0x10, 0x1000);

            const int BootOffset = 0x40000;
            Encoding.ASCII.GetBytes("ANDROID!").CopyTo(Data, BootOffset);
            WriteLe32(Data, BootOffset + 8, 0x100);   // kernel
            WriteLe32(Data, BootOffset + 16, 0x80);   // ramdisk
            WriteLe32(Data, BootOffset + 36, 2048);   // page

            WriteLe32(Data, BootOffset + 40, 1);      // header v1: 0x28 is not a dtb size
            var V1 = EgonImage.TryParse(new ImageData(Data));
            Assert.NotNull(V1);
            Assert.Equal(3 * 2048, V1.Partitions.Single(P => P.Name == "boot").Size);

            WriteLe32(Data, BootOffset + 40, 2);      // header v2: dtb_size at 0x670
            WriteLe32(Data, BootOffset + 0x670, 0x200);
            var V2 = EgonImage.TryParse(new ImageData(Data));
            Assert.NotNull(V2);
            Assert.Equal(4 * 2048, V2.Partitions.Single(P => P.Name == "boot").Size);
        }

        [Fact]
        public void Egon_And_Bcl1_Reject_Random()
        {
            var Random = new byte[0x4000];
            new System.Random(29).NextBytes(Random);
            Assert.False(EgonImage.Detect(new ImageData(Random)));
            Assert.False(Bcl1Image.Detect(new ImageData(Random)));
        }

        private static void WriteLe32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
            Data[Offset + 2] = (byte)(Value >> 16);
            Data[Offset + 3] = (byte)(Value >> 24);
        }

        private static void WriteBe16(byte[] Data, int Offset, ushort Value)
        {
            Data[Offset] = (byte)(Value >> 8);
            Data[Offset + 1] = (byte)Value;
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
