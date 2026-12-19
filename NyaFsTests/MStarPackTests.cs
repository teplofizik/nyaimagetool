using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsMStar;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class MStarPackTests
    {
        private static byte[] Pattern(int Length, byte Seed = 0x61)
        {
            var Data = new byte[Length];
            byte State = Seed;
            for (int I = 0; I < Length; I++)
            {
                State = (byte)(State * 47 + 19);
                Data[I] = State;
            }
            return Data;
        }

        private static byte[] BuildPack(byte[] Payload, string PackTime = "20260102030405", string Storage = "spinand")
        {
            string Script =
                $"#PackTime {PackTime},{Storage}\n\n" +
                "# File Partition: test.es\n" +
                "fatload mmc 0 0x21000000 $(SdUpgradeImage) 0x1000 0x4000\n" +
                "nand erase.part TEST\n" +
                "# File Partition: set_config\n" +
                "setenv bootargs console=ttyS0\n" +
                "% <- this is end of script symbol\n";
            int DataOffset = 0x4000;
            var Data = new byte[DataOffset + Payload.Length];
            for (int I = 0; I < DataOffset; I++)
                Data[I] = 0xFF;
            var ScriptBytes = Encoding.ASCII.GetBytes(Script);
            Array.Copy(ScriptBytes, Data, Math.Min(ScriptBytes.Length, Data.Length));
            Buffer.BlockCopy(Payload, 0, Data, DataOffset, Payload.Length);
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
        public void PackTime_Script_And_Partitions_Are_Parsed()
        {
            var Payload = Pattern(0x1000, 0x77);
            var Data = BuildPack(Payload);

            var Fw = MStarPackImage.TryParse(Data);
            Assert.NotNull(Fw);
            Assert.Equal("20260102030405", Fw.PackTime);
            Assert.Equal("spinand", Fw.Storage);
            Assert.Single(Fw.Partitions);
            Assert.Equal("test", Fw.Partitions[0].Name);
            Assert.Equal(0x4000, Fw.Partitions[0].Offset);
            Assert.Equal(0x1000, Fw.Partitions[0].Size);
            Assert.False(Fw.HasFooter);

            var Plugin = new NyaFsPackTimePlugin();
            Assert.True(Plugin.DetectImage(new ImageData(Data)));
            var Children = Plugin.GetImages(new ImageData(Data));
            Assert.Equal(2, Children.Length);
            Assert.Equal("script.txt", Children[0].Name);
            Assert.StartsWith("#PackTime 20260102030405,spinand", Encoding.ASCII.GetString(Children[0].Open().Materialize()));
            Assert.Equal("test.bin", Children[1].Name);
            Assert.Equal(Payload, Children[1].Open().Materialize());

            var Opt = Options(Plugin, Data);
            Assert.Equal("70mai-pack", Opt["format"]);
            Assert.Equal("20260102030405", Opt["pack-time"]);
            Assert.Equal("spinand", Opt["storage"]);
            Assert.Equal("1", Opt["partitions"]);
            Assert.Contains("name=test", Opt["partition0"]);

            var Node = Inspect("FW.bin", Data, Plugin);
            Assert.Equal("packtime", Node.Format);
            Assert.Contains("PackTime", Node.Description);
            Assert.Equal(2, Node.Children.Count);
            Assert.Equal(Payload, Node.Children[1].Source.Materialize());
        }

        [Fact]
        public void PackTime_Rejects_Malformed_Images()
        {
            var Data = BuildPack(Pattern(0x1000));

            var NoMarker = Encoding.ASCII.GetBytes("#PackTime 20260102030405,spinand\n# File Partition: test.es\n");
            Assert.Null(MStarPackImage.TryParse(NoMarker));
            Assert.Null(MStarPackImage.TryParse(Pattern(0x5000)));

            var BadStart = (byte[])Data.Clone();
            BadStart[0] = (byte)'!';
            Assert.Null(MStarPackImage.TryParse(BadStart));

            var BadRange = Encoding.ASCII.GetBytes(
                "#PackTime 20260102030405,spinand\n" +
                "# File Partition: x.es\n" +
                "fatload mmc 0 0x21000000 $(SdUpgradeImage) 0x100000 0x4000\n" +
                "% <- this is end of script symbol\n");
            var Bad = new byte[0x5000];
            Array.Copy(BadRange, Bad, Math.Min(BadRange.Length, Bad.Length));
            Assert.Null(MStarPackImage.TryParse(Bad.Take(0x4500).ToArray()));
        }

        [Fact]
        public void Real_70mai_A800S_PackTime_Firmware_IfAvailable()
        {
            var PathName = Sample("dashcam-70mai-a800s.bin");
            if (PathName == null)
                return;

            var Raw = File.ReadAllBytes(PathName);
            var Fw = MStarPackImage.TryParse(Raw);
            Assert.NotNull(Fw);
            Assert.Equal("20260824145138", Fw.PackTime);
            Assert.Equal("spinand", Fw.Storage);
            Assert.Equal(10, Fw.Partitions.Length);
            Assert.Equal(new[]
            {
                ("cis", 0x4000L, 0x5200L, "MStar CIS"),
                ("ipl", 0xA000L, 0x4DD0L, "data"),
                ("ipl_cust", 0xF000L, 0x5120L, "data"),
                ("uboot", 0x15000L, 0x34954L, "uImage"),
                ("kernel", 0x4A000L, 0x215217L, "uImage"),
                ("rootfs", 0x260000L, 0x6F0A78L, "gzip"),
                ("misc", 0x951000L, 0x160000L, "data"),
                ("customer", 0xAB1000L, 0x2738000L, "SquashFS"),
                ("edog", 0x31E9000L, 0x193000L, "UBIFS"),
                ("miservice", 0x337C000L, 0x193000L, "UBIFS")
            }, Fw.Partitions.Select(P => (P.Name, P.Offset, P.Size, P.Kind)).ToArray());

            Assert.True(Fw.HasFooter);
            Assert.Equal("c495544e3b33663820a85e2ad0129b46", Fw.FooterMd5);
            Assert.Equal(55635992, Fw.FooterFileSize);

            var Plugin = new NyaFsPackTimePlugin();
            var Children = Plugin.GetImages(new ImageData(Raw));
            Assert.Equal(11, Children.Length);
            Assert.Equal("script.txt", Children[0].Name);
            Assert.Equal("cis.bin", Children[1].Name);
            var CisHead = Children[1].Open().ReadArray(0, 16);
            Assert.Equal("MSTARSEMIUSFDCIS", Encoding.ASCII.GetString(CisHead));
            var UbootChild = Children.Single(C => C.Name == "uboot.bin");
            Assert.Contains("uImage", UbootChild.Description);
            var Edog = Children.Single(C => C.Name == "edog.bin");
            var EdogHead = Edog.Open().ReadArray(0, 4);
            Assert.Equal(new byte[] { 0x31, 0x18, 0x10, 0x06 }, EdogHead);

            var Opt = Options(Plugin, Raw);
            Assert.Equal("70mai-pack", Opt["format"]);
            Assert.Equal("10", Opt["partitions"]);
            Assert.Equal("c495544e3b33663820a85e2ad0129b46", Opt["my-md5"]);
            Assert.Contains("type=SquashFS", Opt["partition7"]);
            Assert.Contains("name=edog", Opt["partition8"]);
        }
    }
}
