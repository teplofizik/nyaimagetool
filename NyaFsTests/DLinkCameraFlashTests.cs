using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Compressors;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsDLink;
using System;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class DLinkCameraFlashTests
    {
        private static byte[] Pattern(int Length, params byte[] Prefix)
        {
            var Data = new byte[Length];
            for (var I = 0; I < Length; I++)
                Data[I] = (byte)((I * 41 + 7) & 0xFF);
            Buffer.BlockCopy(Prefix, 0, Data, 0, Prefix.Length);
            return Data;
        }

        private static void WriteBe32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)(Value >> 24);
            Data[Offset + 1] = (byte)(Value >> 16);
            Data[Offset + 2] = (byte)(Value >> 8);
            Data[Offset + 3] = (byte)Value;
        }

        private static byte[] UImage(string Name, byte[] Payload, byte Type, byte Compression)
        {
            var Result = new byte[64 + Payload.Length];
            WriteBe32(Result, 0, DLinkCameraFlashImage.UImageMagic);
            WriteBe32(Result, 12, (uint)Payload.Length);
            Result[28] = 5;
            Result[29] = 5;
            Result[30] = Type;
            Result[31] = Compression;
            Encoding.ASCII.GetBytes(Name).CopyTo(Result, 32);
            Buffer.BlockCopy(Payload, 0, Result, 64, Payload.Length);
            return Result;
        }

        private static byte[] BuildSyntheticFlash()
        {
            var Boot = UImage("SPI Flash Image", Pattern(0x80, (byte)'U'), 1, 0);
            var Rootfs = Pattern(0x400, (byte)'0', (byte)'7', (byte)'0', (byte)'7', (byte)'0', (byte)'1');
            var RootfsLzma = Lzma.CompressWithHeader(Rootfs);
            var KernelData = Pattern(0x100, (byte)'K');
            var KernelWithRootfs = new byte[KernelData.Length + RootfsLzma.Length];
            Buffer.BlockCopy(KernelData, 0, KernelWithRootfs, 0, KernelData.Length);
            Buffer.BlockCopy(RootfsLzma, 0, KernelWithRootfs, KernelData.Length, RootfsLzma.Length);
            var Kernel = UImage("Linux Kernel Image", Lzma.CompressWithHeader(KernelWithRootfs), 2, 3);

            var Result = new byte[0x200 + Kernel.Length + 0x100];
            Buffer.BlockCopy(Boot, 0, Result, 0, Boot.Length);
            Buffer.BlockCopy(Kernel, 0, Result, 0x200, Kernel.Length);
            return Result;
        }

        private static ImageNode Inspect(string Name, byte[] Data)
        {
            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsDLinkCameraFlashPlugin());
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
                var Full = System.IO.Path.Combine(Root, "private", "vendor-raw", Name);
                if (File.Exists(Full))
                    return Full;
            }
            return null;
        }

        [Fact]
        public void Parses_Synthetic_Flash_And_Plugin()
        {
            var Image = BuildSyntheticFlash();
            var Parsed = DLinkCameraFlashImage.TryParse(Image);
            Assert.NotNull(Parsed);
            Assert.Equal(2, Parsed.Partitions.Length);
            Assert.Equal("SPI Flash Image", Parsed.Bootloader.Name);
            Assert.Equal("Linux Kernel Image", Parsed.Kernel.Name);
            Assert.Equal(2, Parsed.Kernel.Type);
            Assert.Equal(3, Parsed.Kernel.Compression);
            Assert.Equal("070701", Encoding.ASCII.GetString(Parsed.Rootfs, 0, 6));
            Assert.Equal(0x400, Parsed.Rootfs.Length);
            Assert.Equal("uimage-chain", Parsed.Layout);

            var Node = Inspect("flash.bin", Image);
            Assert.Equal("dlink-camera-flash", Node.Format);
            Assert.Equal(3, Node.Children.Count);
            Assert.Equal(new[] { "bootloader", "kernel", "rootfs" },
                Node.Children.Select(C => C.Name).ToArray());
            Assert.Equal(Parsed.Rootfs.Length, Node.Children[2].Size);

            var Bad = (byte[])Image.Clone();
            Bad[0x200] ^= 0xFF; // corrupt kernel uImage magic
            Assert.Null(DLinkCameraFlashImage.TryParse(Bad));
            Assert.Null(DLinkCameraFlashImage.TryParse(new byte[0x100]));
        }

        private static byte[] BuildSyntheticRawBootFlash()
        {
            var KernelData = Pattern(0x100, (byte)'R');
            var Rootfs = Pattern(0x200, (byte)'0', (byte)'7', (byte)'0', (byte)'7', (byte)'0', (byte)'1');
            var RootfsLzma = Lzma.CompressWithHeader(Rootfs);
            var KernelWithRootfs = new byte[KernelData.Length + RootfsLzma.Length];
            Buffer.BlockCopy(KernelData, 0, KernelWithRootfs, 0, KernelData.Length);
            Buffer.BlockCopy(RootfsLzma, 0, KernelWithRootfs, KernelData.Length, RootfsLzma.Length);
            var Kernel = UImage("Linux Kernel Image", Lzma.CompressWithHeader(KernelWithRootfs), 2, 3);

            var Result = new byte[0x200 + Kernel.Length];
            Pattern(0x200, (byte)'B').CopyTo(Result, 0);
            Buffer.BlockCopy(Kernel, 0, Result, 0x200, Kernel.Length);
            return Result;
        }

        [Fact]
        public void Parses_Synthetic_RawBootloader_Flash()
        {
            var Image = BuildSyntheticRawBootFlash();
            var Parsed = DLinkCameraFlashImage.TryParse(Image);
            Assert.NotNull(Parsed);
            Assert.Equal("raw-bootloader", Parsed.Layout);
            Assert.Equal(2, Parsed.Partitions.Length);
            Assert.Equal("raw U-Boot", Parsed.Bootloader.Name);
            Assert.Equal(0x200, Parsed.Bootloader.Size);
            Assert.Equal(0x200, Parsed.Kernel.Offset);
            Assert.Equal(0x200, Parsed.Rootfs.Length);

            var Node = Inspect("flash-raw.bin", Image);
            Assert.Equal("dlink-camera-flash", Node.Format);
            Assert.Equal(new[] { "bootloader", "kernel", "rootfs" },
                Node.Children.Select(C => C.Name).ToArray());
        }

        [Fact]
        public void Parses_Real_Dcs930L_And_Dcs931L_If_Available()
        {
            var Dcs930 = Sample("dcs930l-flash.bin");
            if (Dcs930 != null)
            {
                var Parsed = DLinkCameraFlashImage.TryParse(File.ReadAllBytes(Dcs930));
                Assert.NotNull(Parsed);
                Assert.Equal("raw-bootloader", Parsed.Layout);
                Assert.Equal(0x50000, Parsed.Bootloader.Size);
                Assert.Equal(0x50000, Parsed.Kernel.Offset);
                Assert.Equal(3551655, Parsed.Kernel.Size);
                Assert.Equal(7319552, Parsed.Rootfs.Length);
            }

            var Dcs931 = Sample("dcs931l-flash.bin");
            if (Dcs931 != null)
            {
                var Parsed = DLinkCameraFlashImage.TryParse(File.ReadAllBytes(Dcs931));
                Assert.NotNull(Parsed);
                Assert.Equal("uimage-chain", Parsed.Layout);
                Assert.Equal(0x50000, Parsed.Kernel.Offset);
                Assert.Equal(16190976, Parsed.Rootfs.Length);
            }
        }

        [Fact]
        public void Parses_Real_Dcs933L_If_Available()
        {
            var Path = Sample("dcs933l_v100_b14.bin");
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            var Parsed = DLinkCameraFlashImage.TryParse(Data);
            Assert.NotNull(Parsed);
            Assert.Equal(2, Parsed.Partitions.Length);
            Assert.Equal(0, Parsed.Bootloader.Offset);
            Assert.Equal(0x50000, Parsed.Kernel.Offset);
            Assert.Equal(128448, Parsed.Bootloader.Size);
            Assert.Equal(6356808, Parsed.Kernel.Size);
            Assert.Equal(16344576, Parsed.Rootfs.Length);

            var Node = Inspect("dcs933l_v100_b14.bin", Data);
            Assert.Equal("dlink-camera-flash", Node.Format);
            Assert.Equal(3, Node.Children.Count);
            Assert.Equal("bootloader", Node.Children[0].Name);
            Assert.Equal("kernel", Node.Children[1].Name);
            Assert.Equal("rootfs", Node.Children[2].Name);
        }
    }
}
