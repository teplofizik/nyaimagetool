using System;
using System.Text;

namespace NyaFsAndroid
{
    /// <summary>
    /// MediaTek LK partition image: 512-byte header (magic 0x58881688,
    /// payload size, name[32], load address, mode) followed by the payload.
    /// </summary>
    public sealed class MtkLkImage
    {
        public const int HeaderSize = 512;
        public const uint Magic = 0x58881688;

        public readonly bool Correct;
        public readonly uint PayloadSize;
        public readonly string Name;
        public readonly uint LoadAddress;
        public readonly uint Mode;
        public readonly byte[] Payload;

        private MtkLkImage(uint PayloadSize, string Name, uint LoadAddress, uint Mode, byte[] Payload)
        {
            this.PayloadSize = PayloadSize;
            this.Name = Name;
            this.LoadAddress = LoadAddress;
            this.Mode = Mode;
            this.Payload = Payload;
            Correct = true;
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static MtkLkImage TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < HeaderSize))
                return null;
            if (ReadU32(Data, 0) != Magic)
                return null;

            var Size = ReadU32(Data, 4);
            if ((Size == 0) || ((ulong)HeaderSize + Size > (ulong)Data.Length))
                return null;

            var Name = ReadName(Data, 8);
            if (Name == null)
                return null;

            var Payload = new byte[Size];
            Buffer.BlockCopy(Data, HeaderSize, Payload, 0, (int)Size);
            return new MtkLkImage(Size, Name, ReadU32(Data, 40), ReadU32(Data, 44), Payload);
        }

        private static string ReadName(byte[] Data, int Offset)
        {
            var End = Offset;
            while ((End < Offset + 32) && (Data[End] != 0))
                End++;
            for (var I = Offset; I < End; I++)
                if ((Data[I] < 0x20) || (Data[I] > 0x7E))
                    return null;
            return Encoding.ASCII.GetString(Data, Offset, End - Offset);
        }

        private static uint ReadU32(byte[] Data, long Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));
    }
}
