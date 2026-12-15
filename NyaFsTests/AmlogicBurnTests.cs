using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsAmlogic;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class AmlogicBurnTests
    {
        [Fact]
        public void Burn_Synthetic_Exposes_Items_And_Nested_Sparse()
        {
            var Sparse = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "android", "sparse-squashfs.img"));
            var Data = BuildBurn(
                ("PARTITION", "boot", Sparse),
                ("ini", "aml_sdc_burn", Encoding.ASCII.GetBytes("[common]\nerase_bootloader = 1\n")),
                ("VERIFY", "boot", Encoding.ASCII.GetBytes("sha1sum 0123456789abcdef boot\n")));

            var Image = AmlogicBurnImage.TryParse(new ImageData(Data));
            Assert.NotNull(Image);
            Assert.Equal(2u, Image.Version);
            Assert.Equal(3, Image.Items.Length);
            Assert.Equal("boot", Image.Items[0].Target);
            Assert.Equal("aml_sdc_burn", Image.Items[1].Target);

            var Plugin = new NyaFsAmlogicBurnPlugin();
            Assert.True(Plugin.DetectImage(new ImageData(Data)));
            var Children = Plugin.GetImages(new ImageData(Data));
            Assert.Equal(new[] { "boot", "aml_sdc_burn.ini", "boot.verify" },
                Children.Select(C => C.Name).ToArray());

            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsAmlogicBurnPlugin());
            Proc.Plugins.Load(new NyaFsAndroid.NyaFsSparsePlugin());
            var Blob = new BaseImageBlob();
            Assert.True(new ImagePipeline(Proc.Plugins, Blob).Load(Data, "test.burn.img"));

            var Fs = Blob.GetFilesystem();
            Assert.NotNull(Fs);
            Assert.True(Fs.Loaded);
            Assert.Equal("android-super-system",
                Encoding.ASCII.GetString(((NyaFs.Filesystem.Universal.Items.File)Fs.GetElement("hello.txt")).Content));
        }

        [Fact]
        public void Resource_Synthetic_Parses_Items()
        {
            var Data = BuildResource(("bootup", Encoding.ASCII.GetBytes("BMfake-bmp-data")));
            var Image = AmlogicResourceImage.TryParse(new ImageData(Data));

            Assert.NotNull(Image);
            Assert.Equal(1u, Image.ItemCount);
            Assert.Equal("bootup", Image.Items[0].Name);
            Assert.Equal(15u, Image.Items[0].Size);

            var Plugin = new NyaFsAmlogicResourcePlugin();
            Assert.True(Plugin.DetectImage(new ImageData(Data)));
            var Children = Plugin.GetImages(new ImageData(Data));
            Assert.Single(Children);
            Assert.Equal("bootup", Children[0].Name);
        }

        [Fact]
        public void Burn_Real_Onecloud_If_Available()
        {
            var Path = TestCorpus.Sample("onecloud", "onecloud.burn.img");
            if (!File.Exists(Path))
                return;

            var Data = File.ReadAllBytes(Path);
            var Burn = AmlogicBurnImage.TryParse(new ImageData(Data));
            Assert.NotNull(Burn);
            Assert.Equal(2u, Burn.Version);
            Assert.Equal(12, Burn.Items.Length);
            Assert.Equal("DDR", Burn.Items[0].Target);
            Assert.Equal("UBOOT_COMP", Burn.Items[1].Target);

            var Boot = Burn.Items.Single(I => I.Command == "PARTITION" && I.Target == "boot");
            var Rootfs = Burn.Items.Single(I => I.Command == "PARTITION" && I.Target == "rootfs");
            var Resource = Burn.Items.Single(I => I.Command == "PARTITION" && I.Target == "resource");
            Assert.Equal(0x02F070E0L, Boot.Size);
            Assert.Equal(0x27F51978L, Rootfs.Size);

            // boot and rootfs are Android sparse images.
            Assert.Equal(0x3A, Data[Boot.Offset]);
            Assert.Equal(0xFF, Data[Boot.Offset + 1]);
            Assert.Equal(0x26, Data[Boot.Offset + 2]);
            Assert.Equal(0xED, Data[Boot.Offset + 3]);
            Assert.Equal(0x3A, Data[Rootfs.Offset]);

            // resource is an AML_RES! image with a bootup BMP.
            var ResourceData = new ImageData(Data).Window(Resource.Offset, Resource.Size);
            var Res = AmlogicResourceImage.TryParse(ResourceData);
            Assert.NotNull(Res);
            Assert.Equal(1u, Res.ItemCount);
            Assert.Equal("bootup", Res.Items[0].Name);
            Assert.Equal((byte)'B', Res.Raw.ReadArray(Res.Items[0].DataStart, 1)[0]);
            Assert.Equal((byte)'M', Res.Raw.ReadArray(Res.Items[0].DataStart + 1, 1)[0]);

            var Plugin = new NyaFsAmlogicBurnPlugin();
            Assert.True(Plugin.DetectImage(new ImageData(Data)));
            var Names = Plugin.GetImages(new ImageData(Data)).Select(C => C.Name).ToArray();
            Assert.Contains("boot", Names);
            Assert.Contains("rootfs", Names);
            Assert.Contains("resource", Names);
            Assert.Contains("aml_sdc_burn.ini", Names);
            Assert.Contains("platform.conf", Names);
            Assert.Contains("bootloader.verify", Names);
            Assert.Contains("rootfs.verify", Names);
        }

        [Fact]
        public void Burn_Amlogic_Encrypted_Package_If_Available()
        {
            var Path = @"G:\Projects\Асик конфиг\AM1130\V1\update\aml_upgrade_package_enc.img";
            if (!File.Exists(Path))
                return;

            var Data = File.ReadAllBytes(Path);
            var Burn = AmlogicBurnImage.TryParse(new ImageData(Data));
            Assert.NotNull(Burn);
            Assert.Equal(AmlogicBurnImage.EncryptedMagic, BitConverter.ToUInt32(Data, 0));
            Assert.Equal(19, Burn.Items.Length);

            var Boot = Burn.Items.Single(I => I.Command == "PARTITION" && I.Target == "boot");
            var Recovery = Burn.Items.Single(I => I.Command == "PARTITION" && I.Target == "recovery");
            var Dtb = Burn.Items.Single(I => I.Command == "dtb" && I.Target == "meson1");
            Assert.Equal("ANDROID!", Encoding.ASCII.GetString(Data, (int)Boot.Offset, 8));
            Assert.Equal("ANDROID!", Encoding.ASCII.GetString(Data, (int)Recovery.Offset, 8));
            Assert.Equal(0x1F, Data[Dtb.Offset]);
            Assert.Equal(0x8B, Data[Dtb.Offset + 1]);

            var Plugin = new NyaFsAmlogicBurnPlugin();
            Assert.True(Plugin.DetectImage(new ImageData(Data)));
            var Names = Plugin.GetImages(new ImageData(Data)).Select(C => C.Name).ToArray();
            Assert.Contains("boot", Names);
            Assert.Contains("recovery", Names);
            Assert.Contains("meson1", Names);
            Assert.Contains("aml_sdc_burn.ini", Names);
            Assert.Contains("bootloader", Names);
        }

        [Fact]
        public void Burn_Rejects_Random()
        {
            var Random = new byte[0x4000];
            new System.Random(23).NextBytes(Random);
            Assert.False(AmlogicBurnImage.Detect(new ImageData(Random)));
            Assert.False(AmlogicResourceImage.Detect(new ImageData(Random)));
        }

        private static byte[] BuildBurn(params (string Command, string Target, byte[] Payload)[] Items)
        {
            const int Header = 0x40;
            const int Record = 0x240;
            var DataStart = Header + Items.Length * Record;
            var Total = DataStart + Items.Sum(I => I.Payload.Length);
            var Result = new byte[Total];

            WriteLe32(Result, 0, 0xEDB1F006);
            WriteLe32(Result, 4, 2);
            WriteLe32(Result, 12, (uint)Total);
            WriteLe32(Result, 24, (uint)Items.Length);

            var Position = DataStart;
            for (var I = 0; I < Items.Length; I++)
            {
                var Base = Header + I * Record;
                WriteLe32(Result, Base, (uint)I);
                WriteLe64(Result, Base + 0x10, (ulong)Position);
                WriteLe64(Result, Base + 0x18, (ulong)Items[I].Payload.Length);
                WriteAscii(Result, Base + 0x20, Items[I].Command);
                WriteAscii(Result, Base + 0x120, Items[I].Target);
                Buffer.BlockCopy(Items[I].Payload, 0, Result, Position, Items[I].Payload.Length);
                Position += Items[I].Payload.Length;
            }

            return Result;
        }

        private static byte[] BuildResource(params (string Name, byte[] Payload)[] Items)
        {
            const int Header = 0x40;
            const int Record = 0x40;
            var DataStart = Header + Items.Length * Record;
            var Total = DataStart + Items.Sum(I => I.Payload.Length);
            var Result = new byte[Total];

            WriteLe32(Result, 4, 2);
            WriteAscii(Result, 8, "AML_RES!");
            WriteLe32(Result, 16, (uint)Total);
            WriteLe32(Result, 20, (uint)Items.Length);
            WriteLe32(Result, 24, 16);

            var Position = DataStart;
            for (var I = 0; I < Items.Length; I++)
            {
                var Base = Header + I * Record;
                WriteLe32(Result, Base, 0x27051956);
                WriteLe32(Result, Base + 8, (uint)Items[I].Payload.Length);
                WriteLe32(Result, Base + 12, (uint)Position);
                WriteAscii(Result, Base + 32, Items[I].Name);
                Buffer.BlockCopy(Items[I].Payload, 0, Result, Position, Items[I].Payload.Length);
                Position += Items[I].Payload.Length;
            }

            return Result;
        }

        private static void WriteAscii(byte[] Data, int Offset, string Value)
        {
            var Bytes = Encoding.ASCII.GetBytes(Value);
            Buffer.BlockCopy(Bytes, 0, Data, Offset, Math.Min(Bytes.Length, Data.Length - Offset));
        }

        private static void WriteLe32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
            Data[Offset + 2] = (byte)(Value >> 16);
            Data[Offset + 3] = (byte)(Value >> 24);
        }

        private static void WriteLe64(byte[] Data, int Offset, ulong Value)
        {
            WriteLe32(Data, Offset, (uint)Value);
            WriteLe32(Data, Offset + 4, (uint)(Value >> 32));
        }
    }
}
