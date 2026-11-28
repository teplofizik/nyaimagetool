using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using NyaFs.Filesystem.Cpio;
using NyaFs.ImageFormat.Elements.Kernel;
using Xunit;

namespace NyaFsTests
{
    public class KernelDetailsTests
    {
        private static byte[] Gzip(byte[] Data)
        {
            using (var Output = new MemoryStream())
            {
                using (var Gzip = new GZipStream(Output, CompressionMode.Compress, true))
                    Gzip.Write(Data, 0, Data.Length);

                return Output.ToArray();
            }
        }

        private static byte[] Gzip(string Text) => Gzip(Encoding.UTF8.GetBytes(Text));

        private static byte[] Cpio(params string[] Paths)
        {
            var Builder = new CpioFsBuilder();
            foreach (var Path in Paths)
                Builder.File(Path, Encoding.ASCII.GetBytes("content of " + Path), 0, 0, 0x1A4);
            return Builder.GetFilesystemImage();
        }

        private static byte[] PayloadWithConfig(string Config)
        {
            var Banner = Encoding.ASCII.GetBytes("Linux version 5.4.61 (dev@build) (gcc 9.2.0) #1 SMP PREEMPT Wed Jan 1 00:00:00 UTC 2025\n");
            var VerMagic = Encoding.ASCII.GetBytes("5.4.61 SMP preempt mod_unload ARMv7 p2v8 ");
            var ConfigGz = Gzip(Config);

            using (var Output = new MemoryStream())
            {
                Output.Write(Banner, 0, Banner.Length);
                Output.WriteByte(0);
                Output.Write(VerMagic, 0, VerMagic.Length);
                Output.WriteByte(0);

                var Start = Encoding.ASCII.GetBytes("IKCFG_ST");
                Output.Write(Start, 0, Start.Length);
                Output.Write(ConfigGz, 0, ConfigGz.Length);
                var End = Encoding.ASCII.GetBytes("IKCFG_ED");
                Output.Write(End, 0, End.Length);

                return Output.ToArray();
            }
        }

        [Fact]
        public void Scan_FindsBannerVermagicFeaturesAndConfig()
        {
            var Config =
                "# comment\n" +
                "CONFIG_SMP=y\n" +
                "CONFIG_PREEMPT=y\n" +
                "CONFIG_PREEMPT_RT=n\n" +
                "CONFIG_MODULES=y\n" +
                "CONFIG_MODULE_UNLOAD=y\n" +
                "CONFIG_IKCONFIG_PROC=y\n" +
                "CONFIG_HZ=100\n" +
                "CONFIG_CMDLINE=\"console=ttyS0 root=/dev/mtdblock2\"\n";

            var Details = KernelDetails.Scan(PayloadWithConfig(Config));

            Assert.NotNull(Details);
            Assert.Equal("5.4.61", Details.Version);
            Assert.Contains("dev@build", Details.Build);
            Assert.Equal("5.4.61 SMP preempt mod_unload ARMv7 p2v8", Details.VerMagic);
            Assert.True(Details.HasConfig);
            Assert.Contains("CONFIG_SMP=y", Details.Config);
            Assert.Equal("console=ttyS0 root=/dev/mtdblock2", Details.CommandLine);
            Assert.Contains("SMP", Details.Features);
            Assert.Contains("PREEMPT", Details.Features);
            Assert.Contains("MODULE_UNLOAD", Details.Features);
            Assert.Contains("HZ=100", Details.Features);
        }

        [Fact]
        public void Scan_WithoutBanner_UsesConfigHeaderVersion()
        {
            var Config = "# Linux/arm 4.14.0-xilinx Kernel Configuration\nCONFIG_SMP=y\n";
            var ConfigGz = Gzip(Config);

            using (var Output = new MemoryStream())
            {
                var Start = Encoding.ASCII.GetBytes("IKCFG_ST");
                Output.Write(Start, 0, Start.Length);
                Output.Write(ConfigGz, 0, ConfigGz.Length);
                var End = Encoding.ASCII.GetBytes("IKCFG_ED");
                Output.Write(End, 0, End.Length);

                var Details = KernelDetails.Scan(Output.ToArray());

                Assert.Equal("4.14.0-xilinx", Details.Version);
                Assert.True(Details.HasVersion);
                Assert.False(Details.HasBanner);
                Assert.True(Details.HasConfig);
            }
        }

        [Fact]
        public void Scan_UsesImageNameWhenPayloadHasNoBanner()
        {
            var Details = KernelDetails.Scan(
                Encoding.ASCII.GetBytes("packed kernel without readable banner"),
                "MIPS OpenWrt Linux-5.15.118");

            Assert.Equal("5.15.118", Details.Version);
            Assert.True(Details.HasVersion);
            Assert.False(Details.HasBanner);
        }

        [Fact]
        public void Scan_FindsUncompressedEmbeddedInitramfs()
        {
            var Archive = Cpio("init", "etc/init.d/rcS");
            var Payload = new byte[Encoding.ASCII.GetByteCount("code 070701 string") + Archive.Length];
            Encoding.ASCII.GetBytes("code 070701 string").CopyTo(Payload, 0);
            Archive.CopyTo(Payload, Encoding.ASCII.GetByteCount("code 070701 string"));

            var Details = KernelDetails.Scan(Payload);

            Assert.True(Details.HasInitramfs);
            Assert.Equal("none", Details.InitramfsCompression);
            Assert.Equal(2, Details.InitramfsFiles);
            Assert.Contains("content of init", Encoding.ASCII.GetString(Details.Initramfs));
        }

        [Fact]
        public void Scan_FindsGzipEmbeddedInitramfs()
        {
            var Archive = Cpio("init");
            var Payload = Gzip(Archive);

            var Details = KernelDetails.Scan(Payload);

            Assert.True(Details.HasInitramfs);
            Assert.Equal("gzip", Details.InitramfsCompression);
            Assert.Equal(1, Details.InitramfsFiles);
            Assert.Contains("content of init", Encoding.ASCII.GetString(Details.Initramfs));
        }

        [Fact]
        public void Scan_IgnoresKernelDefaultInitramfs()
        {
            var Builder = new CpioFsBuilder();
            Builder.Directory("dev", 0, 0, 0x1ED);
            Builder.Char("dev/console", 5, 1, 0, 0, 0x180);
            Builder.Directory("root", 0, 0, 0x1C0);

            var Details = KernelDetails.Scan(Builder.GetFilesystemImage());

            Assert.False(Details.HasInitramfs);
        }

        [Fact]
        public void Scan_WithoutMarkers_LeavesDetailsEmpty()
        {
            var Details = KernelDetails.Scan(Encoding.ASCII.GetBytes("not a kernel payload"));

            Assert.NotNull(Details);
            Assert.False(Details.HasBanner);
            Assert.False(Details.HasConfig);
            Assert.Empty(Details.Features);
        }
    }
}
