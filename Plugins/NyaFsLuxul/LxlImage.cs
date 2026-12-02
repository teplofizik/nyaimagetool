using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsLuxul
{
    /// <summary>
    /// Luxul router firmware (`LXL#`), produced by OpenWrt `firmware-utils/lxlfw`.
    ///
    /// Packed header:
    ///   0x00  "LXL#"
    ///   0x04  u32 version (0..3)
    ///   0x08  u32 header length (12/32/36/44 by version)
    ///   0x0C  v1+: u32 flags (bit 0 = Luxul), char board[16]
    ///   0x20  v2+: u8 release[4]
    ///   0x24  v3+: u32 blobs offset, u32 blobs length
    ///
    /// The firmware image (uImage + SquashFS) starts at the header length and
    /// runs up to the blob area (v3) or the end of the file. The blob area holds
    /// `D#` records: u16 type, u32 length, data; type 1 = certificate,
    /// type 2 = signature.
    /// </summary>
    public sealed class LxlImage
    {
        public const int MinHeaderSize = 12;
        public const int MaxSize = 512 * 1024 * 1024;
        public const int BlobHeaderSize = 8;

        public sealed class Blob
        {
            public int Type;
            public int Offset;
            public int Length;
        }

        public readonly bool Correct;
        public readonly uint Version;
        public readonly int HeaderLength;
        public readonly uint Flags;
        public readonly string Board;
        public readonly byte[] Release;
        public readonly int BlobsOffset;
        public readonly int BlobsLength;
        public readonly int PayloadOffset;
        public readonly int PayloadSize;
        public readonly Blob[] Blobs;

        private LxlImage(uint Version, int HeaderLength, uint Flags, string Board, byte[] Release,
            int BlobsOffset, int BlobsLength, int PayloadSize, Blob[] Blobs)
        {
            this.Version = Version;
            this.HeaderLength = HeaderLength;
            this.Flags = Flags;
            this.Board = Board;
            this.Release = Release;
            this.BlobsOffset = BlobsOffset;
            this.BlobsLength = BlobsLength;
            this.PayloadOffset = HeaderLength;
            this.PayloadSize = PayloadSize;
            this.Blobs = Blobs;
            Correct = true;
        }

        public bool IsLuxul => (Flags & 1) != 0;

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static bool HasSignature(byte[] Head) =>
            (Head != null) && (Head.Length >= 4) &&
            (Head[0] == (byte)'L') && (Head[1] == (byte)'X') &&
            (Head[2] == (byte)'L') && (Head[3] == (byte)'#');

        public static LxlImage TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < MinHeaderSize) || (Data.Length > MaxSize))
                return null;
            if (!HasSignature(Data))
                return null;

            var Version = ReadU32(Data, 4);
            if (Version > 3)
                return null;

            var ExpectedHeader = HeaderLengthFor(Version);
            var HeaderLength = (int)ReadU32(Data, 8);
            if ((HeaderLength < MinHeaderSize) || (HeaderLength > Data.Length) ||
                (HeaderLength < ExpectedHeader))
                return null;

            uint Flags = 0;
            var Board = "";
            byte[] Release = null;
            var BlobsOffset = 0;
            var BlobsLength = 0;

            if (Version >= 1)
            {
                Flags = ReadU32(Data, 0x0C);
                Board = ReadAscii(Data, 0x10, 16);
            }
            if (Version >= 2)
            {
                Release = new byte[4];
                Buffer.BlockCopy(Data, 0x20, Release, 0, 4);
            }
            if (Version >= 3)
            {
                BlobsOffset = (int)ReadU32(Data, 0x24);
                BlobsLength = (int)ReadU32(Data, 0x28);
                if ((BlobsOffset < HeaderLength) || (BlobsLength < 0) ||
                    ((long)BlobsOffset + BlobsLength > Data.Length))
                    return null;
            }

            var PayloadEnd = (Version >= 3 && BlobsOffset > 0) ? BlobsOffset : Data.Length;
            if (PayloadEnd < HeaderLength)
                return null;

            var PayloadSize = PayloadEnd - HeaderLength;
            if (PayloadSize <= 0)
                return null;

            var Blobs = new List<Blob>();
            if (Version >= 3 && BlobsLength > 0)
            {
                var Position = BlobsOffset;
                var End = BlobsOffset + BlobsLength;
                while (Position + BlobHeaderSize <= End)
                {
                    if ((Data[Position] != (byte)'D') || (Data[Position + 1] != (byte)'#'))
                        break;

                    var Type = ReadU16(Data, Position + 2);
                    var Length = (int)ReadU32(Data, Position + 4);
                    if ((Length < 0) || (Position + BlobHeaderSize + Length > End))
                        break;

                    Blobs.Add(new Blob
                    {
                        Type = Type,
                        Offset = Position + BlobHeaderSize,
                        Length = Length
                    });
                    Position += BlobHeaderSize + Length;
                }
            }

            return new LxlImage(Version, HeaderLength, Flags, Board, Release,
                BlobsOffset, BlobsLength, PayloadSize, Blobs.ToArray());
        }

        private static int HeaderLengthFor(uint Version)
        {
            switch (Version)
            {
                case 0: return 12;
                case 1: return 32;
                case 2: return 36;
                case 3: return 44;
                default: return 0;
            }
        }

        private static string ReadAscii(byte[] Data, int Offset, int Length)
        {
            var End = Offset;
            var Limit = Math.Min(Data.Length, Offset + Length);
            while ((End < Limit) && (Data[End] != 0))
                End++;
            return Encoding.ASCII.GetString(Data, Offset, End - Offset);
        }

        private static ushort ReadU16(byte[] Data, int Offset) =>
            (ushort)(Data[Offset] | (Data[Offset + 1] << 8));

        private static uint ReadU32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));
    }
}
