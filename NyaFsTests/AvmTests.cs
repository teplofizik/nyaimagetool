using System;
using System.Linq;
using System.Text;
using NyaFs.ImageFormat;
using NyaFsAvm;
using Xunit;

namespace NyaFsTests
{
    public class AvmTests
    {
        private static byte[] BuildUimg(string Name, (int Dev, byte[] Data)[] Parts)
        {
            var PayloadSize = Parts.Sum(P => P.Data.Length);
            var Data = new byte[AvmUimgImage.HeaderSize + PayloadSize];
            WriteBe32(Data, 0, AvmUimgImage.Magic);
            Encoding.ASCII.GetBytes(Name).CopyTo(Data, 4);
            Data[24] = 126; Data[25] = 12; Data[26] = 17;
            Data[28] = 10; Data[29] = 30; Data[30] = 40;
            WriteBe32(Data, 32, 3);
            WriteBe32(Data, 36, (uint)Data.Length);
            WriteBe32(Data, 40, (uint)Parts.Length);

            var Offset = AvmUimgImage.HeaderSize;
            for (var I = 0; I < Parts.Length; I++)
            {
                var Part = Parts[I];
                WriteBe32(Data, 52 + I * 4, Crc(Part.Data, 0, Part.Data.Length, 0xFFFFFFFF));
                WriteBe32(Data, 132 + I * 4, (uint)Part.Data.Length);
                Data[212 + I] = (byte)Part.Dev;
                Part.Data.CopyTo(Data, Offset);
                Offset += Part.Data.Length;
            }
            WriteBe32(Data, 48, Crc(Data, AvmUimgImage.HeaderSize, PayloadSize, 0xFFFFFFFF));
            WriteBe32(Data, 44, Crc(Data, 0, AvmUimgImage.HeaderSize, 0xFFFFFFFF));
            return Data;
        }

        [Fact]
        public void Parses_Synthetic_Uimg()
        {
            var Data = BuildUimg("Intel_Unified_Image", new[]
            {
                (2, Encoding.ASCII.GetBytes("ATOM-KERNEL")),
                (3, Encoding.ASCII.GetBytes("hsqs-ROOTFS")),
                (10, Encoding.ASCII.GetBytes("GWFS"))
            });

            var Fw = AvmUimgImage.TryParse(new ImageData(Data));
            Assert.NotNull(Fw);
            Assert.Equal("Intel_Unified_Image", Fw.Name);
            Assert.Equal(3u, Fw.Version);
            Assert.Equal(3, Fw.PartitionCount);
            Assert.Equal(Data.Length, Fw.Size);
            Assert.True(Fw.HeaderCrcValid);
            Assert.True(Fw.DataCrcValid);
            Assert.Equal(new[] { "atom-kernel", "atom-rootfs", "gwfs" }, Fw.Partitions.Select(P => P.Name).ToArray());
            Assert.Equal(252, Fw.Partitions[0].Offset);
            Assert.Equal(new DateTime(2026, 12, 17, 10, 30, 40, DateTimeKind.Utc), Fw.CreatedUtc);

            var Plugin = new NyaFsAvmUimgPlugin();
            Assert.True(Plugin.DetectImage(new ImageData(Data)));
            var Images = Plugin.GetImages(new ImageData(Data));
            Assert.Equal(new[] { "atom-kernel", "atom-rootfs", "gwfs" }, Images.Select(I => I.Name).ToArray());
            Assert.Null(Images[0].Content);
            Assert.Equal("ATOM", Encoding.ASCII.GetString(Images[0].ContentData.ReadArray(0, 4)));
            Assert.Equal("hsqs", Encoding.ASCII.GetString(Images[1].ContentData.ReadArray(0, 4)));
            Assert.Equal(252, Images[0].Offset);
        }

        [Fact]
        public void Rejects_Bad_Crc_And_Random()
        {
            var Data = BuildUimg("test", new[] { (2, Encoding.ASCII.GetBytes("abc")) });
            var BadHead = (byte[])Data.Clone();
            BadHead[10] ^= 1;
            Assert.Null(AvmUimgImage.TryParse(new ImageData(BadHead)));

            var BadData = (byte[])Data.Clone();
            BadData[BadData.Length - 1] ^= 1;
            Assert.Null(AvmUimgImage.TryParse(new ImageData(BadData)));

            var Random = new byte[0x400];
            new Random(79).NextBytes(Random);
            Assert.Null(AvmUimgImage.TryParse(new ImageData(Random)));
            Assert.False(new NyaFsAvmUimgPlugin().DetectImage(new ImageData(Random)));
        }

        private static uint Crc(byte[] Data, int Offset, int Length, uint Initial)
        {
            const uint Poly = 0xEDB88320u;
            var C = Initial;
            for (var I = Offset; I < Offset + Length; I++)
            {
                C ^= Data[I];
                for (var J = 0; J < 8; J++)
                    C = ((C & 1) != 0) ? (Poly ^ (C >> 1)) : (C >> 1);
            }
            return ~C;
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
