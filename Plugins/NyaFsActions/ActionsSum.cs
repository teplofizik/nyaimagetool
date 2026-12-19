using NyaFs.ImageFormat;
using System;

namespace NyaFsActions
{
    /// <summary>Little-endian word checksums used by Actions firmware containers.</summary>
    internal static class ActionsSum
    {
        public static uint Sum32(ImageData Image, long Offset, long Length)
        {
            if (Image == null || Offset < 0 || Length <= 0 || Offset >= Image.Length)
                return 0;

            if (Offset + Length > Image.Length)
                Length = Image.Length - Offset;

            ulong Sum = 0;
            long Pos = Offset;
            long Remaining = Length;
            var Buffer = new byte[65536];

            while (Remaining >= 4)
            {
                int Chunk = (int)Math.Min(Buffer.Length, Remaining);
                Chunk -= Chunk % 4;
                if (Chunk < 4)
                    break;

                var Data = Image.ReadArray(Pos, Chunk);
                for (int I = 0; I < Chunk; I += 4)
                {
                    uint W = (uint)(Data[I] | (Data[I + 1] << 8) | (Data[I + 2] << 16) | (Data[I + 3] << 24));
                    Sum += W;
                }

                Pos += Chunk;
                Remaining -= Chunk;
            }

            if (Remaining > 0)
            {
                var Tail = Image.ReadArray(Pos, Remaining);
                uint W = 0;
                for (int I = 0; I < Remaining && I < 4; I++)
                    W |= (uint)Tail[I] << (8 * I);
                Sum += W;
            }

            return unchecked((uint)Sum);
        }

        public static ushort Sum16(ImageData Image, long Offset, long Length)
        {
            if (Image == null || Offset < 0 || Length <= 0 || Offset >= Image.Length)
                return 0;

            if (Offset + Length > Image.Length)
                Length = Image.Length - Offset;

            ulong Sum = 0;
            long Pos = Offset;
            long Remaining = Length;
            var Buffer = new byte[65536];

            while (Remaining >= 2)
            {
                int Chunk = (int)Math.Min(Buffer.Length, Remaining);
                Chunk -= Chunk % 2;
                if (Chunk < 2)
                    break;

                var Data = Image.ReadArray(Pos, Chunk);
                for (int I = 0; I < Chunk; I += 2)
                    Sum += (uint)(Data[I] | (Data[I + 1] << 8));

                Pos += Chunk;
                Remaining -= Chunk;
            }

            return unchecked((ushort)Sum);
        }

        public static string ReadCString(ImageData Image, long Offset, int MaxLength)
        {
            if (Image == null || Offset < 0 || Offset >= Image.Length || MaxLength <= 0)
                return "";

            int Available = (int)Math.Min(MaxLength, Image.Length - Offset);
            var Data = Image.ReadArray(Offset, Available);
            int End = 0;
            while (End < Data.Length && Data[End] != 0)
                End++;
            return System.Text.Encoding.ASCII.GetString(Data, 0, End);
        }
    }
}
