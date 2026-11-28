using System;

namespace NyaFsAllwinner
{
    /// <summary>
    /// Some Allwinner Tina/CarPlay builds write a SquashFS superblock with the
    /// `inode_count` dword moved to 0x1C and the following fields shifted by -4.
    /// The reference unpacker (`unpack_fw.py`) detects this and rotates the first
    /// 0x20 bytes back into the standard order before parsing.
    /// </summary>
    public static class SunxiSquashFs
    {
        public const uint Magic = 0x73717368;
        public const int SuperblockSize = 0x60;

        public static bool IsStandard(byte[] Data)
        {
            if ((Data == null) || (Data.Length < SuperblockSize))
                return false;
            if (ReadU32(Data, 0) != Magic)
                return false;

            var Compression = ReadU16(Data, 0x14);
            if ((Compression < 1) || (Compression > 6))
                return false;

            var Major = ReadU16(Data, 0x1C);
            var Minor = ReadU16(Data, 0x1E);
            if ((Major != 4) || (Minor != 0))
                return false;

            var BlockSize = ReadU32(Data, 0x0C);
            if ((BlockSize < 0x1000) || (BlockSize > 0x100000) ||
                ((BlockSize & (BlockSize - 1)) != 0))
                return false;

            if (ReadU16(Data, 0x16) != Log2(BlockSize))
                return false;

            return ReadU16(Data, 0x1A) > 0;
        }

        public static bool IsShuffled(byte[] Data)
        {
            if ((Data == null) || (Data.Length < SuperblockSize))
                return false;
            if (ReadU32(Data, 0) != Magic)
                return false;
            if (IsStandard(Data))
                return false;

            var Copy = new byte[SuperblockSize];
            Buffer.BlockCopy(Data, 0, Copy, 0, SuperblockSize);
            Rotate(Copy);
            return IsStandard(Copy);
        }

        /// <summary>
        /// Normalize the superblock in place. Returns true when the data is (or became)
        /// a standard SquashFS superblock.
        /// </summary>
        public static bool TryFix(byte[] Data)
        {
            if ((Data == null) || (Data.Length < SuperblockSize))
                return false;
            if (IsStandard(Data))
                return true;

            Rotate(Data);
            return IsStandard(Data);
        }

        private static void Rotate(byte[] Data)
        {
            var Source = new byte[0x20];
            Buffer.BlockCopy(Data, 0, Source, 0, 0x20);

            Buffer.BlockCopy(Source, 0x1C, Data, 0x04, 4);
            Buffer.BlockCopy(Source, 0x04, Data, 0x08, 0x18);
        }

        private static uint Log2(uint Value)
        {
            uint Result = 0;
            while ((Value >>= 1) != 0)
                Result++;
            return Result;
        }

        private static ushort ReadU16(byte[] Data, int Offset) =>
            (ushort)(Data[Offset] | (Data[Offset + 1] << 8));

        private static uint ReadU32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) |
                (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));
    }
}
