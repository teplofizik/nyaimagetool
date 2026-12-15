using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsTpLinkEn75xx;
using System;
using System.IO;
using System.Linq;
using Xunit;

namespace NyaFsTests
{
    public class TpLinkEn75xxTests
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

                foreach (var Dir in new[] { "tplink", "tplink2", "tplink3" })
                {
                    var Corpus = System.IO.Path.Combine(Root, "test", Dir, Name);
                    if (System.IO.File.Exists(Corpus))
                        return Corpus;
                }
            }

            return null;
        }

        [Fact]
        public void Parses_Real_VC220_If_Available()
        {
            var Path = Sample("vc220.bin");
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            var Fw = TpLinkEn75xxImage.TryParse(new ImageData(Data));
            Assert.NotNull(Fw);
            Assert.Equal(0x10200L, Fw.Partitions.Single(P => P.Name == "boot").Offset);
            Assert.Equal(0x20400L, Fw.Partitions.Single(P => P.Name == "kernel").Offset);
            Assert.Equal(0x17DAECL, Fw.Partitions.Single(P => P.Name == "rootfs").Offset);

            Assert.Equal("squashfs", InspectRootfs(Path, Data));
        }

        [Fact]
        public void Parses_Real_XC220_If_Available()
        {
            var Path = Sample("xc220-g3v-v2.bin");
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            var Fw = TpLinkEn75xxImage.TryParse(new ImageData(Data));
            Assert.NotNull(Fw);
            Assert.Equal(0x20200L, Fw.Partitions.Single(P => P.Name == "boot").Offset);
            Assert.Equal(0x40400L, Fw.Partitions.Single(P => P.Name == "kernel").Offset);
            Assert.Equal(0x24B11BL, Fw.Partitions.Single(P => P.Name == "rootfs").Offset);

            Assert.Equal("squashfs", InspectRootfs(Path, Data));
        }

        [Fact]
        public void Parses_Real_VX230v_If_Available()
        {
            var Path = Sample("vx230v.bin");
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            var Fw = TpLinkEn75xxImage.TryParse(new ImageData(Data));
            Assert.NotNull(Fw);
            Assert.Equal(0x10200L, Fw.Partitions.Single(P => P.Name == "boot").Offset);
            Assert.Equal(0x20400L, Fw.Partitions.Single(P => P.Name == "kernel").Offset);
            Assert.Equal(0x404505L, Fw.Partitions.Single(P => P.Name == "rootfs").Offset);

            Assert.Equal("squashfs", InspectRootfs(Path, Data));
        }

        [Fact]
        public void Parses_Synthetic_Image()
        {
            var Boot = NyaFs.ImageFormat.Compressors.Lzma.CompressWithHeader(new byte[0x100]);
            var Kernel = NyaFs.ImageFormat.Compressors.Lzma.CompressWithHeader(new byte[0x200]);
            var Data = new byte[4 * 1024 * 1024];

            Data[0] = 0x03;
            Data[3] = 0x03;
            Buffer.BlockCopy(Boot, 0, Data, 0x100, Boot.Length);
            Buffer.BlockCopy(Kernel, 0, Data, 0x400, Kernel.Length);

            // Minimal valid SquashFS 4 superblock (parser only, not a real filesystem).
            var Root = 0x10000;
            Data[Root + 0] = (byte)'h';
            Data[Root + 1] = (byte)'s';
            Data[Root + 2] = (byte)'q';
            Data[Root + 3] = (byte)'s';
            WriteLe16(Data, Root + 0x16, 18);
            WriteLe16(Data, Root + 0x1C, 4);
            WriteLe64(Data, Root + 0x28, 0x400);

            var Fw = TpLinkEn75xxImage.TryParse(new ImageData(Data));
            Assert.NotNull(Fw);
            Assert.Equal(0x100L, Fw.Partitions.Single(P => P.Name == "boot").Offset);
            Assert.Equal(0x400L, Fw.Partitions.Single(P => P.Name == "kernel").Offset);
            Assert.Equal((long)Root, Fw.Partitions.Single(P => P.Name == "rootfs").Offset);

            var Plugin = new NyaFsTpLinkEn75xxPlugin();
            Assert.True(Plugin.DetectImage(new ImageData(Data)));
            Assert.Contains(Plugin.GetImages(new ImageData(Data)), C => C.Name == "rootfs");
        }

        [Fact]
        public void Rejects_Random()
        {
            var Random = new byte[4 * 1024 * 1024];
            new System.Random(37).NextBytes(Random);
            Assert.False(TpLinkEn75xxImage.Detect(new ImageData(Random)));
        }

        private static string InspectRootfs(string Path, byte[] Data)
        {
            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsTpLinkEn75xxPlugin());

            var Name = System.IO.Path.GetFileName(Path);
            var Root = new ImageInspector(Proc.Plugins).Inspect(Name, Data, Name);
            return Root.Children.Single(C => C.Name == "rootfs").Format;
        }

        private static void WriteLe16(byte[] Data, int Offset, ushort Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
        }

        private static void WriteLe64(byte[] Data, int Offset, ulong Value)
        {
            for (var I = 0; I < 8; I++)
                Data[Offset + I] = (byte)(Value >> (8 * I));
        }
    }
}
