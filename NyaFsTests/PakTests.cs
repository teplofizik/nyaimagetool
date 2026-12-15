using NyaFs.ImageFormat;
using NyaFsPak;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class PakTests
    {
        private static void WriteU32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
            Data[Offset + 2] = (byte)(Value >> 16);
            Data[Offset + 3] = (byte)(Value >> 24);
        }

        private static void WriteU64(byte[] Data, int Offset, ulong Value)
        {
            WriteU32(Data, Offset, (uint)Value);
            WriteU32(Data, Offset + 4, (uint)(Value >> 32));
        }

        private static byte[] Build(bool Is64, params (string Name, string Version, byte[] Data)[] Files)
        {
            var SectionSize = Is64 ? PakImage.SectionSize64 : PakImage.SectionSize32;
            var HeaderHeader = Is64 ? PakImage.HeaderHeader64 : PakImage.HeaderHeader32;
            var Count = Files.Length;
            var HeaderSize = HeaderHeader + Count * (SectionSize + PakImage.MtdPartSize);
            var Total = HeaderSize + Files.Sum(F => F.Data.Length);

            var Result = new byte[Total];
            WriteU32(Result, 0, PakImage.Magic);
            WriteU32(Result, Is64 ? 16 : 8, 0x2902);

            var Offset = HeaderSize;
            for (var I = 0; I < Count; I++)
            {
                var Base = HeaderHeader + I * SectionSize;
                var Name = Encoding.ASCII.GetBytes(Files[I].Name);
                var Version = Encoding.ASCII.GetBytes(Files[I].Version);
                Buffer.BlockCopy(Name, 0, Result, Base, Math.Min(Name.Length, 32));
                Buffer.BlockCopy(Version, 0, Result, Base + 32, Math.Min(Version.Length, 24));

                if (Is64)
                {
                    WriteU64(Result, Base + 56, (ulong)Offset);
                    WriteU64(Result, Base + 64, (ulong)Files[I].Data.Length);
                }
                else
                {
                    WriteU32(Result, Base + 56, (uint)Offset);
                    WriteU32(Result, Base + 60, (uint)Files[I].Data.Length);
                }

                Buffer.BlockCopy(Files[I].Data, 0, Result, Offset, Files[I].Data.Length);
                Offset += Files[I].Data.Length;
            }

            var PartBase = HeaderHeader + Count * SectionSize;
            for (var I = 0; I < Count; I++)
            {
                var Base = PartBase + I * PakImage.MtdPartSize;
                var Name = Encoding.ASCII.GetBytes(Files[I].Name);
                Buffer.BlockCopy(Name, 0, Result, Base, Math.Min(Name.Length, 32));
                var Device = Encoding.ASCII.GetBytes("/dev/mtd9");
                Buffer.BlockCopy(Device, 0, Result, Base + 36, Device.Length);
                var PartOffset = (uint)(0x10000 * I);
                WriteU32(Result, Base + 32, PartOffset);
                WriteU32(Result, Base + 68, PartOffset);
                WriteU32(Result, Base + 72, (uint)Files[I].Data.Length);
            }

            var Crc = PakImage.ComputeCrc(Result, HeaderSize, HeaderHeader, Count * SectionSize);
            WriteU32(Result, Is64 ? 8 : 4, Crc);

            return Result;
        }

        private static ImageNode Inspect(byte[] Data, string Name = "fw.pak")
        {
            var Proc = new NyaFs.Processor.ImageProcessor(
                new NyaFs.Processor.Scripting.ScriptParser(new NyaFs.Processor.Scripting.ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsPakPlugin());
            return new ImageInspector(Proc.Plugins).Inspect(Name, Data, Name);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Parses_And_Verifies_Crc(bool Is64)
        {
            var Image = Build(Is64,
                ("loader", "v1.0.0.1", Encoding.ASCII.GetBytes("boot-code")),
                ("kernel", "v1.0.0.1", new byte[] { 0x27, 0x05, 0x19, 0x56, 1, 2, 3 }),
                ("fs", "v1.0.0.1", Encoding.ASCII.GetBytes("hsqs-rootfs-payload")));

            var Parsed = PakImage.TryParse(Image);
            Assert.NotNull(Parsed);
            Assert.Equal(Is64, Parsed.Is64);
            Assert.Equal(0x2902u, Parsed.Type);
            Assert.True(Parsed.CrcChecked);
            Assert.True(Parsed.CrcValid);
            Assert.Equal(3, Parsed.Sections.Length);
            Assert.Equal(3, Parsed.Parts.Length);

            Assert.Equal("loader", Parsed.Sections[0].Name);
            Assert.Equal(0x20000u, Parsed.Parts[2].Offset);
            Assert.Equal("fs", Parsed.Parts[2].Name);
            Assert.Equal("hsqs-rootfs-payload", Encoding.ASCII.GetString(
                Image, (int)Parsed.Sections[2].Offset, (int)Parsed.Sections[2].Length));

            var Node = Inspect(Image);
            Assert.Equal("pak", Node.Format);
            Assert.Equal(3, Node.Children.Count);
            Assert.Equal("kernel", Node.Children[1].Name);
            Assert.Equal(Parsed.Sections[1].Length, Node.Children[1].Size);
        }

        [Fact]
        public void Parses_Real_D400_Header()
        {
            var Header = File.ReadAllBytes(Path.Combine("Fixtures", "pak", "d400-header.bin"));
            Assert.Equal(1552, Header.Length);

            const long Total = 5068155;
            var Parsed = PakImage.TryParse(Header, Total);
            Assert.NotNull(Parsed);
            Assert.False(Parsed.Is64);
            Assert.Equal(0x3463A318u, Parsed.Crc);
            Assert.False(Parsed.CrcChecked); // header-only parse skips the CRC
            Assert.Equal(11, Parsed.Sections.Length);
            Assert.Equal((long)1552, Parsed.HeaderSize);

            Assert.Equal("loader", Parsed.Sections[0].Name);
            Assert.Equal("uitron", Parsed.Sections[2].Name);
            Assert.Equal("uboot", Parsed.Sections[3].Name);
            Assert.Equal("", Parsed.Sections[4].Name);
            Assert.Equal(0, Parsed.Sections[4].Length);
            Assert.Equal("kernel", Parsed.Sections[5].Name);
            Assert.Equal("fs", Parsed.Sections[6].Name);
            Assert.Equal(Total, Parsed.Sections[6].Offset + Parsed.Sections[6].Length);

            Assert.Equal("ptzmcu", Parsed.Parts[10].Name);
            Assert.Equal(PakImage.EmptyOffset, Parsed.Parts[10].A);
        }

        [Fact]
        public void Rejects_Broken()
        {
            var Data = Build(false,
                ("loader", "v1", new byte[16]),
                ("fs", "v1", new byte[32]));

            var BadMagic = (byte[])Data.Clone();
            WriteU32(BadMagic, 0, 0x32725912);
            Assert.Null(PakImage.TryParse(BadMagic));

            // The section count is derived from the first start; an off-by-one
            // start leaves a remainder and must be rejected.
            var BadStart = (byte[])Data.Clone();
            WriteU32(BadStart, PakImage.HeaderHeader32 + 56, 1000);
            Assert.Null(PakImage.TryParse(BadStart));

            // A section running past the end of the file.
            var BadLength = (byte[])Data.Clone();
            WriteU32(BadLength, PakImage.HeaderHeader32 + 60, 0x10000);
            Assert.Null(PakImage.TryParse(BadLength));

            // Overlap with the previous section.
            var Overlap = Build(false,
                ("loader", "v1", new byte[16]),
                ("fs", "v1", new byte[32]));
            var SecondBase = PakImage.HeaderHeader32 + PakImage.SectionSize32 + 56;
            WriteU32(Overlap, SecondBase, PakImage.HeaderHeader32);
            Assert.Null(PakImage.TryParse(Overlap));

            Assert.False(PakImage.Detect(new byte[0x2000]));
        }
    }
}
