using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Types;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsUboot;
using Xunit;

namespace NyaFsTests
{
    public class FipTests
    {
        private static readonly string UuidBl31 = "47d4086d4cfe98469b952950cbbd5a00";
        private static readonly string UuidBl33 = "d6d0eea7fcead54b97829934f234b6e4";

        private static byte[] Uuid(string Hex)
        {
            var Result = new byte[16];
            for (var I = 0; I < 16; I++)
                Result[I] = Convert.ToByte(Hex.Substring(I * 2, 2), 16);
            return Result;
        }

        private static byte[] BuildFip(params (string Uuid, byte[] Data)[] Entries)
        {
            var TableEnd = 16 + (Entries.Length + 1) * 40;
            var PayloadStart = (TableEnd + 0xFF) & ~0xFF;
            var Size = PayloadStart + Entries.Sum(E => E.Data.Length);
            var Result = new byte[Size];

            WriteU32(Result, 0, FipImage.TocHeaderName);
            WriteU32(Result, 4, FipImage.TocSerialNumber);

            var Offset = PayloadStart;
            for (var I = 0; I < Entries.Length; I++)
            {
                var Position = 16 + I * 40;
                Buffer.BlockCopy(Uuid(Entries[I].Uuid), 0, Result, Position, 16);
                WriteU64(Result, Position + 16, (ulong)Offset);
                WriteU64(Result, Position + 24, (ulong)Entries[I].Data.Length);
                Buffer.BlockCopy(Entries[I].Data, 0, Result, Offset, Entries[I].Data.Length);
                Offset += Entries[I].Data.Length;
            }

            return Result;
        }

        private static void WriteU32(byte[] Data, int Offset, uint Value)
        {
            for (var I = 0; I < 4; I++)
                Data[Offset + I] = (byte)(Value >> (8 * I));
        }

        private static void WriteU64(byte[] Data, int Offset, ulong Value)
        {
            for (var I = 0; I < 8; I++)
                Data[Offset + I] = (byte)(Value >> (8 * I));
        }

        private static byte[] CompressedUboot()
        {
            var Banner = Encoding.ASCII.GetBytes("U-Boot 2024.01 (Jan 01 2024 - 00:00:00 +0000) cvitek_cv1835\0");
            var Data = new byte[Banner.Length + 0x20000];
            Banner.CopyTo(Data, 0);

            var Lzma = NyaFs.ImageFormat.Compressors.Lzma.CompressWithHeader(Data);
            var Result = new byte[Lzma.Length + 4];
            Encoding.ASCII.GetBytes("LZMA").CopyTo(Result, 0);
            Lzma.CopyTo(Result, 4);
            return Result;
        }

        [Fact]
        public void Fip_ParsesDocumentedUuids()
        {
            var Fip = new FipImage(BuildFip(
                (UuidBl31, new byte[] { 1, 2, 3, 4 }),
                (UuidBl33, new byte[] { 5, 6, 7, 8 })));

            Assert.True(Fip.Correct);
            Assert.Equal(2, Fip.Entries.Count);
            Assert.Equal("bl31", Fip.Entries[0].Name);
            Assert.Equal("bl33", Fip.Entries[1].Name);
            Assert.Equal(FipImage.TocSerialNumber, Fip.SerialNumber);
        }

        [Fact]
        public void Fip_Inspector_ShowsNestedLzmaUboot()
        {
            var Parser = new ScriptParser(new ScriptBaseAll());
            var Processor = new ImageProcessor(Parser, new string[0]);
            Processor.Plugins.Load(new FipImagePlugin());
            Processor.Plugins.Load(new UbootImagePlugin());

            var Root = new ImageInspector(Processor.Plugins).Inspect(
                "fip.bin",
                BuildFip(
                    (UuidBl31, new byte[] { 1, 2, 3, 4 }),
                    (UuidBl33, CompressedUboot())),
                "fip.bin");

            Assert.Equal("fip", Root.Format);
            Assert.Contains("ARM Trusted Firmware FIP", Root.Description);

            var Bl33 = Root.Children.First(C => C.Name == "bl33");
            Assert.Equal("uboot", Bl33.Format);
            Assert.Equal(CompressionType.IH_COMP_LZMA, Bl33.Compression);
            Assert.Contains("U-Boot 2024.01", Bl33.Description);
        }

        [Fact]
        public void Fip_UnknownUuidIsReportedAsEntry()
        {
            var Fip = new FipImage(BuildFip(
                ("0123456789abcdef0123456789abcdef", new byte[] { 1, 2, 3, 4 })));

            Assert.True(Fip.Correct);
            Assert.Equal("entry0", Fip.Entries[0].Name);
            Assert.Contains("01234567-89ab-cdef-0123-456789abcdef", Fip.Entries[0].Description);
        }
    }
}
