using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsFlashLayout;
using NyaFsFlashLayout.Types;
using System;
using System.IO;
using System.Linq;
using Xunit;

namespace NyaFsTests
{
    /// <summary>
    /// Real router SPI-NOR dumps used to validate the flash-layout heuristics:
    /// TP-Link XZ000-G3 (Realtek GPON) and TP-Link AX10 (Broadcom BCM675x).
    /// </summary>
    public class TpLinkDumpTests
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

                var Corpus = System.IO.Path.Combine(Root, "test", "tplink2", Name);
                if (System.IO.File.Exists(Corpus))
                    return Corpus;
            }

            var Legacy = System.IO.Path.Combine(@"F:\NYAFS\Images\test\tplink2", Name);
            return System.IO.File.Exists(Legacy) ? Legacy : null;
        }

        [Fact]
        public void Realtek_Gpon_Dump_Is_Heuristic_Flash_Layout()
        {
            var Path = Sample("xz000-g3-dump.bin");
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            Assert.True(FlashLayout.TryParse(Data, 0, Data.Length, out var Layout));
            Assert.Equal(3, Layout.Regions.Length);
            Assert.Equal("rootfs", Layout.Regions[1].Name);
            Assert.Equal(0x1F0000L, Layout.Regions[1].Offset);
            Assert.Equal("rootfs2", Layout.Regions[2].Name);

            var Plugin = new NyaFsFlashLayoutPlugin();
            Assert.True(Plugin.DetectImage(new ImageData(Data)));
            Assert.Contains(Plugin.GetImages(new ImageData(Data)), C => C.Name == "rootfs");

            Assert.Equal("squashfs", InspectRootfs(Path, Data));
        }

        [Fact]
        public void Broadcom_Ax10_Dump_Is_Heuristic_Flash_Layout()
        {
            var Path = Sample("ax10-dump.bin");
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            Assert.True(FlashLayout.TryParse(Data, 0, Data.Length, out var Layout));
            Assert.Contains(Layout.Regions, R => (R.Name == "rootfs") && (R.Offset == 0x40100L));
            Assert.Contains(Layout.Regions, R => R.Name == "bcm");

            var Plugin = new NyaFsFlashLayoutPlugin();
            Assert.True(Plugin.DetectImage(new ImageData(Data)));
            Assert.Contains(Plugin.GetImages(new ImageData(Data)), C => C.Name == "rootfs");

            Assert.Equal("squashfs", InspectRootfs(Path, Data));
        }

        private static string InspectRootfs(string Path, byte[] Data)
        {
            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsFlashLayoutPlugin());

            var Name = System.IO.Path.GetFileName(Path);
            var Root = new ImageInspector(Proc.Plugins).Inspect(Name, Data, Name);
            return Root.Children.Single(C => C.Name == "rootfs").Format;
        }
    }
}
