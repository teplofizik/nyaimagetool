using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsDLink;
using System;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class DLinkSeamaFpkgTests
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

                foreach (var Dir in new[] { "tplink4", "dlink", "tplink" })
                {
                    var Corpus = System.IO.Path.Combine(Root, "test", Dir, Name);
                    if (System.IO.File.Exists(Corpus))
                        return Corpus;
                }
            }

            return null;
        }

        [Fact]
        public void Parses_Real_Dir600_Seama_If_Available()
        {
            var Path = Sample("DIR600_RevB_Firmware_218WWb01.bin");
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            var Fw = SeamaImage.TryParse(new ImageData(Data));
            Assert.NotNull(Fw);
            Assert.Equal(2, Fw.Records.Length);
            Assert.Contains("signature=wrgn49_dlob_dir600b", Fw.Records[0].Metadata);
            Assert.True((Fw.Records[0].Image == null) || (Fw.Records[0].Image.Length == 0));
            Assert.Equal(3653664, Fw.Records[1].Image.Length);
            Assert.Equal(0x5D, Fw.Records[1].Image[0]);
            Assert.Contains("dev=/dev/mtdblock/2", Fw.Records[1].Metadata);

            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsSeamaPlugin());
            var Root = new ImageInspector(Proc.Plugins).Inspect("dir600.bin", Data, "dir600.bin");
            Assert.Equal("seama", Root.Format);
            Assert.Equal(new[] { "kernel", "rootfs" }, Root.Children.Select(C => C.Name).ToArray());
            Assert.Equal("squashfs", Root.Children.Single(C => C.Name == "rootfs").Format);
        }

        [Fact]
        public void Parses_Real_Dir629_Seama_With_Trailing_Rootfs_If_Available()
        {
            var Path = TestCorpus.Resolve("private/router-quirks/dlink-dir629-a1-openwrt/factory.bin");
            if (!File.Exists(Path))
                return;

            var Data = File.ReadAllBytes(Path);
            var Fw = SeamaImage.TryParse(new ImageData(Data));
            Assert.NotNull(Fw);
            Assert.Equal(2, Fw.Records.Length);
            Assert.Equal(0x5AFFC4, Fw.Records[1].Image.Length);
            Assert.Equal(0x6D, Fw.Records[1].Image[0]);

            var Images = new NyaFsSeamaPlugin().GetImages(new ImageData(Data));
            Assert.Equal(new[] { "kernel", "rootfs" }, Images.Select(I => I.Name).ToArray());
            Assert.Equal(ImageKind.Kernel, Images[0].Kind);
            Assert.Equal(0x6D, Images[0].Content[0]);
            Assert.Equal("hsqs", Encoding.ASCII.GetString(Images[1].Content, 0, 4));
            Assert.Equal(Fw.Records[1].Image.Length, Images[0].Content.Length + Images[1].Content.Length);
        }

        [Fact]
        public void Parses_Real_Fpkg_If_Available()
        {
            var Path = Sample("fpkg-test.pkg");
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            var Fw = FpkgImage.TryParse(new ImageData(Data));
            Assert.NotNull(Fw);
            Assert.Equal("DFL-TEST", Fw.Name);
            Assert.Equal(3, Fw.Files.Length);
            Assert.Equal(new[] { "apple.txt", "banana.txt", "cherry.txt" }, Fw.Files.Select(F => F.Name).ToArray());
            Assert.Equal("apple\n", Encoding.ASCII.GetString(Fw.Files[0].Data));
            Assert.Equal("banana\n", Encoding.ASCII.GetString(Fw.Files[1].Data));
            Assert.Equal("cherry\n", Encoding.ASCII.GetString(Fw.Files[2].Data));

            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsFpkgPlugin());
            var Root = new ImageInspector(Proc.Plugins).Inspect("test.pkg", Data, "test.pkg");
            Assert.Equal("dlink-fpkg", Root.Format);
            Assert.Equal(3, Root.Children.Count(C => C.Name.EndsWith(".txt")));
        }

        [Fact]
        public void Parses_Synthetic_Seama()
        {
            var A = Encoding.ASCII.GetBytes("seama image");
            var Image = NyaFs.ImageFormat.Compressors.Lzma.CompressWithHeader(A);

            var Meta0 = Encoding.ASCII.GetBytes("signature=test");
            var Meta1 = Encoding.ASCII.GetBytes("dev=/dev/mtdblock/2");
            var Total = (12 + Meta0.Length) + (12 + 16 + Meta1.Length + Image.Length);
            var Data = new byte[Total];
            var Position = 0;

            WriteBe16(Data, 6, (ushort)Meta0.Length);
            WriteBe32(Data, 8, 0);
            Data[0] = 0x5E;
            Data[1] = 0xA3;
            Data[2] = 0xA4;
            Data[3] = 0x17;
            Buffer.BlockCopy(Meta0, 0, Data, 12, Meta0.Length);
            Position = 12 + Meta0.Length;

            Data[Position] = 0x5E;
            Data[Position + 1] = 0xA3;
            Data[Position + 2] = 0xA4;
            Data[Position + 3] = 0x17;
            WriteBe16(Data, Position + 6, (ushort)Meta1.Length);
            WriteBe32(Data, Position + 8, (uint)Image.Length);
            Buffer.BlockCopy(Meta1, 0, Data, Position + 12 + 16, Meta1.Length);
            Buffer.BlockCopy(Image, 0, Data, Position + 12 + 16 + Meta1.Length, Image.Length);

            var Fw = SeamaImage.TryParse(new ImageData(Data));
            Assert.NotNull(Fw);
            Assert.Equal(2, Fw.Records.Length);
            Assert.Equal(0, Fw.Records[0].Image?.Length ?? 0);
            Assert.Equal(Image.Length, Fw.Records[1].Image.Length);
        }

        [Fact]
        public void Rejects_Random()
        {
            var Random = new byte[0x1000];
            new System.Random(47).NextBytes(Random);
            Assert.False(SeamaImage.Detect(new ImageData(Random)));
            Assert.False(FpkgImage.Detect(new ImageData(Random)));
        }

        private static void WriteBe16(byte[] Data, int Offset, ushort Value)
        {
            Data[Offset] = (byte)(Value >> 8);
            Data[Offset + 1] = (byte)Value;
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
