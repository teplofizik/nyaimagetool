using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsAndroid;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class Nb0Tests
    {
        private static void WriteU32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
            Data[Offset + 2] = (byte)(Value >> 16);
            Data[Offset + 3] = (byte)(Value >> 24);
        }

        private static byte[] Build(List<(string Name, byte[] Data)> Parts)
        {
            var TableEnd = 4 + Parts.Count * Nb0Image.EntrySize;
            var Total = TableEnd + Parts.Sum(P => P.Data.Length);
            var Image = new byte[Total];

            WriteU32(Image, 0, (uint)Parts.Count);
            var Position = 0;
            for (var I = 0; I < Parts.Count; I++)
            {
                var Base = 4 + I * Nb0Image.EntrySize;
                WriteU32(Image, Base, (uint)Position);
                WriteU32(Image, Base + 4, (uint)Parts[I].Data.Length);
                WriteU32(Image, Base + 8, 0);
                WriteU32(Image, Base + 12, 0);
                var Name = Encoding.ASCII.GetBytes(Parts[I].Name);
                Buffer.BlockCopy(Name, 0, Image, Base + 16, Math.Min(Name.Length, Nb0Image.NameSize));

                Buffer.BlockCopy(Parts[I].Data, 0, Image, TableEnd + Position, Parts[I].Data.Length);
                Position += Parts[I].Data.Length;
            }

            return Image;
        }

        private static ImageNode Inspect(byte[] Data, string Name = "fw.nb0")
        {
            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsNb0Plugin());
            return new ImageInspector(Proc.Plugins).Inspect(Name, Data, Name);
        }

        [Fact]
        public void Parses_Synthetic()
        {
            var Boot = Encoding.ASCII.GetBytes("boot-partition");
            var System = Encoding.ASCII.GetBytes("system-partition-data");
            var Image = Build(new List<(string, byte[])>
            {
                ("boot.img", Boot),
                ("system.img", System)
            });

            var Firmware = Nb0Image.TryParse(Image);
            Assert.NotNull(Firmware);
            Assert.Equal(2u, Firmware.Count);
            Assert.Equal(2, Firmware.Entries.Length);
            Assert.Equal("boot.img", Firmware.Entries[0].Name);
            Assert.Equal(Boot.Length, Firmware.Entries[0].Size);
            Assert.Equal("system.img", Firmware.Entries[1].Name);

            var Node = Inspect(Image);
            Assert.Equal("nb0", Node.Format);
            Assert.Equal(2, Node.Children.Count);
            Assert.Equal("boot.img", Node.Children[0].Name);
            Assert.Equal(System.Length, Node.Children[1].Size);
        }

        [Fact]
        public void Parses_Real_Ple3320_Table()
        {
            // First 3012 bytes (header + 47-entry table) of the real Nokia
            // PLE-3320-0-00WW-A02.nb0; the data itself is not needed because
            // offsets/sizes are checked against the declared file length.
            var Table = System.IO.File.ReadAllBytes(
                System.IO.Path.Combine("Fixtures", "nb0", "ple3320-table.bin"));
            Assert.Equal(3012, Table.Length);

            const long Total = 4817871623L;
            var Firmware = Nb0Image.TryParse(Table, Total);
            Assert.NotNull(Firmware);
            Assert.Equal(47u, Firmware.Count);

            Assert.Equal("PLE-3320-0-00WW-A02.mlf", Firmware.Entries[0].Name);
            Assert.Equal(3012L, Firmware.Entries[0].Offset);
            Assert.Equal("D1C-0-3320-prog_emmc_firehose_8937_lite.mbn", Firmware.Entries[1].Name);

            long PreviousEnd = 4 + 47 * Nb0Image.EntrySize;
            foreach (var Entry in Firmware.Entries)
            {
                Assert.Equal(PreviousEnd, Entry.Offset);
                PreviousEnd += Entry.Size;
            }
            Assert.Equal(Total, PreviousEnd);

            Assert.Equal("PLE-3320-0-00WW-A02.v2.md5", Firmware.Entries[46].Name);
            Assert.Null(Nb0Image.TryParse(Table, Total - 1));
        }

        [Fact]
        public void Rejects_Random_And_Broken()
        {
            var Random = new byte[0x2000];
            new System.Random(1741).NextBytes(Random);
            Assert.False(Nb0Image.Detect(Random));
            Assert.False(Nb0Image.Detect(Array.Empty<byte>()));

            var Image = Build(new List<(string, byte[])> { ("boot.img", new byte[64]) });

            var BadCount = (byte[])Image.Clone();
            WriteU32(BadCount, 0, 0);
            Assert.Null(Nb0Image.TryParse(BadCount));

            // Last entry no longer ends at EOF.
            var BadSize = (byte[])Image.Clone();
            WriteU32(BadSize, 4 + 4, 32);
            Assert.Null(Nb0Image.TryParse(BadSize));

            var BadName = (byte[])Image.Clone();
            BadName[4 + 16] = 0x01;
            Assert.Null(Nb0Image.TryParse(BadName));

            var BadOffset = (byte[])Image.Clone();
            WriteU32(BadOffset, 4, 0x1000);
            Assert.Null(Nb0Image.TryParse(BadOffset));
        }
    }
}
