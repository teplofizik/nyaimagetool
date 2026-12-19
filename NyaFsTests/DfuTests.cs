using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsMcuImage;
using NyaFsUboot;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class DfuTests
    {
        private static byte[] Pattern(int Length, byte Seed = 0x41)
        {
            var Data = new byte[Length];
            byte State = Seed;
            for (int I = 0; I < Length; I++)
            {
                State = (byte)(State * 41 + 13);
                Data[I] = State;
            }
            return Data;
        }

        private static uint Crc32Raw(byte[] Data, int Length)
        {
            uint Crc = 0xFFFFFFFFu;
            for (int I = 0; I < Length; I++)
            {
                Crc ^= Data[I];
                for (int J = 0; J < 8; J++)
                    Crc = (Crc & 1u) != 0 ? (0xEDB88320u ^ (Crc >> 1)) : (Crc >> 1);
            }
            return Crc;
        }

        private static void WriteLe16(byte[] Data, int Offset, ushort Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
        }

        private static void WriteLe32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
            Data[Offset + 2] = (byte)(Value >> 16);
            Data[Offset + 3] = (byte)(Value >> 24);
        }

        private static byte[] BuildDfu(byte[] Payload, bool Prefix, bool Suffix,
            ushort Vid = 0x1FC9, ushort Pid = 0x000C, ushort BcdDevice = 0, ushort BcdDfu = 0x0100)
        {
            int PrefixLen = Prefix ? 16 : 0;
            int SuffixLen = Suffix ? 16 : 0;
            var Data = new byte[PrefixLen + Payload.Length + SuffixLen];
            if (Prefix)
            {
                ushort Blocks = (ushort)(Payload.Length / 512 + 1);
                Data[0] = 0x1A;
                Data[1] = 0x3F;
                WriteLe16(Data, 2, Blocks);
                for (int I = 12; I < 16; I++)
                    Data[I] = 0xFF;
            }
            Buffer.BlockCopy(Payload, 0, Data, PrefixLen, Payload.Length);
            if (Suffix)
            {
                int S = Data.Length - 16;
                WriteLe16(Data, S, BcdDevice);
                WriteLe16(Data, S + 2, Pid);
                WriteLe16(Data, S + 4, Vid);
                WriteLe16(Data, S + 6, BcdDfu);
                Data[S + 8] = (byte)'U';
                Data[S + 9] = (byte)'F';
                Data[S + 10] = (byte)'D';
                Data[S + 11] = 16;
                WriteLe32(Data, S + 12, Crc32Raw(Data, Data.Length - 4));
            }
            return Data;
        }

        private static ImageNode Inspect(string Name, byte[] Data, params CompositeImagePlugin[] Plugins)
        {
            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            foreach (var Plugin in Plugins)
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

        private static Dictionary<string, string> Options(CompositeImagePlugin Plugin, byte[] Data) =>
            Plugin.ReadOptions(new ImageData(Data)).ToDictionary(X => X.Key, X => X.Value);

        [Fact]
        public void Dfu_Suffix_Prefix_And_Combined_Are_Parsed()
        {
            var Payload = Pattern(1024, 0x33);
            var Cases = new[]
            {
                (Prefix: false, Suffix: true, Layout: "dfu-suffix"),
                (Prefix: true, Suffix: false, Layout: "lpc-dfu"),
                (Prefix: true, Suffix: true, Layout: "lpc-dfu+suffix")
            };

            var Plugin = new NyaFsDfuPlugin();
            foreach (var Case in Cases)
            {
                var Data = BuildDfu(Payload, Case.Prefix, Case.Suffix);
                var Dfu = DfuImage.TryParse(Data);
                Assert.NotNull(Dfu);
                Assert.Equal(Case.Prefix, Dfu.HasLpcPrefix);
                Assert.Equal(Case.Suffix, Dfu.HasSuffix);
                Assert.Equal(Case.Layout, Dfu.Layout);
                Assert.Equal(Payload.Length, Dfu.PayloadSize);
                Assert.Equal(Case.Prefix ? 16 : 0, Dfu.PayloadOffset);
                if (Case.Prefix)
                    Assert.Equal(3, Dfu.LpcBlocks);
                if (Case.Suffix)
                {
                    Assert.Equal(0x1FC9, Dfu.SuffixInfo.IdVendor);
                    Assert.Equal(0x000C, Dfu.SuffixInfo.IdProduct);
                    Assert.Equal(0x0100, Dfu.SuffixInfo.BcdDfu);
                    Assert.Equal(0u, Dfu.SuffixInfo.BcdDevice);
                }

                Assert.True(Plugin.DetectImage(new ImageData(Data)));
                var Children = Plugin.GetImages(new ImageData(Data));
                Assert.Single(Children);
                Assert.Equal("firmware.bin", Children[0].Name);
                Assert.Equal(Payload, Children[0].Open().Materialize());

                var Opt = Options(Plugin, Data);
                Assert.Equal(Case.Layout, Opt["layout"]);
                Assert.Equal(Payload.Length.ToString(), Opt["payload-size"]);
                Assert.Equal(Case.Prefix ? "0x10" : "0x0", Opt["payload-offset"]);
                if (Case.Prefix)
                    Assert.Equal("3", Opt["lpc-blocks"]);
                if (Case.Suffix)
                {
                    Assert.Equal("0x1fc9", Opt["vid"]);
                    Assert.Equal("0x000c", Opt["pid"]);
                    Assert.Equal("0x0100", Opt["bcd-dfu"]);
                }

                var Node = Inspect("firmware.dfu", Data, Plugin);
                Assert.Equal("dfu", Node.Format);
                Assert.Contains("DFU", Node.Description);
                Assert.Single(Node.Children);
                Assert.Equal(Payload, Node.Children[0].Source.Materialize());
            }

            // Current hackrf dfu.py variant: DA FF <blocks> + twelve FF bytes.
            var AltVariant = new byte[16 + 1024];
            AltVariant[0] = 0xDA;
            AltVariant[1] = 0xFF;
            WriteLe16(AltVariant, 2, 3);
            for (int I = 4; I < 16; I++)
                AltVariant[I] = 0xFF;
            Buffer.BlockCopy(Payload, 0, AltVariant, 16, Payload.Length);
            var Alt = DfuImage.TryParse(AltVariant);
            Assert.NotNull(Alt);
            Assert.True(Alt.HasLpcPrefix);
            Assert.Equal("daff", Alt.LpcPrefixVariant);
            Assert.Equal(Payload, AltVariant.Skip(16).ToArray());
        }

        [Fact]
        public void Dfu_Rejects_Bad_Crc_And_Bad_Prefix()
        {
            var Payload = Pattern(1024, 0x22);
            var Data = BuildDfu(Payload, false, true);
            Assert.NotNull(DfuImage.TryParse(Data));

            var BadCrc = (byte[])Data.Clone();
            BadCrc[10] ^= 0x01;
            Assert.Null(DfuImage.TryParse(BadCrc));

            var PrefixOnly = BuildDfu(Payload, true, false);
            Assert.NotNull(DfuImage.TryParse(PrefixOnly));
            var BadPrefix = (byte[])PrefixOnly.Clone();
            WriteLe16(BadPrefix, 2, 99);
            Assert.Null(DfuImage.TryParse(BadPrefix));

            Assert.Null(DfuImage.TryParse(new byte[0]));
            Assert.Null(DfuImage.TryParse(Pattern(2048, 0x99)));
            Assert.Null(DfuImage.TryParse(Pattern(16, 0x11)));
        }

        [Fact]
        public void Real_Sdr_Dfu_Samples_IfAvailable()
        {
            var DfuPlugin = new NyaFsDfuPlugin();
            var CpuPlugin = new NyaFsCpuFirmwarePlugin();
            var EnvPlugin = new UbootEnvImagePlugin();

            var HackrfPath = Sample("sdr-hackrf-one-usb.dfu");
            if (HackrfPath != null)
            {
                var Raw = File.ReadAllBytes(HackrfPath);
                var Dfu = DfuImage.TryParse(Raw);
                Assert.NotNull(Dfu);
                Assert.Equal("lpc-dfu+suffix", Dfu.Layout);
                Assert.Equal("1a3f", Dfu.LpcPrefixVariant);
                Assert.Equal(90, Dfu.LpcBlocks);
                Assert.Equal(45752, Dfu.PayloadSize);
                Assert.Equal(16, Dfu.PayloadOffset);
                Assert.Equal(0x1FC9, Dfu.SuffixInfo.IdVendor);
                Assert.Equal(0x000C, Dfu.SuffixInfo.IdProduct);
                Assert.Equal(0x0100, Dfu.SuffixInfo.BcdDfu);

                var Node = Inspect("hackrf_one_usb.dfu", Raw, DfuPlugin, CpuPlugin);
                Assert.Equal("dfu", Node.Format);
                Assert.Single(Node.Children);
                var Fw = Node.Children[0];
                Assert.Equal("firmware.bin", Fw.Name);
                Assert.Equal("cpu-firmware", Fw.Format);
                Assert.Equal("strong", Fw.Options["confidence"]);
                Assert.Equal("arm-cortex-m", Fw.Options["arch"]);
                Assert.Equal("0x10087fe0", Fw.Options["stack"]);
            }

            var AirspyPath = Sample("sdr-airspy-spiflash.hdr");
            if (AirspyPath != null)
            {
                var Raw = File.ReadAllBytes(AirspyPath);
                var Dfu = DfuImage.TryParse(Raw);
                Assert.NotNull(Dfu);
                Assert.Equal("lpc-dfu", Dfu.Layout);
                Assert.Equal("1a3f", Dfu.LpcPrefixVariant);
                Assert.Equal(27, Dfu.LpcBlocks);
                Assert.Equal(13452, Dfu.PayloadSize);
                Assert.Equal(16, Dfu.PayloadOffset);
                Assert.False(Dfu.HasSuffix);
                Assert.Equal(0x40, Raw[16]);
                Assert.Equal(0x2A, Raw[17]);
                var Node = Inspect("iram_dfu_util_spiflash.bin.hdr", Raw, DfuPlugin, CpuPlugin);
                Assert.Equal("dfu", Node.Format);
                var Fw = Node.Children.Single();
                Assert.Equal("cpu-firmware", Fw.Format);
                Assert.Equal("arm-cortex-m", Fw.Options["arch"]);
                Assert.Equal("xip-flash", Fw.Options["family"]);
            }

            var EnvPath = Sample("sdr-uboot-env.dfu");
            if (EnvPath != null)
            {
                var Raw = File.ReadAllBytes(EnvPath);
                var Dfu = DfuImage.TryParse(Raw);
                Assert.NotNull(Dfu);
                Assert.Equal("dfu-suffix", Dfu.Layout);
                Assert.True(Dfu.HasSuffix);
                Assert.False(Dfu.HasLpcPrefix);
                Assert.Equal(0, Dfu.PayloadOffset);
                Assert.Equal(131072, Dfu.PayloadSize);
                Assert.Equal(0x0456, Dfu.SuffixInfo.IdVendor);
                Assert.Equal(0xB673, Dfu.SuffixInfo.IdProduct);
                var Node = Inspect("uboot-env.dfu", Raw, DfuPlugin, EnvPlugin);
                Assert.Equal("dfu", Node.Format);
                var Fw = Node.Children.Single();
                Assert.Equal("env", Fw.Format);
                Assert.Contains("U-Boot environment", Fw.Description);
            }

            var PlutoPath = Sample("sdr-pluto.dfu");
            if (PlutoPath != null)
            {
                var Raw = File.ReadAllBytes(PlutoPath);
                var Dfu = DfuImage.TryParse(Raw);
                Assert.NotNull(Dfu);
                Assert.Equal("dfu-suffix", Dfu.Layout);
                Assert.Equal(14545510, Dfu.PayloadSize);
                Assert.Equal(0x0456, Dfu.SuffixInfo.IdVendor);
                Assert.Equal(0xB673, Dfu.SuffixInfo.IdProduct);
                var Node = Inspect("pluto.dfu", Raw, DfuPlugin);
                Assert.Equal("dfu", Node.Format);
                var Fw = Node.Children.Single();
                Assert.Equal("fit", Fw.Format);
                Assert.True(Fw.Children.Count >= 4);
                Assert.Contains(Fw.Children, C => C.Name.StartsWith("linux_kernel"));
            }

            var RawHackrf = Sample("sdr-hackrf-one-usb.bin");
            if (RawHackrf != null)
            {
                var Fw = CpuFirmwareImage.TryParse(File.ReadAllBytes(RawHackrf));
                Assert.NotNull(Fw);
                Assert.Equal("strong", Fw.Confidence);
                Assert.Equal("arm-cortex-m", Fw.Architecture);
            }
        }
    }
}
