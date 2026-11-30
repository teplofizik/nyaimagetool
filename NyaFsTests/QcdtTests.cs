using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsAndroid;
using System;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class QcdtTests
    {
        private static string Fixture() =>
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "qcdt", "sample_dt.img");

        [Fact]
        public void Parses_Sample_Qcdt()
        {
            var Data = File.ReadAllBytes(Fixture());
            var Qcdt = QcdtImage.TryParse(Data);
            Assert.NotNull(Qcdt);
            Assert.Equal(1u, Qcdt.Version);
            Assert.Equal(1u, Qcdt.NumDtbs);
            var Entry = Qcdt.Entries[0];
            Assert.Equal(126u, Entry.PlatformId);
            Assert.Equal(8u, Entry.VariantId);
            Assert.Equal(0x10000u, Entry.SocRevision);
            Assert.Equal(0x800u, Entry.Offset);
            Assert.Equal(1352u, Entry.Size);
            Assert.Equal(new byte[] { 0xD0, 0x0D, 0xFE, 0xED }, Entry.Content.Take(4).ToArray());

            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsQcdtPlugin());
            var Root = new ImageInspector(Proc.Plugins).Inspect("dt.img", Data, "dt.img");
            Assert.Equal("qcdt", Root.Format);
            Assert.Single(Root.Children);
            Assert.Equal("dtb0", Root.Children[0].Name);
            Assert.Equal(ImageKind.Devtree, Root.Children[0].Kind);

            var Options = new NyaFsQcdtPlugin().ReadOptions(new ImageData(Data))
                .ToDictionary(O => O.Key, O => O.Value);
            Assert.Equal("1", Options["version"]);
            Assert.Equal("1", Options["dtbs"]);
            Assert.Contains("platform 126", Options["dtb/0"]);
            Assert.Contains("0x800", Options["dtb/0"]);
        }

        [Fact]
        public void Parses_V2_And_V3_Entries()
        {
            var V2 = QcdtImage.TryParse(BuildQcdt(2, new[]
            {
                new TestEntry { Platform = 126, Variant = 8, Subtype = 3, SocRev = 0x10000, Data = Fdt(16) }
            }));
            Assert.NotNull(V2);
            Assert.Equal(3u, V2.Entries[0].SubtypeId);

            var V3 = QcdtImage.TryParse(BuildQcdt(3, new[]
            {
                new TestEntry { Platform = 126, Variant = 8, Subtype = 3, SocRev = 0x20000,
                    Pmics = new uint[] { 1, 2, 3, 4 }, Data = Fdt(24) }
            }));
            Assert.NotNull(V3);
            Assert.Equal(new uint[] { 1, 2, 3, 4 }, V3.Entries[0].Pmics);
            Assert.Equal(0x20000u, V3.Entries[0].SocRevision);
        }

        [Fact]
        public void Rejects_Random_And_Bad_Entries()
        {
            var Random = new byte[0x1000];
            new System.Random(89).NextBytes(Random);
            Assert.False(QcdtImage.Detect(Random));
            Assert.False(QcdtImage.Detect(Array.Empty<byte>()));

            var Data = BuildQcdt(1, new[]
            {
                new TestEntry { Platform = 126, Variant = 8, SocRev = 0x10000, Data = Fdt(16) }
            });
            Assert.False(QcdtImage.Detect(Data.Take(20).ToArray()));

            var BadMagic = (byte[])Data.Clone();
            BadMagic[0] = (byte)'X';
            Assert.False(QcdtImage.Detect(BadMagic));

            var BadFdt = (byte[])Data.Clone();
            BadFdt[0x400] = 0;
            Assert.False(QcdtImage.Detect(BadFdt));
        }

        private sealed class TestEntry
        {
            public uint Platform;
            public uint Variant;
            public uint Subtype;
            public uint SocRev;
            public uint[] Pmics = Array.Empty<uint>();
            public byte[] Data;
        }

        private static byte[] BuildQcdt(uint Version, TestEntry[] Entries)
        {
            var EntrySize = Version == 1 ? 20 : Version == 2 ? 24 : 40;
            var Offset = 0x400;
            var Total = Offset;
            foreach (var Entry in Entries)
                Total += Entry.Data.Length;

            var Data = new byte[Total];
            Data[0] = (byte)'Q';
            Data[1] = (byte)'C';
            Data[2] = (byte)'D';
            Data[3] = (byte)'T';
            WriteU32(Data, 4, Version);
            WriteU32(Data, 8, (uint)Entries.Length);

            var Position = 12;
            var Content = Offset;
            foreach (var Entry in Entries)
            {
                WriteU32(Data, Position, Entry.Platform);
                WriteU32(Data, Position + 4, Entry.Variant);
                var Soc = Position + 8;
                if (Version > 1)
                {
                    WriteU32(Data, Position + 8, Entry.Subtype);
                    Soc = Position + 12;
                }
                WriteU32(Data, Soc, Entry.SocRev);
                var OffsetPosition = Soc + 4;
                if (Version > 2)
                {
                    for (var P = 0; P < 4; P++)
                        WriteU32(Data, OffsetPosition + P * 4, P < Entry.Pmics.Length ? Entry.Pmics[P] : 0);
                    OffsetPosition += 16;
                }
                WriteU32(Data, OffsetPosition, (uint)Content);
                WriteU32(Data, OffsetPosition + 4, (uint)Entry.Data.Length);
                Entry.Data.CopyTo(Data, Content);
                Content += Entry.Data.Length;
                Position += EntrySize;
            }
            return Data;
        }

        private static byte[] Fdt(int Size)
        {
            var Data = new byte[Size];
            Data[0] = 0xD0;
            Data[1] = 0x0D;
            Data[2] = 0xFE;
            Data[3] = 0xED;
            WriteBe32(Data, 4, (uint)Size);
            return Data;
        }

        private static void WriteU32(byte[] Data, int Offset, uint Value)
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
