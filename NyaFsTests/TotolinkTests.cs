using System;
using System.IO;
using System.Linq;
using System.Text;
using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsTotolink;
using Xunit;

namespace NyaFsTests
{
    public class TotolinkTests
    {
        private static byte[] BuildWeb(bool UserData)
        {
            const int KernelOffset = 0x1000;
            const int RootfsOffset = 0x2000;
            var Data = new byte[0x3000];
            if (UserData)
            {
                WriteLe32(Data, 0, 0x400);
                Encoding.ASCII.GetBytes("0123456789abcdef0123456789abcdef").CopyTo(Data, 4);
                Encoding.ASCII.GetBytes("USERDATABIN-TEST").CopyTo(Data, 0x2C);
            }
            else
            {
                Encoding.ASCII.GetBytes("COMPDS\0").CopyTo(Data, 0);
            }

            Encoding.ASCII.GetBytes("cr6c").CopyTo(Data, KernelOffset);
            WriteBe32(Data, KernelOffset + 4, 0x80500000);
            WriteBe32(Data, KernelOffset + 8, 0x10000);
            WriteBe32(Data, KernelOffset + 12, RootfsOffset - KernelOffset - 16);
            Encoding.ASCII.GetBytes("kernel-code").CopyTo(Data, KernelOffset + 16);

            var Root = RootfsOffset;
            Encoding.ASCII.GetBytes("hsqs").CopyTo(Data, Root);
            WriteLe32(Data, Root + 12, 0x20000);
            WriteLe16(Data, Root + 20, 2);
            WriteLe16(Data, Root + 22, 17);
            WriteLe16(Data, Root + 28, 4);
            WriteLe16(Data, Root + 30, 0);
            WriteLe32(Data, Root + 40, 0x800);
            Encoding.ASCII.GetBytes("PRODUCT_ROOTFS_VERSION").CopyTo(Data, Root + 0x800);
            return Data;
        }

        [Fact]
        public void Parses_Synthetic_UserData_And_Compds()
        {
            var Data = BuildWeb(true);
            var Fw = TotolinkFirmwareImage.TryParse(new ImageData(Data));
            Assert.NotNull(Fw);
            Assert.Equal("userdata", Fw.Variant);
            Assert.Equal("USERDATABIN-TEST", Fw.Product);
            Assert.Equal("0123456789abcdef0123456789abcdef", Fw.Md5);
            Assert.Equal(new[] { "kernel", "rootfs", "config" }, Fw.Partitions.Select(P => P.Name).ToArray());
            Assert.Equal(0x1000, Fw.Partitions[0].Offset);
            Assert.Equal(0x1000, Fw.Partitions[0].Size);
            Assert.Equal(0x2000, Fw.Partitions[1].Offset);
            Assert.Equal(0x800, Fw.Partitions[1].Size);
            Assert.Equal(0x2800, Fw.Partitions[2].Offset);
            Assert.Equal(0x800, Fw.Partitions[2].Size);

            var Plugin = new NyaFsTotolinkPlugin();
            Assert.True(Plugin.DetectImage(new ImageData(Data)));
            var Images = Plugin.GetImages(new ImageData(Data));
            Assert.Equal(new[] { "kernel", "rootfs", "config" }, Images.Select(I => I.Name).ToArray());
            Assert.Equal(ImageKind.Kernel, Images[0].Kind);
            Assert.Equal("hsqs", Encoding.ASCII.GetString(Images[1].Content, 0, 4));

            var Compds = BuildWeb(false);
            var Cf = TotolinkFirmwareImage.TryParse(new ImageData(Compds));
            Assert.NotNull(Cf);
            Assert.Equal("compds", Cf.Variant);
            Assert.Null(Cf.Product);
            Assert.Equal(3, Cf.Partitions.Length);
        }

        [Fact]
        public void Parses_Real_N600R_Web_If_Available()
        {
            var Path = TestCorpus.Resolve("private/router-quirks/totolink-n600r/firmware.web");
            if (!File.Exists(Path))
                return;

            var Data = File.ReadAllBytes(Path);
            var Fw = TotolinkFirmwareImage.TryParse(new ImageData(Data));
            Assert.NotNull(Fw);
            Assert.Equal("userdata", Fw.Variant);
            Assert.Equal("USERDATABIN-C8160R-1C", Fw.Product);
            Assert.Equal("d7925ba0e50595d24adf7f138efda54d", Fw.Md5);
            Assert.Equal(0x4804C, Fw.Partitions[0].Offset);
            Assert.Equal(0x163886, Fw.Partitions[1].Offset);
            Assert.Equal(0x1F0987, Fw.Partitions[1].Size);
            Assert.Equal("hsqs", Encoding.ASCII.GetString(Data, 0x163886, 4));

            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsTotolinkPlugin());
            var Root = new ImageInspector(Proc.Plugins).Inspect("firmware.web", Data, "firmware.web");
            Assert.Equal("totolink", Root.Format);
            Assert.Equal("squashfs", Root.Children.Single(C => C.Name == "rootfs").Format);

            var Script = new ScriptParser(new ScriptBaseAll()).ParseScript("test", new[] { "load \"" + Path + "\"" });
            Proc.Process(Script);
            var Fs = Proc.GetFs();
            Assert.True(Fs.Loaded);
            Assert.NotNull(Fs.GetElement("etc"));

            var Tr = TestCorpus.Resolve("private/router-quirks/totolink-n600r/transition.web");
            if (File.Exists(Tr))
            {
                var TD = File.ReadAllBytes(Tr);
                var TF = TotolinkFirmwareImage.TryParse(new ImageData(TD));
                Assert.NotNull(TF);
                Assert.Equal("compds", TF.Variant);
                Assert.Equal(0x8000, TF.Partitions[0].Offset);
                Assert.Equal(0x12383A, TF.Partitions[1].Offset);
                Assert.Equal(0x1F447E, TF.Partitions[1].Size);
            }
        }

        [Fact]
        public void Rejects_Random()
        {
            var Random = new byte[0x1000];
            new Random(78).NextBytes(Random);
            Assert.Null(TotolinkFirmwareImage.TryParse(new ImageData(Random)));
            Assert.False(new NyaFsTotolinkPlugin().DetectImage(new ImageData(Random)));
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
