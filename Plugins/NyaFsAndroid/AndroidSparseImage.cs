using NyaFs.ImageFormat;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAndroid
{
    /// <summary>
    /// Android sparse image (`simg`/`img2simg` output, magic 0x3AFF26ED).
    /// Expands raw/fill/don't-care chunks into a flat image that the normal
    /// pipeline can inspect. Read-only: the original sparse file is never
    /// rewritten.
    /// </summary>
    public sealed class AndroidSparseImage
    {
        public const uint Magic = 0xED26FF3A;

        public const int RawChunk = 0xCAC1;
        public const int FillChunk = 0xCAC2;
        public const int DontCareChunk = 0xCAC3;
        public const int Crc32Chunk = 0xCAC4;

        private sealed class Chunk
        {
            public int Type;
            public long DataOffset;
            public long DataSize;
            public uint Blocks;
        }

        public readonly bool Correct;
        public readonly ImageData Raw;
        public readonly int BlockSize;
        public readonly long TotalBlocks;
        public readonly long TotalChunks;
        public readonly uint ImageChecksum;
        public readonly long ExpandedSize;

        private readonly Chunk[] Chunks;
        private byte[] Expanded;
        private bool ExpandedTried;
        private readonly object CacheLock = new object();

        private AndroidSparseImage(ImageData Raw, int BlockSize, long TotalBlocks, long TotalChunks,
            uint ImageChecksum, Chunk[] Chunks)
        {
            this.Raw = Raw;
            this.BlockSize = BlockSize;
            this.TotalBlocks = TotalBlocks;
            this.TotalChunks = TotalChunks;
            this.ImageChecksum = ImageChecksum;
            this.Chunks = Chunks;
            ExpandedSize = TotalBlocks * BlockSize;
            Correct = true;
        }


        public static AndroidSparseImage TryParse(ImageData Data)
        {
            if ((Data == null) || (Data.Length < 28))
                return null;

            var Header = Data.ReadArray(0, 28);
            if (ReadLe32(Header, 0) != Magic)
                return null;

            var Major = ReadLe16(Header, 4);
            var FileHeaderSize = ReadLe16(Header, 8);
            var ChunkHeaderSize = ReadLe16(Header, 10);
            var BlockSize = ReadLe32(Header, 12);
            var TotalBlocks = ReadLe32(Header, 16);
            var TotalChunks = ReadLe32(Header, 20);
            var ImageChecksum = ReadLe32(Header, 24);

            if ((Major != 1) || (FileHeaderSize < 28) || (ChunkHeaderSize < 12) ||
                (BlockSize == 0) || (BlockSize > 0x100000) ||
                (TotalBlocks == 0) || (TotalChunks == 0) || (TotalChunks > 10000000))
                return null;

            var Chunks = new List<Chunk>();
            long Position = FileHeaderSize;
            long OutputBlocks = 0;

            for (var I = 0; I < TotalChunks; I++)
            {
                if (Position + ChunkHeaderSize > Data.Length)
                    return null;

                var ChunkHeader = Data.ReadArray(Position, ChunkHeaderSize);
                var Type = ReadLe16(ChunkHeader, 0);
                var Blocks = ReadLe32(ChunkHeader, 4);
                var TotalSize = ReadLe32(ChunkHeader, 8);

                if (TotalSize < ChunkHeaderSize)
                    return null;

                var DataOffset = Position + ChunkHeaderSize;
                var DataSize = TotalSize - ChunkHeaderSize;

                if (DataOffset + DataSize > Data.Length)
                    return null;

                switch (Type)
                {
                    case RawChunk:
                        if ((long)Blocks * BlockSize != DataSize)
                            return null;
                        break;
                    case FillChunk:
                        if (DataSize != 4)
                            return null;
                        break;
                    case DontCareChunk:
                        if (DataSize != 0)
                            return null;
                        break;
                    case Crc32Chunk:
                        if (DataSize != 4)
                            return null;
                        break;
                    default:
                        return null;
                }

                Chunks.Add(new Chunk
                {
                    Type = Type,
                    DataOffset = DataOffset,
                    DataSize = DataSize,
                    Blocks = Blocks
                });

                if ((Type == RawChunk) || (Type == FillChunk) || (Type == DontCareChunk))
                    OutputBlocks += Blocks;

                Position += TotalSize;
            }

            if (OutputBlocks != TotalBlocks)
                return null;

            return new AndroidSparseImage(Data, (int)BlockSize, TotalBlocks, TotalChunks,
                ImageChecksum, Chunks.ToArray());
        }

        public static bool Detect(ImageData Data) => TryParse(Data) != null;

        /// <summary>
        /// Expands all chunks into a flat image. Cached per source image.
        /// Returns null above the 2 GB byte[] limit.
        /// </summary>
        public byte[] Expand()
        {
            lock (CacheLock)
            {
                if (ExpandedTried)
                    return Expanded;
                ExpandedTried = true;

                if (ExpandedSize > Int32.MaxValue)
                    return null;

                var Result = new byte[ExpandedSize];
                long OutPos = 0;
                var Crc = 0xFFFFFFFFu;

                foreach (var Chunk in Chunks)
                {
                    if (Chunk.Type == RawChunk)
                    {
                        var Size = (int)(Chunk.Blocks * BlockSize);
                        var Source = Raw.ReadArray(Chunk.DataOffset, Size);
                        Buffer.BlockCopy(Source, 0, Result, (int)OutPos, Size);
                        Crc = UpdateCrc(Crc, Result, (int)OutPos, Size);
                        OutPos += Size;
                    }
                    else if (Chunk.Type == FillChunk)
                    {
                        var Value = Raw.ReadArray(Chunk.DataOffset, 4);
                        var Size = (int)(Chunk.Blocks * BlockSize);
                        var End = (int)OutPos + Size;
                        for (var I = (int)OutPos; I < End; I += 4)
                        {
                            Result[I] = Value[0];
                            if (I + 1 < End) Result[I + 1] = Value[1];
                            if (I + 2 < End) Result[I + 2] = Value[2];
                            if (I + 3 < End) Result[I + 3] = Value[3];
                        }
                        Crc = UpdateCrc(Crc, Result, (int)OutPos, Size);
                        OutPos += Size;
                    }
                    else if (Chunk.Type == DontCareChunk)
                    {
                        var Size = (int)(Chunk.Blocks * BlockSize);
                        // The array is already zeroed; still fold it into the CRC.
                        Crc = UpdateCrc(Crc, Result, (int)OutPos, Size);
                        OutPos += Size;
                    }
                    else if (Chunk.Type == Crc32Chunk)
                    {
                        var Expected = ReadLe32(Raw.ReadArray(Chunk.DataOffset, 4), 0);
                        if ((Crc ^ 0xFFFFFFFFu) != Expected)
                            return null;
                    }
                }

                if (OutPos != ExpandedSize)
                    return null;

                if ((ImageChecksum != 0) && ((Crc ^ 0xFFFFFFFFu) != ImageChecksum))
                    return null;

                Expanded = Result;
                return Result;
            }
        }

        private static uint UpdateCrc(uint Crc, byte[] Data, int Offset, int Length)
        {
            for (var I = 0; I < Length; I++)
                Crc = CrcTable[(Crc ^ Data[Offset + I]) & 0xFF] ^ (Crc >> 8);
            return Crc;
        }

        private static ushort ReadLe16(byte[] Data, int Offset) =>
            (ushort)(Data[Offset] | (Data[Offset + 1] << 8));

        private static uint ReadLe32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));

        private static readonly uint[] CrcTable = BuildCrcTable();

        private static uint[] BuildCrcTable()
        {
            var Table = new uint[256];
            for (uint I = 0; I < 256; I++)
            {
                var Value = I;
                for (var Bit = 0; Bit < 8; Bit++)
                    Value = ((Value & 1) != 0) ? (0xEDB88320u ^ (Value >> 1)) : (Value >> 1);
                Table[I] = Value;
            }
            return Table;
        }
    }
}
