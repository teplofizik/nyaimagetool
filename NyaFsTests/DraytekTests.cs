using System;
using System.Linq;
using System.Text;
using NyaFs.ImageFormat;
using NyaFsDraytek;
using Xunit;

namespace NyaFsTests
{
    public class DraytekTests
    {
        [Fact]
        public void Parses_Synthetic_Combined_Image()
        {
            var Payload = new byte[0x400];
            Array.Fill(Payload, (byte)0xFF);
            WriteBe32(Payload, 0x40, 0x27051956);
            WriteBe32(Payload, 0x40 + 12, 0x80);
            Encoding.ASCII.GetBytes("hsqs").CopyTo(Payload, 0x100);

            var Data = BuildImage(Payload);
            var Fw = DraytekDraybootImage.TryParse(new ImageData(Data));
            Assert.NotNull(Fw);
            Assert.True(Fw.ChecksumValid);
            Assert.Equal(Data.Length, Fw.ImageSize);
            Assert.Equal(new[] { "kernel", "rootfs" }, Fw.Partitions.Select(P => P.Name).ToArray());
            Assert.Equal(0x40, Fw.Partitions[0].Offset);
            Assert.Equal(0xC0, Fw.Partitions[0].Size);
            Assert.Equal(0x100, Fw.Partitions[1].Offset);
            Assert.Equal(0x300, Fw.Partitions[1].Size);

            var Plugin = new NyaFsDraytekPlugin();
            Assert.True(Plugin.DetectImage(new ImageData(Data)));
            var Images = Plugin.GetImages(new ImageData(Data));
            Assert.Equal(new[] { "kernel", "rootfs" }, Images.Select(I => I.Name).ToArray());
            Assert.Equal(ImageKind.Kernel, Images[0].Kind);
            Assert.Equal(ImageKind.Unknown, Images[1].Kind);
            Assert.Equal("hsqs", Encoding.ASCII.GetString(Images[1].Content, 0, 4));
            Assert.Equal(DraytekDraybootImage.HeaderSize + 0x40, Images[0].Offset);
        }

        [Fact]
        public void Parses_Payload_Only_And_Rejects_Bad_Checksum()
        {
            var Payload = new byte[0x200];
            Array.Fill(Payload, (byte)0x5A);
            var Data = BuildImage(Payload);
            var Fw = DraytekDraybootImage.TryParse(new ImageData(Data));
            Assert.NotNull(Fw);
            var Part = Assert.Single(Fw.Partitions);
            Assert.Equal("payload", Part.Name);
            Assert.Equal(0x200, Part.Size);

            var Broken = (byte[])Data.Clone();
            Broken[Broken.Length - 1] ^= 0x01;
            Assert.Null(DraytekDraybootImage.TryParse(new ImageData(Broken)));

            var Random = new byte[0x800];
            new Random(23).NextBytes(Random);
            Assert.Null(DraytekDraybootImage.TryParse(new ImageData(Random)));
            Assert.False(new NyaFsDraytekPlugin().DetectImage(new ImageData(Random)));
        }

        private static byte[] BuildImage(byte[] Payload)
        {
            var Data = new byte[DraytekDraybootImage.HeaderSize + Payload.Length + 4];
            WriteBe32(Data, 0, (uint)Data.Length);
            Encoding.ASCII.GetBytes("rDkmfaaryTedecz").CopyTo(Data, DraytekDraybootImage.SignatureOffset);
            Payload.CopyTo(Data, DraytekDraybootImage.HeaderSize);

            uint Sum = 0;
            for (var I = 0; I + 4 <= Data.Length - 4; I += 4)
                Sum += ReadBe32(Data, I);
            WriteBe32(Data, Data.Length - 4, ~Sum);
            return Data;
        }

        private static uint ReadBe32(byte[] Data, int Offset) =>
            ((uint)Data[Offset] << 24) | ((uint)Data[Offset + 1] << 16) |
            ((uint)Data[Offset + 2] << 8) | Data[Offset + 3];

        private static void WriteBe32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)(Value >> 24);
            Data[Offset + 1] = (byte)(Value >> 16);
            Data[Offset + 2] = (byte)(Value >> 8);
            Data[Offset + 3] = (byte)Value;
        }
    }
}
