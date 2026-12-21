using System;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// On-disk constants and primitive encoders for the Plan 9 kfs file system.
    /// All integers are little-endian (Plan 9 on 386/ARM was little-endian).
    /// </summary>
    public static class KfsFormat
    {
        public const int TagSize = 8;
        public const int DentrySize = 88;
        public const int NameLength = 28;
        public const int DirectBlocks = 6;

        public const int MinBlockSize = 512;
        public const int MaxBlockSize = 16 * 1024;
        public const int DefaultBlockSize = 4096;

        public const ushort ModeAllocated = 0x8000;
        public const ushort ModeDirectory = 0x4000;
        public const ushort ModeAppend = 0x2000;
        public const ushort ModeLock = 0x1000;
        public const uint QpDir = 0x80000000;
        public const uint QpNone = 0;
        public const uint QpRoot = 1;
        public const uint QpSuper = 2;

        public const int TagNone = 0;
        public const int TagSuper = 1;
        public const int TagDir = 2;
        public const int TagInd1 = 3;
        public const int TagInd2 = 4;
        public const int TagFile = 5;
        public const int TagFree = 6;

        public const string WrenMagic = "kfs wren device\n";

        public static int BufferSize(int blockSize) => blockSize - TagSize;
        public static int DirPerBuf(int blockSize) => BufferSize(blockSize) / DentrySize;
        public static int IndPerBuf(int blockSize) => BufferSize(blockSize) / 4;
        public static int FreeEntriesPerBuf(int blockSize) =>
            (BufferSize(blockSize) - 32 - 4) / 4;

        public static ushort ReadU16(byte[] Data, int Offset) =>
            (ushort)(Data[Offset] | (Data[Offset + 1] << 8));

        public static short ReadI16(byte[] Data, int Offset) =>
            unchecked((short)ReadU16(Data, Offset));

        public static uint ReadU32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) |
                (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));

        public static int ReadI32(byte[] Data, int Offset) =>
            unchecked((int)ReadU32(Data, Offset));

        public static void WriteU16(byte[] Data, int Offset, ushort Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
        }

        public static void WriteI16(byte[] Data, int Offset, short Value) =>
            WriteU16(Data, Offset, unchecked((ushort)Value));

        public static void WriteU32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
            Data[Offset + 2] = (byte)(Value >> 16);
            Data[Offset + 3] = (byte)(Value >> 24);
        }

        public static void WriteI32(byte[] Data, int Offset, int Value) =>
            WriteU32(Data, Offset, unchecked((uint)Value));

        public static void ReadTag(byte[] Block, int BlockSize, out int Tag, out uint Path)
        {
            int O = BufferSize(BlockSize);
            Tag = ReadU16(Block, O + 2);
            Path = ReadU32(Block, O + 4);
        }

        public static void WriteTag(byte[] Block, int BlockSize, int Tag, uint Path)
        {
            int O = BufferSize(BlockSize);
            // The two pad bytes stay zero in freshly formatted blocks.
            WriteU16(Block, O + 2, (ushort)Tag);
            WriteU32(Block, O + 4, Path);
        }

        public static bool TagMatches(byte[] Block, int BlockSize, int Tag, uint WantedPath)
        {
            ReadTag(Block, BlockSize, out int ActualTag, out uint ActualPath);
            if (ActualTag != Tag)
                return false;
            if (WantedPath == QpNone)
                return true;
            return (ActualPath & ~QpDir) == (WantedPath & ~QpDir);
        }

        /// <summary>
        /// Parses the leading "kfs wren device\n&lt;RBUFSIZE&gt;\n" note in block 0.
        /// </summary>
        public static bool TryReadGeometry(byte[] Data, out int BlockSize, out int TotalBlocks)
        {
            BlockSize = 0;
            TotalBlocks = 0;
            if ((Data == null) || (Data.Length < 3 * MinBlockSize))
                return false;

            int MagicOffset = 256;
            if (MagicOffset + WrenMagic.Length >= Data.Length)
                return false;
            for (int I = 0; I < WrenMagic.Length; I++)
                if (Data[MagicOffset + I] != (byte)WrenMagic[I])
                    return false;

            int P = MagicOffset + WrenMagic.Length;
            int Value = 0;
            int Digits = 0;
            while ((P < Data.Length) && (Data[P] >= (byte)'0') && (Data[P] <= (byte)'9'))
            {
                if (Digits >= 6)
                    return false;
                Value = Value * 10 + (Data[P] - '0');
                Digits++;
                P++;
            }
            if ((Digits == 0) || (P >= Data.Length) || (Data[P] != (byte)'\n'))
                return false;
            if ((Value < MinBlockSize) || (Value > MaxBlockSize) || ((Value % 512) != 0))
                return false;
            if ((Data.LongLength % Value) != 0)
                return false;
            long Blocks = Data.LongLength / Value;
            if ((Blocks < 3) || (Blocks > Int32.MaxValue))
                return false;

            BlockSize = Value;
            TotalBlocks = (int)Blocks;
            return true;
        }

        public static bool IsValidName(string Name)
        {
            if (String.IsNullOrEmpty(Name) || (Name == ".") || (Name == ".."))
                return false;
            byte[] Bytes = Encoding.UTF8.GetBytes(Name);
            if ((Bytes.Length == 0) || (Bytes.Length >= NameLength))
                return false;
            foreach (byte B in Bytes)
                if ((B <= 0x20) || (B == (byte)'/'))
                    return false;
            return true;
        }
    }
}
