using NyaFs.Filesystem.SquashFs;
using NyaFs.Filesystem.SquashFs.Types;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Helper;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsHufh;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class HufhTests
    {
        private const int HeaderSize = 0x220;
        private const int EntrySize = 0x38;
        private const int MaxPartitions = 8;
        private const int TableEnd = HeaderSize + MaxPartitions * EntrySize;

        private sealed class Part
        {
            public string Name;
            public string Mtd;
            public uint FlashOffset;
            public uint Version;
            public bool Valid = true;
            public byte[] Payload;
        }

        [Fact]
        public void Hufh_Parses_Header_Table_And_Checksums()
        {
            var Data = BuildHufh(
                new Part { Name = "uboot", Mtd = "/dev/mtd0", FlashOffset = 0x0, Version = 14, Payload = Bytes("uboot-data") },
                new Part { Name = "kernel", Mtd = "/dev/mtd1", FlashOffset = 0x40000, Version = 15, Payload = Bytes("kernel-data") },
                new Part { Name = "appfs", Mtd = "/dev/mtd2", FlashOffset = 0x280000, Version = 11448, Payload = Bytes("appfs-data") });

            var Image = HufhImage.TryParse(new ImageData(Data));
            Assert.NotNull(Image);
            Assert.Equal(0xA0000001u, Image.Version);
            Assert.Equal("P05H", Image.ProductName);
            Assert.Equal("flash", Image.FlashType);
            Assert.Equal("202408141435", Image.BuildDate);
            Assert.Equal(11448u, Image.FirmwareVersion);
            Assert.Equal(3u, Image.PartitionCountHint);
            Assert.Equal(3, Image.Partitions.Length);
            Assert.True(Image.HeaderCrcValid);
            Assert.True(Image.DataCrcValid);
            Assert.Equal(TableEnd, Image.DataOffset);
            Assert.Equal(31, Image.DataLength);

            Assert.Equal("uboot", Image.Partitions[0].Name);
            Assert.Equal("/dev/mtd1", Image.Partitions[1].MtdDevice);
            Assert.Equal(0x40000u, Image.Partitions[1].FlashOffset);
            Assert.Equal(TableEnd + 10, Image.Partitions[1].DataOffset);
            Assert.Equal(TableEnd + 10 + 11, Image.Partitions[2].DataOffset);
        }

        [Fact]
        public void Hufh_Parses_Padded_Data_Offset()
        {
            var Data = BuildHufh(true,
                new Part { Name = "uboot", Mtd = "/dev/mtd0", Payload = Bytes("u") },
                new Part { Name = "kernel", Mtd = "/dev/mtd1", Payload = Bytes("k") });

            var Image = HufhImage.TryParse(new ImageData(Data));
            Assert.NotNull(Image);
            Assert.Equal(0x400, Image.DataOffset);
            Assert.True(Image.DataCrcValid);
        }

        [Fact]
        public void Hufh_Exposes_Partitions()
        {
            var Data = BuildHufh(
                new Part { Name = "uboot", Mtd = "/dev/mtd0", Payload = Bytes("uboot-data") },
                new Part { Name = "kernel", Mtd = "/dev/mtd1", Payload = Bytes("kernel-data") },
                new Part { Name = "appfs", Mtd = "/dev/mtd2", Payload = Bytes("appfs-data") });

            var Plugin = new NyaFsHufhPlugin();
            Assert.True(Plugin.DetectImage(new ImageData(Data)));

            var Children = Plugin.GetImages(new ImageData(Data));
            Assert.Equal(3, Children.Length);

            var Kernel = Children.Single(C => C.Name == "kernel");
            var View = Kernel.Open();
            Assert.NotNull(View);
            Assert.Equal(Bytes("kernel-data"), View.ReadArray(0, View.Length));
        }

        [Fact]
        public void Hufh_Parses_Nested_Squashfs()
        {
            var Squash = SmallSquashFs();
            var Data = BuildHufh(
                new Part { Name = "uboot", Mtd = "/dev/mtd0", Payload = Bytes("uboot") },
                new Part { Name = "appfs", Mtd = "/dev/mtd2", Payload = Squash });

            var Plugin = new NyaFsHufhPlugin();
            var Children = Plugin.GetImages(new ImageData(Data));
            var Appfs = Children.Single(C => C.Name == "appfs");
            var View = Appfs.Open();
            Assert.NotNull(View);

            var Reader = new SquashFsReader(View.ReadArray(0, View.Length));
            Assert.Equal("fullhan-hufh", Encoding.ASCII.GetString(Reader.Read("/hello.txt")));
        }

        [Fact]
        public void Hufh_Pipeline_Loads_Nested_Squashfs()
        {
            var Data = BuildHufh(
                new Part { Name = "uboot", Mtd = "/dev/mtd0", Payload = Bytes("uboot") },
                new Part { Name = "appfs", Mtd = "/dev/mtd2", Payload = SmallSquashFs() });

            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsHufhPlugin());

            var Blob = new BaseImageBlob();
            var Pipeline = new ImagePipeline(Proc.Plugins, Blob);
            Assert.True(Pipeline.Load(Data, "recovery.rom"));
            var Fs = Blob.GetFilesystem();
            Assert.NotNull(Fs);
            Assert.True(Fs.Loaded);
            Assert.NotNull(Fs.GetElement("/hello.txt"));
        }

        [Fact]
        public void Hufh_Reports_Invalid_Crc_But_Still_Parses()
        {
            var Data = BuildHufh(
                new Part { Name = "uboot", Mtd = "/dev/mtd0", Payload = Bytes("uboot-data") });

            Data[Data.Length - 1] ^= 0xFF; // break the trailing data CRC only
            var Image = HufhImage.TryParse(new ImageData(Data));
            Assert.NotNull(Image);
            Assert.False(Image.DataCrcValid);

            Data[8] ^= 0xFF; // break the stored header CRC
            var Header = HufhImage.TryParse(new ImageData(Data));
            Assert.NotNull(Header);
            Assert.False(Header.HeaderCrcValid);
        }

        [Fact]
        public void Hufh_Rejects_Bad_Input()
        {
            Assert.False(HufhImage.Detect(null));

            var Random = new byte[0x1000];
            new Random(7).NextBytes(Random);
            Assert.False(HufhImage.Detect(new ImageData(Random)));

            var Valid = BuildHufh(
                new Part { Name = "uboot", Mtd = "/dev/mtd0", Payload = Bytes("uboot-data") });

            var BadMagic = (byte[])Valid.Clone();
            BadMagic[0] = (byte)'X';
            Assert.False(HufhImage.Detect(new ImageData(BadMagic)));

            var BadVersion = (byte[])Valid.Clone();
            WriteLe32(BadVersion, 0x04, 0x12345678);
            Assert.False(HufhImage.Detect(new ImageData(BadVersion)));

            var BadFlag = (byte[])Valid.Clone();
            WriteLe32(BadFlag, HeaderSize + 0x34, 2);
            Assert.False(HufhImage.Detect(new ImageData(BadFlag)));

            var Truncated = new byte[TableEnd + 3];
            Array.Copy(Valid, Truncated, Truncated.Length);
            Assert.False(HufhImage.Detect(new ImageData(Truncated)));
        }

        private static byte[] BuildHufh(params Part[] Parts) => BuildHufh(false, Parts);

        private static byte[] BuildHufh(bool Padded, params Part[] Parts)
        {
            var DataStart = Padded ? 0x400 : TableEnd;
            var PayloadSize = Parts.Where(P => P.Valid).Sum(P => P.Payload.Length);
            var Result = new byte[DataStart + PayloadSize + 4];

            WriteAscii(Result, 0x00, "HUFH");
            WriteLe32(Result, 0x04, 0xA0000001);
            WriteAscii(Result, 0x0C, "202408141435");
            WriteLe32(Result, 0x18, 11448);
            WriteLe32(Result, 0x1C, (uint)Parts.Length);
            WriteAscii(Result, 0x20, "P05H");
            WriteAscii(Result, 0x30, "flash");

            var Position = DataStart;
            for (var I = 0; I < MaxPartitions; I++)
            {
                if (I >= Parts.Length)
                    break;

                var Part = Parts[I];
                var Base = HeaderSize + I * EntrySize;
                WriteAscii(Result, Base + 0x00, Part.Name);
                WriteAscii(Result, Base + 0x08, Part.Mtd);
                WriteLe32(Result, Base + 0x28, Part.FlashOffset);
                WriteLe32(Result, Base + 0x2C, (uint)Part.Payload.Length);
                WriteLe32(Result, Base + 0x30, Part.Version);
                WriteLe32(Result, Base + 0x34, Part.Valid ? 1u : 0u);

                if (Part.Valid)
                {
                    Buffer.BlockCopy(Part.Payload, 0, Result, Position, Part.Payload.Length);
                    Position += Part.Payload.Length;
                }
            }

            var HeaderCrcValue = HeaderCrc(Result);
            WriteLe32(Result, 0x08, HeaderCrcValue);
            WriteLe32(Result, Result.Length - 4, HashHelper.Crc32(
                Result.Skip(DataStart).Take(PayloadSize).ToArray()));

            return Result;
        }

        private static uint HeaderCrc(byte[] Data)
        {
            var Header = new byte[HeaderSize];
            Buffer.BlockCopy(Data, 0, Header, 0, HeaderSize);
            for (var I = 0; I < 4; I++)
                Header[0x08 + I] = 0;
            return HashHelper.Crc32(Header);
        }

        private static byte[] SmallSquashFs()
        {
            var Builder = new SquashFsBuilder(SqCompressionType.Xz, 0x40000);
            Builder.Directory("/", 0, 0, 0x1ED);
            Builder.File("/hello.txt", Encoding.ASCII.GetBytes("fullhan-hufh"), 0, 0, 0x1A4);
            return Builder.GetFilesystemImage();
        }

        private static byte[] Bytes(string Value) => Encoding.ASCII.GetBytes(Value);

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
