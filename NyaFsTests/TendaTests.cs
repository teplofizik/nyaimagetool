using System;
using System.IO;
using System.Linq;
using System.Text;
using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsTenda;
using Xunit;

namespace NyaFsTests
{
    public class TendaTests
    {
        private static void WriteSquashSuperblock(byte[] Data, int Offset, uint Used, byte[] Magic = null)
        {
            Magic = Magic ?? Encoding.ASCII.GetBytes("hsqs");
            Buffer.BlockCopy(Magic, 0, Data, Offset, 4);
            WriteLe32(Data, Offset + 12, 0x20000);
            WriteLe16(Data, Offset + 20, 4);
            WriteLe16(Data, Offset + 22, 17);
            WriteLe16(Data, Offset + 28, 4);
            WriteLe16(Data, Offset + 30, 0);
            WriteLe32(Data, Offset + 40, Used);
        }

        [Fact]
        public void Parses_Synthetic_Cr6c_And_Cs6c_Containers()
        {
            var Data = new byte[0x2000];
            Encoding.ASCII.GetBytes("cr6c").CopyTo(Data, 0);
            WriteBe32(Data, 4, 0x80A00000);
            WriteBe32(Data, 8, 0x30000);
            WriteBe32(Data, 12, 0xFF0);
            WriteSquashSuperblock(Data, 0x1000, 0x800);

            var Fw = TendaFirmwareImage.TryParse(new ImageData(Data));
            Assert.NotNull(Fw);
            Assert.Equal("cr6c", Fw.Container);
            Assert.Equal(0x80A00000u, Fw.LoadAddress);
            Assert.Equal(0x30000u, Fw.FlashOffset);
            Assert.Equal(new[] { "kernel", "rootfs" }, Fw.Partitions.Select(P => P.Name).ToArray());
            Assert.Equal(0, Fw.Partitions[0].Offset);
            Assert.Equal(0x1000, Fw.Partitions[0].Size);
            Assert.Equal(0x1000, Fw.Partitions[1].Offset);
            Assert.Equal(0x800, Fw.Partitions[1].Size);

            var Hyb = new byte[0x3000];
            Encoding.ASCII.GetBytes("cs6c").CopyTo(Hyb, 0);
            WriteBe32(Hyb, 4, 0x80A00000);
            WriteBe32(Hyb, 8, 0x30000);
            WriteBe32(Hyb, 12, 0x2FF0);
            Encoding.ASCII.GetBytes("hsqsFAKE").CopyTo(Hyb, 0x800);
            WriteSquashSuperblock(Hyb, 0x2000, 0x800);

            var Hfw = TendaFirmwareImage.TryParse(new ImageData(Hyb));
            Assert.NotNull(Hfw);
            Assert.Equal("cs6c", Hfw.Container);
            Assert.Equal(0x2000, Hfw.Partitions[1].Offset);
            Assert.Equal(0x800, Hfw.Partitions[1].Size);

            var Plugin = new NyaFsTendaPlugin();
            Assert.True(Plugin.DetectImage(new ImageData(Hyb)));
            var Images = Plugin.GetImages(new ImageData(Hyb));
            Assert.Equal(new[] { "kernel", "rootfs" }, Images.Select(I => I.Name).ToArray());
            Assert.Equal(ImageKind.Kernel, Images[0].Kind);
            Assert.Equal("cs6c", Encoding.ASCII.GetString(Images[0].Content, 0, 4));
            Assert.Equal("hsqs", Encoding.ASCII.GetString(Images[1].Content, 0, 4));
        }

        [Fact]
        public void Parses_Synthetic_UImage_Trx_And_UImage_Cs6c()
        {
            var Trx = new byte[0x200];
            Encoding.ASCII.GetBytes("HDR0").CopyTo(Trx, 0);
            WriteLe32(Trx, 4, (uint)Trx.Length);
            WriteLe16(Trx, 12, 0);
            WriteLe16(Trx, 14, 1);
            WriteLe32(Trx, 16, 0x1C);
            WriteLe32(Trx, 20, 0x80);
            Encoding.ASCII.GetBytes("kernel-lzma").CopyTo(Trx, 0x1C);
            WriteSquashSuperblock(Trx, 0x80, 0x100);

            var Data = new byte[64 + Trx.Length];
            WriteBe32(Data, 0, 0x27051956);
            WriteBe32(Data, 12, (uint)Trx.Length);
            Trx.CopyTo(Data, 64);

            var Fw = TendaFirmwareImage.TryParse(new ImageData(Data));
            Assert.NotNull(Fw);
            Assert.Equal("uimage-trx", Fw.Container);
            Assert.Equal(new[] { "kernel", "rootfs" }, Fw.Partitions.Select(P => P.Name).ToArray());
            Assert.Equal(64 + 0x1C, Fw.Partitions[0].Offset);
            Assert.Equal(0x80 - 0x1C, Fw.Partitions[0].Size);
            Assert.Equal(64 + 0x80, Fw.Partitions[1].Offset);
            Assert.Equal(0x100, Fw.Partitions[1].Size);

            // The same uImage wrapper around a cs6c payload (AC10 webupgrade).
            var Cs = new byte[0x2000];
            Encoding.ASCII.GetBytes("cs6c").CopyTo(Cs, 0);
            WriteBe32(Cs, 4, 0x80A00000);
            WriteBe32(Cs, 8, 0x30000);
            WriteBe32(Cs, 12, 0xFF0);
            WriteSquashSuperblock(Cs, 0x1000, 0x800);
            var Wrapped = new byte[64 + Cs.Length];
            WriteBe32(Wrapped, 0, 0x27051956);
            WriteBe32(Wrapped, 12, (uint)Cs.Length);
            Cs.CopyTo(Wrapped, 64);

            var Wf = TendaFirmwareImage.TryParse(new ImageData(Wrapped));
            Assert.NotNull(Wf);
            Assert.Equal("uimage-cs6c", Wf.Container);
            Assert.Equal(64, Wf.Partitions[0].Offset);
            Assert.Equal(64 + 0x1000, Wf.Partitions[1].Offset);
            Assert.Equal(0x800, Wf.Partitions[1].Size);
        }

        [Fact]
        public void Parses_Real_Ac15_And_Ac10_If_Available()
        {
            var Ac15 = TestCorpus.Resolve("private/router-quirks/tenda-ac15/firmware.bin");
            if (File.Exists(Ac15))
            {
                var Data = File.ReadAllBytes(Ac15);
                var Fw = TendaFirmwareImage.TryParse(new ImageData(Data));
                Assert.NotNull(Fw);
                Assert.Equal("uimage-trx", Fw.Container);
                Assert.Equal(64 + 0x1C, Fw.Partitions[0].Offset);
                Assert.Equal(0x1C9D14, Fw.Partitions[1].Offset);
                Assert.Equal(0x847528, Fw.Partitions[1].Size);
                Assert.Equal("hsqs", Encoding.ASCII.GetString(Data, 0x1C9D14, 4));

                var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
                Proc.Plugins.Load(new NyaFsTendaPlugin());
                var Root = new ImageInspector(Proc.Plugins).Inspect("ac15.bin", Data, "ac15.bin");
                Assert.Equal("tenda", Root.Format);
                Assert.Equal("squashfs", Root.Children.Single(C => C.Name == "rootfs").Format);

                var Script = new ScriptParser(new ScriptBaseAll()).ParseScript("test", new[] { "load \"" + Ac15 + "\"" });
                Proc.Process(Script);
                var Fs = Proc.GetFs();
                Assert.True(Fs.Loaded);
                Assert.NotNull(Fs.GetElement("etc"));
            }

            var Factory = TestCorpus.Resolve("private/router-quirks/tenda-ac10-v1-hybrid/factory.bin");
            if (File.Exists(Factory))
            {
                var Data = File.ReadAllBytes(Factory);
                var Fw = TendaFirmwareImage.TryParse(new ImageData(Data));
                Assert.NotNull(Fw);
                Assert.Equal("cs6c", Fw.Container);
                Assert.Equal(0x1B0284, Fw.Partitions[1].Offset);
                Assert.Equal(0x398F60, Fw.Partitions[1].Size);

                var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
                Proc.Plugins.Load(new NyaFsTendaPlugin());
                var Root = new ImageInspector(Proc.Plugins).Inspect("ac10.bin", Data, "ac10.bin");
                Assert.Equal("squashfs", Root.Children.Single(C => C.Name == "rootfs").Format);

                var Script = new ScriptParser(new ScriptBaseAll()).ParseScript("test", new[] { "load \"" + Factory + "\"" });
                Proc.Process(Script);
                var Fs = Proc.GetFs();
                Assert.True(Fs.Loaded);
                Assert.NotNull(Fs.GetElement("etc"));
            }

            var Web = TestCorpus.Resolve("private/router-quirks/tenda-ac10-v1-hybrid/webupgrade.bin");
            if (File.Exists(Web))
            {
                var Data = File.ReadAllBytes(Web);
                var Fw = TendaFirmwareImage.TryParse(new ImageData(Data));
                Assert.NotNull(Fw);
                Assert.Equal("uimage-cs6c", Fw.Container);
                Assert.Equal(64, Fw.Partitions[0].Offset);
                Assert.Equal(0x1B02C4, Fw.Partitions[1].Offset);
                Assert.Equal(0x398F60, Fw.Partitions[1].Size);
            }

            var Stock = TestCorpus.Resolve("private/router-quirks/tenda-ac10-v1-stock/firmware.bin");
            if (File.Exists(Stock))
            {
                var Data = File.ReadAllBytes(Stock);
                var Fw = TendaFirmwareImage.TryParse(new ImageData(Data));
                Assert.NotNull(Fw);
                Assert.Equal("cr6c", Fw.Container);
                Assert.Equal(0, Fw.Partitions[0].Offset);
                Assert.Equal(0x20BC12, Fw.Partitions[1].Offset);
                Assert.Equal(0x530164, Fw.Partitions[1].Size);
                Assert.Equal("hsqs", Encoding.ASCII.GetString(Data, 0x20BC12, 4));
            }
        }

        [Fact]
        public void Rejects_Random()
        {
            var Random = new byte[0x1000];
            new Random(77).NextBytes(Random);
            Assert.Null(TendaFirmwareImage.TryParse(new ImageData(Random)));
            Assert.False(new NyaFsTendaPlugin().DetectImage(new ImageData(Random)));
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

        private static void WriteBe32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)(Value >> 24);
            Data[Offset + 1] = (byte)(Value >> 16);
            Data[Offset + 2] = (byte)(Value >> 8);
            Data[Offset + 3] = (byte)Value;
        }
    }
}
