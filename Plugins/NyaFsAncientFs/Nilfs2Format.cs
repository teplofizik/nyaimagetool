using System;
using System.Buffers.Binary;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Constants, on-disk helpers and CRC32-LE routines for NILFS2
    /// (Linux log-structured filesystem, on-disk revision 2).
    /// </summary>
    internal static class Nilfs2Format
    {
        public const ushort Magic = 0x3434;
        public const uint SegmentSummaryMagic = 0x1EAFFA11;
        public const uint CurrentRevision = 2;
        public const int SuperblockOffset = 1024;
        public const int SuperblockBytes = 0x118;
        public const int SuperblockRecordSize = 1024;
        public const int MinBlockSize = 1024;
        public const int MaxBlockSize = 65536;
        public const int MinInodeSize = 128;
        public const int InodeSize = 128;
        public const int DatEntrySize = 32;
        public const int CheckpointSize = 192;
        public const int SegmentUsageSize = 16;
        public const int SegmentSummarySize = 64;
        public const int FinfoSize = 24;
        public const int BinfoVSize = 16;
        public const int BinfoDatSize = 16;
        public const int SuperRootHeaderSize = 16;
        public const int SuperRootSize = SuperRootHeaderSize + 3 * InodeSize; // 400
        public const int MinSegmentBlocks = 16;
        public const int MinReservedSegments = 8;
        public const int RootInode = 2;
        public const int DatInode = 3;
        public const int CpFileInode = 4;
        public const int SuFileInode = 5;
        public const int IFilInode = 6;
        public const int FirstUserInode = 11;
        public const ushort ValidFs = 1;

        public const ushort SsLogBgn = 0x0001;
        public const ushort SsLogEnd = 0x0002;
        public const ushort SsSuperRoot = 0x0004;

        public const uint ModeTypeMask = 0xF000;
        public const uint ModeMask = 0x0FFF;
        public const uint ModeFifo = 0x1000;
        public const uint ModeChar = 0x2000;
        public const uint ModeDir = 0x4000;
        public const uint ModeBlock = 0x6000;
        public const uint ModeFile = 0x8000;
        public const uint ModeSymlink = 0xA000;
        public const uint ModeSocket = 0xC000;

        public const byte FtUnknown = 0;
        public const byte FtFile = 1;
        public const byte FtDir = 2;
        public const byte FtChar = 3;
        public const byte FtBlock = 4;
        public const byte FtFifo = 5;
        public const byte FtSock = 6;
        public const byte FtSymlink = 7;

        public const uint CheckpointInvalid = 1u << 1;
        public const uint SegmentUsageActive = 1u;
        public const uint SegmentUsageDirty = 2u;

        public const byte BmapLarge = 0x01;

        public static ushort ReadLe16(byte[] Data, int Offset) =>
            BinaryPrimitives.ReadUInt16LittleEndian(Data.AsSpan(Offset));

        public static uint ReadLe32(byte[] Data, int Offset) =>
            BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(Offset));

        public static ulong ReadLe64(byte[] Data, int Offset) =>
            BinaryPrimitives.ReadUInt64LittleEndian(Data.AsSpan(Offset));

        public static void WriteLe16(byte[] Data, int Offset, uint Value) =>
            BinaryPrimitives.WriteUInt16LittleEndian(Data.AsSpan(Offset), (ushort)Value);

        public static void WriteLe32(byte[] Data, int Offset, uint Value) =>
            BinaryPrimitives.WriteUInt32LittleEndian(Data.AsSpan(Offset), Value);

        public static void WriteLe64(byte[] Data, int Offset, ulong Value) =>
            BinaryPrimitives.WriteUInt64LittleEndian(Data.AsSpan(Offset), Value);

        public static byte[] CopySlice(byte[] Data, int Offset, int Length)
        {
            byte[] Result = new byte[Length];
            Buffer.BlockCopy(Data, Offset, Result, 0, Length);
            return Result;
        }

        /// <summary>Linux crc32_le(): reflected CRC-32 (0xEDB88320) without pre/post inversion.</summary>
        public static uint Crc32Le(uint Seed, byte[] Data, int Offset, int Length)
        {
            uint Crc = Seed;
            int End = Offset + Length;
            for (int I = Offset; I < End; I++)
            {
                Crc ^= Data[I];
                for (int B = 0; B < 8; B++)
                    Crc = (Crc & 1) != 0 ? (Crc >> 1) ^ 0xEDB88320u : Crc >> 1;
            }
            return Crc;
        }

        public static string ReadCString(byte[] Data, int Offset, int MaxLength)
        {
            int Length = 0;
            while ((Length < MaxLength) && (Offset + Length < Data.Length) && (Data[Offset + Length] != 0))
                Length++;
            return Encoding.UTF8.GetString(Data, Offset, Length);
        }

        public static void WriteCString(byte[] Data, int Offset, int MaxLength, byte[] Value)
        {
            int Len = Math.Min(Value.Length, MaxLength);
            Buffer.BlockCopy(Value, 0, Data, Offset, Len);
            for (int I = Len; I < MaxLength; I++)
                Data[Offset + I] = 0;
        }

        public static int Log2Pow2(int Value)
        {
            int Log = 0;
            while ((1 << Log) < Value)
                Log++;
            return Log;
        }

        public static bool IsPow2(int Value) => (Value > 0) && ((Value & (Value - 1)) == 0);

        public static byte FileTypeFromMode(uint Mode)
        {
            switch (Mode & ModeTypeMask)
            {
                case ModeFile: return FtFile;
                case ModeDir: return FtDir;
                case ModeChar: return FtChar;
                case ModeBlock: return FtBlock;
                case ModeFifo: return FtFifo;
                case ModeSocket: return FtSock;
                case ModeSymlink: return FtSymlink;
                default: return FtUnknown;
            }
        }

        /// <summary>Linux new_encode_dev()/huge_encode_dev() for 32-bit dev_t.</summary>
        public static ulong EncodeDevice(uint Major, uint Minor)
        {
            ulong MinorLow = Minor & 0xFFu;
            ulong MinorHigh = (Minor >> 8) & 0xFFF00u;
            return MinorLow | ((ulong)(Major & 0xFFFu) << 8) | (MinorHigh << 12);
        }

        public static void DecodeDevice(ulong Value, out uint Major, out uint Minor)
        {
            uint V = (uint)(Value & 0xFFFFFFFFu);
            Major = (V & 0xFFF00u) >> 8;
            Minor = (V & 0xFFu) | ((V >> 12) & 0xFFF00u);
        }

        public static string VolumeLabel(byte[] Data, int Offset = 0xA8) =>
            ReadCString(Data, Offset, 80);

        public static string UuidString(byte[] Sb, int Offset = 0x98)
        {
            var B = new StringBuilder(36);
            for (int I = 0; I < 16; I++)
            {
                if ((I == 4) || (I == 6) || (I == 8) || (I == 10))
                    B.Append('-');
                B.Append(Sb[Offset + I].ToString("x2"));
            }
            return B.ToString();
        }
    }
}
