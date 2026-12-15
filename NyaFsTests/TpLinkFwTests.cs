using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsTpLinkFw;
using System;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class TpLinkFwTests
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

                foreach (var Dir in new[] { "tplink", "tplink2" })
                {
                    var Corpus = System.IO.Path.Combine(Root, "test", Dir, Name);
                    if (System.IO.File.Exists(Corpus))
                        return Corpus;
                }
            }

            var Legacy = System.IO.Path.Combine(@"F:\NYAFS\tplink", Name);
            return System.IO.File.Exists(Legacy) ? Legacy : null;
        }

        [Fact]
        public void Parses_Real_Archer_C7_Factory_If_Available()
        {
            var Path = Sample("c7-factory-eu.bin");
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            var Fw = TpLinkFirmwareImage.TryParse(new ImageData(Data));
            Assert.NotNull(Fw);
            Assert.Equal(1, Fw.Version);
            Assert.Equal("OpenWrt", Fw.Vendor);
            Assert.Equal(0x200, Fw.Partitions.Single(P => P.Name == "kernel").Offset);
            Assert.Equal(0x1459A6, Fw.Partitions.Single(P => P.Name == "kernel").Size);
            Assert.Equal(0x145BA8, Fw.Partitions.Single(P => P.Name == "rootfs").Offset);

            var Plugin = new NyaFsTpLinkFwPlugin();
            Assert.True(Plugin.DetectImage(new ImageData(Data)));
            var Names = Plugin.GetImages(new ImageData(Data)).Select(C => C.Name).ToArray();
            Assert.Contains("kernel", Names);
            Assert.Contains("rootfs", Names);

            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(Plugin);
            var Root = new ImageInspector(Proc.Plugins).Inspect("c7-factory-eu.bin", Data, "c7-factory-eu.bin");
            Assert.Equal("tplink-fw", Root.Format);
            var Rootfs = Root.Children.Single(C => C.Name == "rootfs");
            Assert.Equal("squashfs", Rootfs.Format);

            var Script = new ScriptParser(new ScriptBaseAll()).ParseScript("test", new[] { "load \"" + Path + "\"" });
            Proc.Process(Script);
            var Fs = Proc.GetFs();
            Assert.True(Fs.Loaded);
            Assert.NotNull(Fs.GetElement("etc"));
        }

        [Fact]
        public void Parses_Synthetic_V2()
        {
            const int KernelOffset = 0x200;
            const int KernelLength = 0x123;
            const int RootfsOffset = 0x400;
            const int RootfsLength = 0x321;
            var Data = new byte[0x800];

            Encoding.ASCII.GetBytes("ver. 2.0").CopyTo(Data, 0x04);
            WriteBe32(Data, 0x34, 0x75000002);
            WriteBe32(Data, 0x38, 1);
            WriteBe32(Data, 0x70, (uint)Data.Length);
            WriteBe32(Data, 0x74, KernelOffset);
            WriteBe32(Data, 0x78, KernelLength);
            WriteBe32(Data, 0x7C, RootfsOffset);
            WriteBe32(Data, 0x80, RootfsLength);
            WriteLe32(Data, 0x00, 2);

            var Fw = TpLinkFirmwareImage.TryParse(new ImageData(Data));
            Assert.NotNull(Fw);
            Assert.Equal(2, Fw.Version);
            Assert.Equal(0x75000002u, Fw.HwId);
            Assert.Equal(KernelLength, Fw.Partitions.Single(P => P.Name == "kernel").Size);
            Assert.Equal(RootfsLength, Fw.Partitions.Single(P => P.Name == "rootfs").Size);
        }

        [Fact]
        public void Parses_Synthetic_V3_Second_Header()
        {
            const int KernelLength = 0x200;
            const int RootfsLength = 0x300;
            const int KernelRelative = 0x200;
            const int RootfsRelative = KernelRelative + KernelLength;
            var Data = new byte[0x20400 + KernelLength + RootfsLength];

            Encoding.ASCII.GetBytes("ver. 2.0").CopyTo(Data, 0x04);
            WriteLe32(Data, 0x00, 3);
            WriteBe32(Data, 0x88, 0x20000);      // bootloader length
            WriteBe32(Data, 0x70, (uint)Data.Length);  // fw_length

            var Second = 0x20200;
            Encoding.ASCII.GetBytes("ver. 2.0").CopyTo(Data, Second + 0x04);
            WriteLe32(Data, Second, 3);
            WriteBe32(Data, Second + 0x70, (uint)(Data.Length - Second));
            WriteBe32(Data, Second + 0x74, KernelRelative);
            WriteBe32(Data, Second + 0x78, KernelLength);
            WriteBe32(Data, Second + 0x7C, RootfsRelative);
            WriteBe32(Data, Second + 0x80, RootfsLength);

            var Fw = TpLinkFirmwareImage.TryParse(new ImageData(Data));
            Assert.NotNull(Fw);
            Assert.Equal(3, Fw.Version);
            Assert.Equal(0x20400, Fw.Partitions.Single(P => P.Name == "kernel").Offset);
            Assert.Equal(KernelLength, Fw.Partitions.Single(P => P.Name == "kernel").Size);
            Assert.Equal(0x20400 + KernelLength, Fw.Partitions.Single(P => P.Name == "rootfs").Offset);
            Assert.Equal(RootfsLength, Fw.Partitions.Single(P => P.Name == "rootfs").Size);
            Assert.Equal(0x20000, Fw.Partitions.Single(P => P.Name == "bootloader").Size);
        }

        [Fact]
        public void Parses_Real_Padavan_V3_If_Available()
        {
            var Path = Sample("wr845n-padavan.bin");
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            var Fw = TpLinkFirmwareImage.TryParse(new ImageData(Data));
            Assert.NotNull(Fw);
            Assert.Equal(3, Fw.Version);
            Assert.Equal(0x200, Fw.Partitions.Single(P => P.Name == "kernel").Offset);
            Assert.Equal(0xF54C0L, Fw.Partitions.Single(P => P.Name == "kernel").Size);
            Assert.Equal(0xF56C0L, Fw.Partitions.Single(P => P.Name == "rootfs").Offset);

            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsTpLinkFwPlugin());
            var Root = new ImageInspector(Proc.Plugins).Inspect("wr845n.bin", Data, "wr845n.bin");
            Assert.Equal("tplink-fw", Root.Format);
            var Rootfs = Root.Children.Single(C => C.Name == "rootfs");
            Assert.Equal("squashfs", Rootfs.Format);
        }

        [Fact]
        public void Finds_Rootfs_When_Header_Offset_Is_Stale()
        {
            var Data = new byte[0x1000];
            Encoding.ASCII.GetBytes("TP-LINK Technologies").CopyTo(Data, 0x04);
            Encoding.ASCII.GetBytes("ver. 1.0").CopyTo(Data, 0x1C);
            WriteBe32(Data, 0x70, 0);          // fw_length is not trusted
            WriteBe32(Data, 0x7C, 0x1000);
            WriteBe32(Data, 0x80, 0x200);      // kernel
            WriteBe32(Data, 0x84, 0x100);
            WriteBe32(Data, 0x88, 0xC00);      // stale rootfs offset (empty)
            WriteBe32(Data, 0x8C, 0x200);
            WriteLe32(Data, 0x00, 1);

            // Real SquashFS 4 superblock further down (no valid FS at 0x1000).
            WriteLe32(Data, 0x400, 0x73717368); // hsqs
            WriteLe16(Data, 0x400 + 0x16, 18);  // block_log
            WriteLe16(Data, 0x400 + 0x1C, 4);   // version major
            WriteLe64(Data, 0x400 + 0x28, 0x200);

            var Fw = TpLinkFirmwareImage.TryParse(new ImageData(Data));
            Assert.NotNull(Fw);
            var Rootfs = Fw.Partitions.Single(P => P.Name == "rootfs");
            Assert.Equal(0x400L, Rootfs.Offset);
            Assert.Equal(0x200L, Rootfs.Size);
        }

        [Fact]
        public void Parses_V3_Header_Without_Second_Header()
        {
            const int KernelLength = 0x100;
            const int RootfsLength = 0x100;
            var Data = new byte[0x800];
            Encoding.ASCII.GetBytes("ver. 2.0").CopyTo(Data, 0x04);
            WriteLe32(Data, 0x00, 3);
            WriteBe32(Data, 0x70, (uint)Data.Length);
            WriteBe32(Data, 0x74, 0x200);
            WriteBe32(Data, 0x78, KernelLength);
            WriteBe32(Data, 0x7C, 0x400);
            WriteBe32(Data, 0x80, RootfsLength);

            var Fw = TpLinkFirmwareImage.TryParse(new ImageData(Data));
            Assert.NotNull(Fw);
            Assert.Equal(3, Fw.Version);
            Assert.Equal(0x200, Fw.Partitions.Single(P => P.Name == "kernel").Offset);
            Assert.Equal(0x400, Fw.Partitions.Single(P => P.Name == "rootfs").Offset);
        }

        [Fact]
        public void Parses_Real_WR840N_Sysupgrade_If_Available()
        {
            var Path = Sample("wr840n-v62-sysupgrade.bin");
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            var Fw = TpLinkFirmwareImage.TryParse(new ImageData(Data));
            Assert.NotNull(Fw);
            Assert.Equal(3, Fw.Version);
            Assert.Equal(0x200L, Fw.Partitions.Single(P => P.Name == "kernel").Offset);
            Assert.Equal(0x1474E0L, Fw.Partitions.Single(P => P.Name == "rootfs").Offset);

            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsTpLinkFwPlugin());
            var Root = new ImageInspector(Proc.Plugins).Inspect("wr840n.bin", Data, "wr840n.bin");
            Assert.Equal("tplink-fw", Root.Format);
            Assert.Equal("squashfs", Root.Children.Single(C => C.Name == "rootfs").Format);
        }

        [Fact]
        public void Rejects_Random()
        {
            var Random = new byte[0x1000];
            new System.Random(31).NextBytes(Random);
            Assert.False(TpLinkFirmwareImage.Detect(new ImageData(Random)));
        }

        private static void WriteLe32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
            Data[Offset + 2] = (byte)(Value >> 16);
            Data[Offset + 3] = (byte)(Value >> 24);
        }

        private static void WriteLe16(byte[] Data, int Offset, ushort Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
        }

        private static void WriteLe64(byte[] Data, int Offset, ulong Value)
        {
            WriteLe32(Data, Offset, (uint)Value);
            WriteLe32(Data, Offset + 4, (uint)(Value >> 32));
        }

        private static void WriteBe32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)(Value >> 24);
            Data[Offset + 1] = (byte)(Value >> 16);
            Data[Offset + 2] = (byte)(Value >> 8);
            Data[Offset + 3] = (byte)Value;
        }
    }
}
