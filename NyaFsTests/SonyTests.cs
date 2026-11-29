using NyaFs.Filesystem.SquashFs;
using NyaFs.Filesystem.SquashFs.Types;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Helper;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsSony;
using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class SonyTests
    {
        private static byte[] Fixture(string Name) =>
            File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "sony", Name));

        [Fact]
        public void SonyDat_Decrypts_Fixture()
        {
            var Data = Fixture("ilce-test.dat");
            var Image = SonyDatImage.TryParse(new ImageData(Data));

            Assert.NotNull(Image);
            Assert.Equal(0x41030035, Image.Model);
            Assert.Equal(0, Image.Region);
            Assert.Equal("3.21", Image.Version);
            Assert.False(Image.IsLens);
            Assert.False(Image.IsAccessory);
            Assert.Equal("CXD90014", Image.Crypter);
            Assert.Contains((0x054C, 0x07C4), Image.NormalUsbDescriptors);
            Assert.Contains((0x054C, 0x03E2), Image.UpdaterUsbDescriptors);

            Assert.Equal(10240, Image.FirmwareTar.Length);
            Assert.Equal(4096, Image.UpdaterImg.Length);
            Assert.Equal("hello.txt", Encoding.ASCII.GetString(Image.FirmwareTar, 0, 9));
        }

        [Fact]
        public void SonyDat_Exposes_Firmware_And_Updater()
        {
            var Data = Fixture("ilce-test.dat");
            var Plugin = new NyaFsSonyDatPlugin();
            Assert.True(Plugin.DetectImage(new ImageData(Data)));

            var Children = Plugin.GetImages(new ImageData(Data));
            Assert.Equal(2, Children.Length);
            Assert.Equal("firmware.tar", Children[0].Name);
            Assert.Equal("updater.img", Children[1].Name);
            Assert.NotNull(Children[0].Open());
            Assert.NotNull(Children[1].Open());

            var Options = Plugin.ReadOptions(new ImageData(Data)).ToDictionary(P => P.Key, P => P.Value);
            Assert.Equal("3.21", Options["version"]);
            Assert.Equal("0x41030035", Options["model"]);
        }

        [Fact]
        public void SonyDat_Inspector_Detects_Nested_Tar_And_Cramfs()
        {
            var Data = Fixture("ilce-test.dat");
            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsSonyDatPlugin());

            var Root = new ImageInspector(Proc.Plugins).Inspect("ilce.dat", Data, "ilce.dat");
            Assert.Equal("sony-dat", Root.Format);
            Assert.Equal(2, Root.Children.Count);

            var Tar = Root.Children.Single(C => C.Name == "firmware.tar");
            var Cram = Root.Children.Single(C => C.Name == "updater.img");
            Assert.Equal(ImageKind.Filesystem, Tar.Kind);
            Assert.Equal(ImageKind.Filesystem, Cram.Kind);
        }

        [Fact]
        public void SonyDat_Rejects_Corrupt_Dat_Crc()
        {
            var Data = (byte[])Fixture("ilce-test.dat").Clone();
            Data[100] ^= 0x5A;
            Assert.Null(SonyDatImage.TryParse(new ImageData(Data)));
        }

        [Fact]
        public void SonyDat_Rejects_Random()
        {
            var Random = new byte[0x4000];
            new System.Random(11).NextBytes(Random);
            Assert.False(SonyDatImage.Probe(new ImageData(Random)));
            Assert.Null(SonyDatImage.TryParse(new ImageData(Random)));
        }

        [Fact]
        public void SonyTpzl_Decompresses_Reference_Fixture()
        {
            var Data = Fixture("sony-tpzl-test.bin");
            var Image = SonyTpzlImage.TryParse(new ImageData(Data));

            Assert.NotNull(Image);
            Assert.Equal(16, Image.BlockLog2);
            Assert.Equal(2, Image.Entries.Length);
            Assert.Equal(131072, Image.DecompressedSize);

            var Plain = Image.Decompress();
            Assert.NotNull(Plain);
            Assert.Equal("72a4f89c59037277f736d3299323e1e3903a15247b4b0a347b8862a9ebf6883d",
                Convert.ToHexString(SHA256.HashData(Plain)).ToLowerInvariant());
        }

        [Fact]
        public void SonyTpzl_Exposes_Partition()
        {
            var Data = Fixture("sony-tpzl-test.bin");
            var Plugin = new NyaFsTpzlPlugin();
            Assert.True(Plugin.DetectImage(new ImageData(Data)));

            var Children = Plugin.GetImages(new ImageData(Data));
            Assert.Single(Children);
            Assert.Equal("partition.bin", Children[0].Name);
            Assert.Equal(131072, Children[0].Size);
            Assert.NotNull(Children[0].Open());
        }

        [Fact]
        public void SonyTpzl_Pipeline_Detects_Nested_Squashfs()
        {
            var Squash = SmallSquashFs();
            var Data = BuildTpzl(Squash);

            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsTpzlPlugin());

            var Blob = new BaseImageBlob();
            Assert.True(new ImagePipeline(Proc.Plugins, Blob).Load(Data, "nflasha15"));
            var Fs = Blob.GetFilesystem();
            Assert.NotNull(Fs);
            Assert.True(Fs.Loaded);
            Assert.NotNull(Fs.GetElement("/hello.txt"));
        }

        [Fact]
        public void SonyTpzl_Rejects_Bad_Input()
        {
            var Random = new byte[0x2000];
            new System.Random(13).NextBytes(Random);
            Assert.False(SonyTpzlImage.Detect(new ImageData(Random)));

            var Data = (byte[])Fixture("sony-tpzl-test.bin").Clone();
            Data[0] = (byte)'X';
            Assert.False(SonyTpzlImage.Detect(new ImageData(Data)));

            var Truncated = new byte[20];
            Assert.False(SonyTpzlImage.Detect(new ImageData(Truncated)));
        }

        private static byte[] BuildTpzl(byte[] Payload)
        {
            const int BlockSize = 1 << 16;
            const int RecordSize = 4096;
            var Block = new byte[BlockSize];
            Buffer.BlockCopy(Payload, 0, Block, 0, Math.Min(Payload.Length, Block.Length));

            // 16 stored records (0F 00 10 00 + 4096 bytes), like Sony's incompressible pages.
            var Encoded = new byte[16 * (RecordSize + 4)];
            for (var I = 0; I < 16; I++)
            {
                var Base = I * (RecordSize + 4);
                Encoded[Base] = 0x0F;
                Encoded[Base + 1] = 0x00;
                Encoded[Base + 2] = 0x00;
                Encoded[Base + 3] = 0x10; // 0x1000 LE
                Buffer.BlockCopy(Block, I * RecordSize, Encoded, Base + 4, RecordSize);
            }

            var TocOffset = 0x18;
            var DataOffset = (TocOffset + 8 + 511) / 512 * 512;
            var PaddedSize = (Encoded.Length + 511) / 512 * 512;
            var Result = new byte[DataOffset + PaddedSize];

            WriteAscii(Result, 0, "TPZL");
            WriteLe32(Result, 4, 16);
            WriteLe32(Result, 8, (uint)TocOffset);
            WriteLe32(Result, 12, 8);
            WriteLe32(Result, TocOffset, (uint)DataOffset);
            WriteLe32(Result, TocOffset + 4, (uint)PaddedSize);
            Buffer.BlockCopy(Encoded, 0, Result, DataOffset, Encoded.Length);

            return Result;
        }

        private static byte[] SmallSquashFs()
        {
            var Builder = new SquashFsBuilder(SqCompressionType.Xz, 0x40000);
            Builder.Directory("/", 0, 0, 0x1ED);
            Builder.File("/hello.txt", Encoding.ASCII.GetBytes("sony-tpzl"), 0, 0, 0x1A4);
            return Builder.GetFilesystemImage();
        }

        private static void WriteAscii(byte[] Data, int Offset, string Value)
        {
            var Bytes = Encoding.ASCII.GetBytes(Value);
            Buffer.BlockCopy(Bytes, 0, Data, Offset, Math.Min(Bytes.Length, Data.Length - Offset));
        }

        private static void WriteLe32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
            Data[Offset + 2] = (byte)(Value >> 16);
            Data[Offset + 3] = (byte)(Value >> 24);
        }
    }
}
