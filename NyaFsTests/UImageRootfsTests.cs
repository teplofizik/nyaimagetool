using System;
using System.IO;
using System.Linq;
using System.Text;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Types;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsUboot;
using Xunit;

namespace NyaFsTests
{
    public class UImageRootfsTests
    {
        private static byte[] SmallSquashFs()
        {
            var Builder = new NyaFs.Filesystem.SquashFs.SquashFsBuilder(
                NyaFs.Filesystem.SquashFs.Types.SqCompressionType.Xz, 0x40000);
            Builder.Directory("/", 0, 0, 0x1ED);
            Builder.File("/hello.txt", Encoding.ASCII.GetBytes("uimage-rootfs"), 0, 0, 0x1A4);
            return Builder.GetFilesystemImage();
        }

        [Fact]
        public void Parses_Synthetic_UImage_With_Trailing_SquashFs()
        {
            var Squash = SmallSquashFs();
            const int RootOffset = 0x1000;
            var Data = new byte[RootOffset + Squash.Length];
            Array.Fill(Data, (byte)0xFF);

            var Info = new ImageInfo
            {
                Type = ImageType.IH_TYPE_KERNEL,
                Architecture = CPU.IH_ARCH_MIPS,
                OperatingSystem = OS.IH_OS_LINUX,
                Name = "MIPS OpenWrt Linux-test"
            };
            var UImage = new LegacyImage(Info, CompressionType.IH_COMP_NONE, new byte[0x200]).getPacket();
            UImage.CopyTo(Data, 0);
            Squash.CopyTo(Data, RootOffset);

            var Plugin = new UbootRootfsPlugin();
            Assert.True(Plugin.DetectImage(new ImageData(Data)));
            var Images = Plugin.GetImages(new ImageData(Data));
            Assert.Equal(new[] { "kernel", "rootfs" }, Images.Select(I => I.Name).ToArray());
            Assert.Equal(ImageKind.Kernel, Images[0].Kind);
            Assert.Equal(RootOffset, Images[0].Size);
            Assert.Equal(RootOffset, Images[1].Offset);
            Assert.Equal(Squash.Length, Images[1].Size);

            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(Plugin);
            var Root = new ImageInspector(Proc.Plugins).Inspect("test.bin", Data, "test.bin");
            Assert.Equal("uimage-rootfs", Root.Format);
            Assert.Equal("squashfs", Root.Children.Single(C => C.Name == "rootfs").Format);
        }

        [Fact]
        public void Rejects_Plain_UImage_Without_Trailing_Filesystem()
        {
            var Info = new ImageInfo
            {
                Type = ImageType.IH_TYPE_KERNEL,
                Architecture = CPU.IH_ARCH_MIPS,
                OperatingSystem = OS.IH_OS_LINUX,
                Name = "plain"
            };
            var Data = new LegacyImage(Info, CompressionType.IH_COMP_NONE, new byte[0x200]).getPacket();
            Assert.False(new UbootRootfsPlugin().DetectImage(new ImageData(Data)));
        }

        [Fact]
        public void Parses_Real_OpenWrt_DLink_Dir825C1_If_Available()
        {
            var Path = TestCorpus.Resolve("private/router-quirks/dlink-dir825-c1-openwrt/factory.bin");
            if (!File.Exists(Path))
                return;

            var Data = File.ReadAllBytes(Path);
            var Plugin = new UbootRootfsPlugin();
            Assert.True(Plugin.DetectImage(new ImageData(Data)));
            var Images = Plugin.GetImages(new ImageData(Data));
            Assert.Equal(new[] { "kernel", "rootfs" }, Images.Select(I => I.Name).ToArray());
            Assert.Equal(0x240000, Images[0].Size);
            Assert.Equal(0x240000, Images[1].Offset);
            Assert.Equal("hsqs", Encoding.ASCII.GetString(Data, 0x240000, 4));

            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(Plugin);
            var Root = new ImageInspector(Proc.Plugins).Inspect("factory.bin", Data, "factory.bin");
            Assert.Equal("uimage-rootfs", Root.Format);
            Assert.Equal("squashfs", Root.Children.Single(C => C.Name == "rootfs").Format);
        }
    }
}
