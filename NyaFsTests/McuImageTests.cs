using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using NyaFs.ImageFormat;
using NyaFsMcuImage;
using Xunit;

namespace NyaFsTests
{
    public class McuImageTests
    {
        private static void WriteU32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
            Data[Offset + 2] = (byte)(Value >> 16);
            Data[Offset + 3] = (byte)(Value >> 24);
        }

        private static byte[] Pattern(int Size, uint Seed = 0x12345678)
        {
            var Result = new byte[Size];
            var State = Seed;
            for (int I = 0; I < Size; I++)
            {
                State = State * 1664525u + 1013904223u;
                Result[I] = (byte)(State >> 24);
            }

            return Result;
        }

        private static byte[] BuildUf2(byte[] Payload, uint Base, uint Family = 0xE48BFF56)
        {
            const int Block = 512;
            const int Chunk = 476;
            var Count = (Payload.Length + Chunk - 1) / Chunk;
            var Result = new byte[Count * Block];

            for (int I = 0; I < Count; I++)
            {
                var Off = I * Block;
                var Len = Math.Min(Chunk, Payload.Length - I * Chunk);

                WriteU32(Result, Off, 0x0A324655);
                WriteU32(Result, Off + 4, 0x9E5D5157);
                WriteU32(Result, Off + 8, 0x00001000); // family present
                WriteU32(Result, Off + 12, Base + (uint)(I * Chunk));
                WriteU32(Result, Off + 16, (uint)Len);
                WriteU32(Result, Off + 20, (uint)I);
                WriteU32(Result, Off + 24, (uint)Count);
                WriteU32(Result, Off + 28, Family);
                Array.Copy(Payload, I * Chunk, Result, Off + 32, Len);
                WriteU32(Result, Off + 508, 0x0AB16F30);
            }

            return Result;
        }

        private static void AddRecord(StringBuilder Sb, ushort Address, byte Type, byte[] Payload)
        {
            var Sum = Payload.Length + (Address >> 8) + (Address & 0xFF) + Type;
            foreach (var B in Payload)
                Sum += B;

            Sb.Append(':').Append(Payload.Length.ToString("X2"))
                .Append(Address.ToString("X4")).Append(Type.ToString("X2"));

            foreach (var B in Payload)
                Sb.Append(B.ToString("X2"));

            Sb.Append(((byte)(-Sum & 0xFF)).ToString("X2")).Append('\n');
        }

        private static string BuildIhex(byte[] Payload, uint Base, uint? Entry = null)
        {
            var Sb = new StringBuilder();

            if ((Base >> 16) != 0)
                AddRecord(Sb, 0, 0x04, new[] { (byte)(Base >> 24), (byte)(Base >> 16) });

            for (int Off = 0; Off < Payload.Length; Off += 16)
            {
                var Len = Math.Min(16, Payload.Length - Off);
                var Part = new byte[Len];
                Array.Copy(Payload, Off, Part, 0, Len);
                AddRecord(Sb, (ushort)((Base + (uint)Off) & 0xFFFF), 0x00, Part);
            }

            if (Entry.HasValue)
                AddRecord(Sb, 0, 0x05, new[]
                {
                    (byte)(Entry.Value >> 24), (byte)(Entry.Value >> 16),
                    (byte)(Entry.Value >> 8), (byte)Entry.Value
                });

            AddRecord(Sb, 0, 0x01, Array.Empty<byte>());
            return Sb.ToString();
        }

        [Fact]
        public void Uf2_Assembles_Payload_And_Reports_Options()
        {
            var Payload = Pattern(1000);
            var Raw = BuildUf2(Payload, 0x10000000);
            var Image = new ImageData(Raw, "firmware.uf2");

            Assert.True(Uf2Image.Detect(Image));
            var Firmware = Uf2Image.TryParse(Image);

            Assert.NotNull(Firmware);
            Assert.Equal(3, Firmware.Blocks);
            Assert.Equal(0x10000000u, Firmware.Base);
            Assert.Equal((uint)Payload.Length, Firmware.Size);
            Assert.Equal(Payload, Firmware.Data);
            Assert.True(Firmware.HasFamily);
            Assert.Equal(0xE48BFF56u, Firmware.Family);

            var Plugin = new NyaFsUf2Plugin();
            Assert.True(Plugin.DetectImage(Image));
            var Children = Plugin.GetImages(Image);
            Assert.Single(Children);
            Assert.Equal("firmware.bin", Children[0].Name);
            Assert.Equal(Payload, Children[0].Content);

            var Options = Plugin.ReadOptions(Image).ToDictionary(X => X.Key, X => X.Value);
            Assert.Equal("3", Options["blocks"]);
            Assert.Equal("0x10000000", Options["base"]);
            Assert.Equal("1000", Options["size"]);
            Assert.Equal("0xe48bff56", Options["family"]);
        }

        [Fact]
        public void Uf2_Rejects_Broken_Block()
        {
            var Raw = BuildUf2(Pattern(64), 0x08000000);
            Raw[0] ^= 0xFF;
            Assert.False(Uf2Image.Detect(new ImageData(Raw, "broken.uf2")));
        }

        [Fact]
        public void Ihex_Assembles_Payload_And_Reports_Entry()
        {
            var Payload = Pattern(300);
            var Raw = Encoding.ASCII.GetBytes(BuildIhex(Payload, 0x08000000, 0x08000101));
            var Image = new ImageData(Raw, "firmware.hex");

            Assert.True(IhexImage.Detect(Image));
            var Firmware = IhexImage.TryParse(Image);

            Assert.NotNull(Firmware);
            Assert.Equal(0x08000000u, Firmware.Base);
            Assert.Equal((uint)Payload.Length, Firmware.Size);
            Assert.Equal(Payload, Firmware.Data);
            Assert.Equal((uint?)0x08000101u, Firmware.Entry);

            var Plugin = new NyaFsIhexPlugin();
            Assert.True(Plugin.DetectImage(Image));
            var Children = Plugin.GetImages(Image);
            Assert.Single(Children);
            Assert.Equal(Payload, Children[0].Content);

            var Options = Plugin.ReadOptions(Image).ToDictionary(X => X.Key, X => X.Value);
            Assert.Equal("0x08000000", Options["base"]);
            Assert.Equal("300", Options["size"]);
            Assert.Equal("0x08000101", Options["entry"]);
        }

        [Fact]
        public void Ihex_Rejects_Broken_Checksum()
        {
            var Text = BuildIhex(Pattern(32), 0x08000000);
            var FirstLine = Text.Split('\n')[0];
            var BadChecksum = FirstLine.Substring(0, FirstLine.Length - 2) +
                ((FirstLine.EndsWith("00", StringComparison.Ordinal)) ? "01" : "00");
            var Broken = Text.Replace(FirstLine, BadChecksum);
            Assert.False(IhexImage.Detect(new ImageData(Encoding.ASCII.GetBytes(Broken), "broken.hex")));
        }

        [Fact]
        public void Ihex_Is_Not_Detected_For_Plain_Text()
        {
            var Text = Encoding.ASCII.GetBytes("hello, this is not intel hex\n");
            Assert.False(IhexImage.Detect(new ImageData(Text, "readme.hex")));
        }
    }
}
