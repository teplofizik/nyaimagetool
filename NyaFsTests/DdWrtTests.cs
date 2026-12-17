using System;
using System.IO;
using System.Linq;
using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsTpLinkFw;
using Xunit;

namespace NyaFsTests
{
    public class DdWrtTests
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
                foreach (var Dir in new[] { "tplink2", "tplink" })
                {
                    var Path = System.IO.Path.Combine(Root, "test", Dir, Name);
                    if (File.Exists(Path))
                        return Path;
                }
            }
            return null;
        }

        [Fact]
        public void DdWrt_TpLink_V1_Dual_Header_Image_Parses_Kernel_And_SquashFs3_Rootfs()
        {
            var Path = Sample("ddwrt-wr1043ndv1.bin");
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            var Fw = TpLinkFirmwareImage.TryParse(new ImageData(Data, Path));
            Assert.NotNull(Fw);
            Assert.Equal(1, Fw.Version);
            Assert.Equal("TP-LINK Technologies", Fw.Vendor);
            Assert.Equal(0x200L, Fw.Partitions.Single(P => P.Name == "bootloader").Offset);
            Assert.Equal(0x1C310L, Fw.Partitions.Single(P => P.Name == "bootloader").Size);
            var Kernel = Fw.Partitions.Single(P => P.Name == "kernel");
            Assert.Equal(0x20400L, Kernel.Offset);
            Assert.Equal(0xCA63AL, Kernel.Size);
            var Rootfs = Fw.Partitions.Single(P => P.Name == "rootfs");
            Assert.Equal(0x120200L, Rootfs.Offset);
            Assert.Equal(0x6C0000L, Rootfs.Size);

            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsTpLinkFwPlugin());
            var Tree = new ImageInspector(Proc.Plugins).Inspect("ddwrt-wr1043ndv1.bin", Data, Path);
            Assert.Equal("tplink-fw", Tree.Format);
            Assert.NotNull(Tree.Children.Single(C => C.Name == "bootloader"));
            Assert.Equal("Kernel", Tree.Children.Single(C => C.Name == "kernel").Kind.ToString());
            var Root = Tree.Children.Single(C => C.Name == "rootfs");
            Assert.Equal("squashfs", Root.Format);
            Assert.Equal(NyaFs.ImageFormat.ImageKind.Filesystem, Root.Kind);
        }
    }
}
