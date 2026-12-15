using System;
using System.Text;
using NyaFs.ImageFormat;
using NyaFsFlashLayout;
using NyaFsFlashLayout.Types;
using Xunit;

namespace NyaFsTests
{
    public class FlashLayoutTests
    {
        private const int ImageSize = 8 * 1024 * 1024;

        private static void WriteAscii(byte[] Data, int Offset, string Text)
        {
            var Bytes = Encoding.ASCII.GetBytes(Text);
            Buffer.BlockCopy(Bytes, 0, Data, Offset, Bytes.Length);
            Data[Offset + Bytes.Length] = 0;
        }

        private static void WriteIngenicHeader(byte[] Data)
        {
            Data[0] = 0x06;
            Data[1] = 0x05;
            Data[2] = 0x04;
            Data[3] = 0x03;
            Data[4] = 0x02;
            Data[5] = 0x55;
            Data[6] = 0xAA;
        }

        private static void WriteUImage(byte[] Data, int Offset, uint PayloadSize)
        {
            Data[Offset + 0] = 0x27;
            Data[Offset + 1] = 0x05;
            Data[Offset + 2] = 0x19;
            Data[Offset + 3] = 0x56;

            WriteBe32(Data, Offset + 12, PayloadSize);
            WriteBe32(Data, Offset + 16, 0x80010000);
            WriteBe32(Data, Offset + 20, 0x803949B0);
            Data[Offset + 28] = 0x05;
            Data[Offset + 29] = 0x02;
            Data[Offset + 30] = 0x02;
            Data[Offset + 31] = 0x00;

            var Copy = new byte[64];
            Buffer.BlockCopy(Data, Offset, Copy, 0, 64);
            Copy[4] = Copy[5] = Copy[6] = Copy[7] = 0;
            WriteBe32(Data, Offset + 4, Crc32(Copy));
        }

        private static uint Crc32(byte[] Data)
        {
            var Crc = 0xFFFFFFFFu;
            foreach (var Value in Data)
            {
                Crc ^= Value;
                for (var Bit = 0; Bit < 8; Bit++)
                    Crc = ((Crc & 1) != 0) ? ((Crc >> 1) ^ 0xEDB88320u) : (Crc >> 1);
            }
            return ~Crc;
        }

        private static void WriteSquashFs(byte[] Data, int Offset)
        {
            Data[Offset + 0] = (byte)'h';
            Data[Offset + 1] = (byte)'s';
            Data[Offset + 2] = (byte)'q';
            Data[Offset + 3] = (byte)'s';

            WriteLe32(Data, Offset + 4, 10);
            WriteLe32(Data, Offset + 8, 0x66000000);
            WriteLe32(Data, Offset + 12, 0x20000);
            WriteLe32(Data, Offset + 16, 0);
            WriteLe16(Data, Offset + 20, 4);
            WriteLe16(Data, Offset + 22, 17);
            WriteLe16(Data, Offset + 24, 0);
            WriteLe16(Data, Offset + 26, 0);
            WriteLe16(Data, Offset + 28, 4);
            WriteLe16(Data, Offset + 30, 0);
            WriteLe32(Data, Offset + 40, 0x100000);
        }

        private static void WriteBe32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset + 0] = (byte)(Value >> 24);
            Data[Offset + 1] = (byte)(Value >> 16);
            Data[Offset + 2] = (byte)(Value >> 8);
            Data[Offset + 3] = (byte)Value;
        }

        private static void WriteLe16(byte[] Data, int Offset, ushort Value)
        {
            Data[Offset + 0] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
        }

        private static void WriteLe32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset + 0] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
            Data[Offset + 2] = (byte)(Value >> 16);
            Data[Offset + 3] = (byte)(Value >> 24);
        }

        private static byte[] BuildMtdPartsImage()
        {
            var Data = new byte[ImageSize];
            Array.Fill(Data, (byte)0xFF);
            WriteIngenicHeader(Data);
            WriteAscii(Data, 0x10000, "mtdparts=jz_sfc:256k(boot),1024k(kernel),-(rootfs)");
            return Data;
        }

        [Fact]
        public void FlashLayout_Parses_Ingenic_MtdParts()
        {
            var Data = BuildMtdPartsImage();

            Assert.True(FlashLayout.TryParse(Data, out var Layout));
            Assert.Equal(FlashLayoutSource.MtdParts, Layout.Source);
            Assert.Equal("jz_sfc", Layout.Device);
            Assert.Equal(3, Layout.Regions.Length);

            Assert.Equal("boot", Layout.Regions[0].Name);
            Assert.Equal(0, Layout.Regions[0].Offset);
            Assert.Equal(0x40000, Layout.Regions[0].Size);

            Assert.Equal("kernel", Layout.Regions[1].Name);
            Assert.Equal(0x40000, Layout.Regions[1].Offset);
            Assert.Equal(0x100000, Layout.Regions[1].Size);

            Assert.Equal("rootfs", Layout.Regions[2].Name);
            Assert.Equal(0x140000, Layout.Regions[2].Offset);
            Assert.Equal(ImageSize - 0x140000, Layout.Regions[2].Size);
        }

        [Fact]
        public void FlashLayout_Plugin_Exposes_Partitions()
        {
            var Data = BuildMtdPartsImage();
            var Plugin = new NyaFsFlashLayoutPlugin();
            var View = new ImageData(Data);

            Assert.True(Plugin.DetectImage(View));

            var Images = Plugin.GetImages(View);
            Assert.Equal(3, Images.Length);
            Assert.Equal("boot", Images[0].Name);
            Assert.Equal(0, Images[0].Offset);
            Assert.Equal(0x40000, Images[0].Size);
            Assert.Equal(0x40000, Images[0].Content.Length);
        }

        [Fact]
        public void FlashLayout_Does_Not_Wrap_Boot_Partition()
        {
            var Data = BuildMtdPartsImage();
            var Boot = new byte[0x40000];
            Buffer.BlockCopy(Data, 0, Boot, 0, Boot.Length);

            Assert.False(FlashLayout.TryParse(Boot, out _));
            Assert.False(new NyaFsFlashLayoutPlugin().DetectImage(new ImageData(Boot)));
        }

        [Fact]
        public void FlashLayout_Ignores_Whole_Device_Partition()
        {
            var Data = new byte[ImageSize];
            Array.Fill(Data, (byte)0xFF);
            WriteIngenicHeader(Data);
            WriteAscii(Data, 0x10000,
                "mtdparts=sfc:256k(boot),1024k(kernel),-(rootfs),8M@0x0(all)");

            Assert.True(FlashLayout.TryParse(Data, out var Layout));
            Assert.Equal(3, Layout.Regions.Length);
            foreach (var Region in Layout.Regions)
                Assert.NotEqual("all", Region.Name.ToLowerInvariant());

            var Images = new NyaFsFlashLayoutPlugin().GetImages(new ImageData(Data));
            Assert.Equal(3, Images.Length);
            foreach (var Image in Images)
                Assert.False((Image.Offset == 0) && (Image.Size == Data.Length));
        }

        [Fact]
        public void FlashLayout_Prefers_MtdParts_Matching_Content()
        {
            var Data = new byte[ImageSize];
            Array.Fill(Data, (byte)0xFF);
            WriteIngenicHeader(Data);
            WriteUImage(Data, 0x40000, 0x40000);

            WriteAscii(Data, 0x10000, "mtdparts=sfc0_nor:256k(boot),1024k(kernel),-(rootfs)");
            WriteAscii(Data, 0x20000, "mtdparts=sfc0_nor:256k(boot),1024k(dtb),-(rootfs)");

            Assert.True(FlashLayout.TryParse(Data, out var Layout));
            Assert.Equal("sfc0_nor", Layout.Device);
            Assert.Equal("kernel", Layout.Regions[1].Name);
            Assert.Equal(0x40000, Layout.Regions[1].Offset);
        }

        private static void WriteZImage(byte[] Data, int Offset)
        {
            WriteLe32(Data, Offset + 0x00, 0xE1A00000);
            WriteLe32(Data, Offset + 0x24, 0x016F2818);
        }

        private static void WriteJffs2(byte[] Data, int Offset)
        {
            Data[Offset + 0] = 0x85;
            Data[Offset + 1] = 0x19;
            Data[Offset + 2] = 0x01;
            Data[Offset + 3] = 0xE0;
            WriteLe32(Data, Offset + 4, 0x40);
        }

        private static void WriteJffs1(byte[] Data, int Offset)
        {
            WriteLe32(Data, Offset + 0x00, 0x34383931);
            WriteLe32(Data, Offset + 0x04, 1);
            WriteLe32(Data, Offset + 0x08, 0);
            WriteLe32(Data, Offset + 0x0C, 1);
            WriteLe32(Data, Offset + 0x10, 0x41ED);
            for (int i = 0x24; i < 0x30; i++)
                Data[Offset + i] = 0;
            Data[Offset + 0x30] = 0;
            Data[Offset + 0x31] = 1;
            Data[Offset + 0x32] = 0;
            Data[Offset + 0x33] = 0xFF;
            for (int i = 0x34; i < 0x3A; i++)
                Data[Offset + i] = 0;

            uint Sum = 0;
            for (int i = 0; i < 60; i++)
                Sum += ((i == 0x33) || (i == 0x3A) || (i == 0x3B)) ? (byte)0 : Data[Offset + i];
            Data[Offset + 0x3A] = (byte)Sum;
            Data[Offset + 0x3B] = (byte)(Sum >> 8);
        }

        [Fact]
        public void FlashLayout_Heuristic_Finds_ZImage_And_Jffs()
        {
            var Data = new byte[16 * 1024 * 1024];
            Array.Fill(Data, (byte)0xFF);
            WriteIngenicHeader(Data);

            WriteZImage(Data, 0x50000);
            WriteJffs1(Data, 0x80000);

            Assert.True(NyaFs.Filesystem.Jffs.JffsReader.IsJffsAt(Data, 0x80000));
            Assert.True(FlashLayout.TryParse(Data, out var Layout));
            Assert.Equal(FlashLayoutSource.Heuristic, Layout.Source);
            Assert.Equal(3, Layout.Regions.Length);
            Assert.Equal("boot", Layout.Regions[0].Name);
            Assert.Equal("kernel", Layout.Regions[1].Name);
            Assert.Equal("jffs", Layout.Regions[2].Name);
            Assert.Equal(0x80000, Layout.Regions[2].Offset);
        }

        [Fact]
        public void FlashLayout_Heuristic_Finds_ZImage_And_Jffs2()
        {
            var Data = new byte[16 * 1024 * 1024];
            Array.Fill(Data, (byte)0xFF);
            Data[0] = 0x31;
            Data[1] = 0x37;
            Data[2] = 0x4B;
            Data[3] = 0x47;

            WriteZImage(Data, 0x50000);
            WriteJffs2(Data, 0x250000);

            Assert.True(FlashLayout.TryParse(Data, out var Layout));
            Assert.Equal(FlashLayoutSource.Heuristic, Layout.Source);
            Assert.Equal(3, Layout.Regions.Length);
            Assert.Equal("boot", Layout.Regions[0].Name);
            Assert.Equal("kernel", Layout.Regions[1].Name);
            Assert.Equal(0x50000, Layout.Regions[1].Offset);
            Assert.Equal("jffs2", Layout.Regions[2].Name);
            Assert.Equal(0x250000, Layout.Regions[2].Offset);
        }

        [Fact]
        public void FlashLayout_Heuristic_Accepts_Fullhan_Boot()
        {
            var Data = new byte[ImageSize];
            Array.Fill(Data, (byte)0xFF);
            Data[0] = 0x32;
            Data[1] = 0x42;
            Data[2] = 0x4C;
            Data[3] = 0x2A;

            WriteZImage(Data, 0x40000);
            WriteJffs2(Data, 0x400000);

            Assert.True(FlashLayout.TryParse(Data, out var Layout));
            Assert.Equal(3, Layout.Regions.Length);
            Assert.Equal("boot", Layout.Regions[0].Name);
            Assert.Equal("kernel", Layout.Regions[1].Name);
            Assert.Equal("jffs2", Layout.Regions[2].Name);
        }

        [Fact]
        public void FlashLayout_Heuristic_Finds_Kernel_And_Rootfs()
        {
            var Data = new byte[ImageSize];
            Array.Fill(Data, (byte)0xFF);
            WriteIngenicHeader(Data);
            WriteUImage(Data, 0x40000, 0x100000);
            WriteSquashFs(Data, 0x200000);

            Assert.True(FlashLayout.TryParse(Data, out var Layout));
            Assert.Equal(FlashLayoutSource.Heuristic, Layout.Source);
            Assert.Equal(3, Layout.Regions.Length);

            Assert.Equal("boot", Layout.Regions[0].Name);
            Assert.Equal(0, Layout.Regions[0].Offset);
            Assert.Equal(0x40000, Layout.Regions[0].Size);

            Assert.Equal("kernel", Layout.Regions[1].Name);
            Assert.Equal(0x40000, Layout.Regions[1].Offset);
            Assert.Equal(0x1C0000, Layout.Regions[1].Size);

            Assert.Equal("rootfs", Layout.Regions[2].Name);
            Assert.Equal(0x200000, Layout.Regions[2].Offset);
        }

        [Fact]
        public void FlashLayout_Writer_Replaces_Dirty_Partition()
        {
            var Source = BuildMtdPartsImage();
            var Blob = new BaseImageBlob();
            var Root = new ImageBuildNode
            {
                Name = "image",
                Path = "",
                Kind = ImageKind.Unknown,
                Format = "flash",
                Raw = Source
            };
            var Kernel = new ImageBuildNode
            {
                Name = "kernel",
                Path = "kernel",
                Container = "flash",
                Kind = ImageKind.Unknown,
                Raw = new byte[] { 0xAA, 0xBB, 0xCC },
                Offset = 0x40000,
                Size = 0x100000,
                Dirty = true
            };
            Root.Children.Add(Kernel);
            Blob.BuildPlan = new ImageBuildPlan(Root);

            var Result = FlashLayoutWriter.Build(Blob, out var Error);

            Assert.Null(Error);
            Assert.NotNull(Result);
            Assert.Equal(Source.Length, Result.Length);
            Assert.Equal(0x06, Result[0]);
            Assert.Equal(0xAA, Result[0x40000]);
            Assert.Equal(0xBB, Result[0x40001]);
            Assert.Equal(0xCC, Result[0x40002]);
            Assert.Equal(0xFF, Result[0x40003]);
            Assert.Equal(0xFF, Result[0x140000 - 1]);
        }

        [Fact]
        public void FlashLayout_Dropped_Region_Is_Erased()
        {
            var Source = BuildMtdPartsImage();
            for (var I = 0x40000; I < 0x140000; I++)
                Source[I] = 0xAA;

            Assert.True(new NyaFsFlashLayoutPlugin().CanDropChildren(new ImageData(Source)));

            var Blob = new BaseImageBlob();
            var Root = new ImageBuildNode
            {
                Name = "image",
                Path = "",
                Kind = ImageKind.Unknown,
                Format = "flash",
                Raw = Source,
                Dirty = true
            };
            Root.Children.Add(new ImageBuildNode
            {
                Name = "kernel",
                Path = "kernel",
                Container = "flash",
                Kind = ImageKind.Unknown,
                Offset = 0x40000,
                Size = 0x100000,
                Removed = true
            });
            Blob.BuildPlan = new ImageBuildPlan(Root);

            var Result = FlashLayoutWriter.Build(Blob, out var Error);

            Assert.Null(Error);
            Assert.NotNull(Result);
            Assert.Equal(Source.Length, Result.Length);
            Assert.Equal(0x06, Result[0]);
            Assert.Equal(0xFF, Result[0x40000]);
            Assert.Equal(0xFF, Result[0x140000 - 1]);
        }

        [Fact]
        public void FlashLayout_Writer_Keeps_Clean_Source()
        {
            var Source = BuildMtdPartsImage();
            var Blob = new BaseImageBlob();
            Blob.BuildPlan = new ImageBuildPlan(new ImageBuildNode
            {
                Name = "image",
                Path = "",
                Kind = ImageKind.Unknown,
                Format = "flash",
                Raw = Source
            });

            var Result = FlashLayoutWriter.Build(Blob, out var Error);

            Assert.Null(Error);
            Assert.Same(Source, Result);
        }
    }
}
