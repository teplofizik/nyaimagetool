using System;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>Parsed SGI EFS superblock and shared on-disk helpers.</summary>
    internal sealed class SgiEfsSuperblock
    {
        public uint Size;
        public uint FirstCg;
        public uint CgFsize;
        public ushort CgIsize;
        public ushort Sectors;
        public ushort Heads;
        public ushort CgCount;
        public ushort Dirty;
        public uint Time;
        public uint Magic;
        public string FsName = "";
        public string FsPack = "";
        public uint BitmapSize;
        public uint FreeBlocks;
        public uint FreeInodes;
        public uint BitmapBlock;
        public uint ReplicaBlock;
        public uint LastAllocatedInode;
        public uint Checksum;
    }

    internal struct SgiEfsExtent
    {
        public byte Magic;
        public uint Block;
        public byte Length;
        public uint Offset;

        public static SgiEfsExtent Parse(byte[] Data, long Offset)
        {
            int Off = checked((int)Offset);
            return new SgiEfsExtent
            {
                Magic = Data[Off],
                Block = ((uint)Data[Off + 1] << 16) | ((uint)Data[Off + 2] << 8) | Data[Off + 3],
                Length = Data[Off + 4],
                Offset = ((uint)Data[Off + 5] << 16) | ((uint)Data[Off + 6] << 8) | Data[Off + 7]
            };
        }

        public void Write(byte[] Data, int Offset)
        {
            Data[Offset] = Magic;
            Data[Offset + 1] = (byte)(Block >> 16);
            Data[Offset + 2] = (byte)(Block >> 8);
            Data[Offset + 3] = (byte)Block;
            Data[Offset + 4] = Length;
            Data[Offset + 5] = (byte)(Offset24 >> 16);
            Data[Offset + 6] = (byte)(Offset24 >> 8);
            Data[Offset + 7] = (byte)Offset24;
        }

        private uint Offset24 => Offset & 0xFFFFFF;
    }

    internal static class SgiEfsFormat
    {
        public const int BlockSize = 512;
        public const int InodeSize = 128;
        public const int InodesPerBlock = 4;
        public const int DirectExtents = 12;
        public const int MaxExtentBlocks = 248;
        public const int ExtentsPerBlock = BlockSize / 8;
        public const int SuperblockBlock = 1;
        public const int SuperblockSize = 92;
        public const int DirectoryHeaderSize = 4;
        public const int RootInode = 2;
        public const uint MaxBlocks = 0x01000000;

        public const ushort DirMagic = 0xBEEF;
        public const uint OldMagic = 0x00072959;
        public const uint NewMagic = 0x0007295A;
        public const uint VolumeHeaderMagic = 0x0BE5A941;
        public const int VolumePartitionTableOffset = 312;
        public const int VolumePartitionCount = 16;
        public const int PartitionTypeSysV = 5;
        public const int PartitionTypeEfs = 7;

        public const ushort ModeMask = 0xF000;
        public const ushort ModeFifo = 0x1000;
        public const ushort ModeChar = 0x2000;
        public const ushort ModeDir = 0x4000;
        public const ushort ModeBlock = 0x6000;
        public const ushort ModeFile = 0x8000;
        public const ushort ModeSymLink = 0xA000;
        public const ushort ModeSocket = 0xC000;

        public static ushort ReadBe16(byte[] Data, int Offset) =>
            (ushort)((Data[Offset] << 8) | Data[Offset + 1]);

        public static uint ReadBe32(byte[] Data, int Offset) =>
            ((uint)Data[Offset] << 24) | ((uint)Data[Offset + 1] << 16) |
            ((uint)Data[Offset + 2] << 8) | Data[Offset + 3];

        public static ushort ReadBe16(byte[] Data, long Offset) =>
            ReadBe16(Data, checked((int)Offset));

        public static uint ReadBe32(byte[] Data, long Offset) =>
            ReadBe32(Data, checked((int)Offset));

        public static void WriteBe16(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)(Value >> 8);
            Data[Offset + 1] = (byte)Value;
        }

        public static void WriteBe32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)(Value >> 24);
            Data[Offset + 1] = (byte)(Value >> 16);
            Data[Offset + 2] = (byte)(Value >> 8);
            Data[Offset + 3] = (byte)Value;
        }

        public static uint SuperblockChecksum(byte[] Data, int Offset, bool NewAlgorithm)
        {
            uint Sum = 0;
            for (int I = 0; I < SuperblockSize - 4; I += 2)
            {
                ushort Value = ReadBe16(Data, Offset + I);
                Sum ^= Value;
                bool Carry = NewAlgorithm && ((Sum & 0x80000000u) != 0);
                Sum = (Sum << 1) | (Carry ? 1u : 0u);
            }
            return Sum;
        }

        public static bool ValidateChecksum(byte[] Data, int Offset)
        {
            uint Stored = ReadBe32(Data, Offset + SuperblockSize - 4);
            if (Stored == 0)
                return true;
            return (Stored == SuperblockChecksum(Data, Offset, false)) ||
                (Stored == SuperblockChecksum(Data, Offset, true));
        }

        public static bool TryParseSuperblock(byte[] Data, long BaseOffset, out SgiEfsSuperblock Sb)
        {
            Sb = null;
            long SbOffset = BaseOffset + SuperblockBlock * (long)BlockSize;
            if ((SbOffset < 0) || (SbOffset + SuperblockSize > Data.Length))
                return false;
            int Off = checked((int)SbOffset);
            uint Magic = ReadBe32(Data, Off + 28);
            if ((Magic != OldMagic) && (Magic != NewMagic))
                return false;

            var Parsed = new SgiEfsSuperblock
            {
                Size = ReadBe32(Data, Off + 0),
                FirstCg = ReadBe32(Data, Off + 4),
                CgFsize = ReadBe32(Data, Off + 8),
                CgIsize = ReadBe16(Data, Off + 12),
                Sectors = ReadBe16(Data, Off + 14),
                Heads = ReadBe16(Data, Off + 16),
                CgCount = ReadBe16(Data, Off + 18),
                Dirty = ReadBe16(Data, Off + 20),
                Time = ReadBe32(Data, Off + 24),
                Magic = Magic,
                FsName = DecodeFixed(Data, Off + 32, 6),
                FsPack = DecodeFixed(Data, Off + 38, 6),
                BitmapSize = ReadBe32(Data, Off + 44),
                FreeBlocks = ReadBe32(Data, Off + 48),
                FreeInodes = ReadBe32(Data, Off + 52),
                BitmapBlock = ReadBe32(Data, Off + 56),
                ReplicaBlock = ReadBe32(Data, Off + 60),
                LastAllocatedInode = ReadBe32(Data, Off + 64),
                Checksum = ReadBe32(Data, Off + 88)
            };

            if ((Parsed.Size < 4) || (Parsed.Size > MaxBlocks))
                return false;
            if ((Parsed.FirstCg <= 2) || (Parsed.FirstCg >= Parsed.Size))
                return false;
            if ((Parsed.CgFsize == 0) || (Parsed.CgIsize == 0) || (Parsed.CgCount == 0))
                return false;
            if ((long)Parsed.FirstCg + (long)Parsed.CgCount * Parsed.CgFsize > Parsed.Size)
                return false;
            if ((Parsed.BitmapSize == 0) || ((long)Parsed.BitmapSize * 8 < Parsed.Size))
                return false;
            if ((long)BaseOffset + (long)Parsed.Size * BlockSize > Data.Length)
                return false;
            if (!ValidateChecksum(Data, Off))
                return false;
            Sb = Parsed;
            return true;
        }

        public static bool TryFindVolume(byte[] Data, out long BaseOffset, out SgiEfsSuperblock Sb)
        {
            BaseOffset = 0;
            Sb = null;
            if ((Data == null) || (Data.Length < 2 * BlockSize))
                return false;

            if (TryParseSuperblock(Data, 0, out Sb))
            {
                BaseOffset = 0;
                return true;
            }

            if ((Data.Length < BlockSize + 92) || (ReadBe32(Data, 0) != VolumeHeaderMagic))
                return false;

            uint Sum = 0;
            for (int I = 0; I < BlockSize; I += 4)
                Sum += ReadBe32(Data, I);
            if (Sum != 0)
                return false;

            for (int I = 0; I < VolumePartitionCount; I++)
            {
                int Off = VolumePartitionTableOffset + I * 12;
                uint Blocks = ReadBe32(Data, Off);
                uint First = ReadBe32(Data, Off + 4);
                uint Type = ReadBe32(Data, Off + 8);
                if ((Type != PartitionTypeEfs) && (Type != PartitionTypeSysV))
                    continue;
                if ((Blocks == 0) || (First == 0))
                    continue;
                long CandidateBase = (long)First * BlockSize;
                if ((CandidateBase < 0) || (CandidateBase + 2 * BlockSize > Data.Length))
                    continue;
                if (TryParseSuperblock(Data, CandidateBase, out SgiEfsSuperblock Candidate))
                {
                    BaseOffset = CandidateBase;
                    Sb = Candidate;
                    return true;
                }
            }
            return false;
        }

        public static bool IsSgiEfs(byte[] Data) => TryFindVolume(Data, out _, out _);

        public static string DecodeFixed(byte[] Data, int Offset, int Length)
        {
            int End = Offset;
            while ((End < Offset + Length) && (Data[End] != 0))
                End++;
            return DecodeBytes(Data, Offset, End - Offset);
        }

        public static string DecodeBytes(byte[] Data, int Offset, int Length)
        {
            if (Length <= 0)
                return "";
            try
            {
                return new UTF8Encoding(false, true).GetString(Data, Offset, Length);
            }
            catch
            {
                return Encoding.Latin1.GetString(Data, Offset, Length);
            }
        }

        public static byte[] EncodeName(string Name)
        {
            return Encoding.UTF8.GetBytes(Name ?? "");
        }

        public static bool IsValidName(string Name)
        {
            if (String.IsNullOrEmpty(Name))
                return false;
            byte[] Bytes = EncodeName(Name);
            if ((Bytes.Length < 1) || (Bytes.Length > 255))
                return false;
            if ((Name == ".") || (Name == ".."))
                return false;
            foreach (byte B in Bytes)
                if ((B == 0) || (B == (byte)'/'))
                    return false;
            return true;
        }

        public static DateTime UnixToTime(uint Seconds)
        {
            if (Seconds == 0)
                return DateTime.MinValue;
            try
            {
                return DateTimeOffset.FromUnixTimeSeconds(Seconds).UtcDateTime;
            }
            catch
            {
                return DateTime.MinValue;
            }
        }

        public static uint TimeToUnix(DateTime Time)
        {
            if (Time == DateTime.MinValue)
                return 0;
            DateTime Utc = Time.Kind == DateTimeKind.Utc ? Time
                : Time.Kind == DateTimeKind.Local ? Time.ToUniversalTime()
                : DateTime.SpecifyKind(Time, DateTimeKind.Utc);
            long Seconds = new DateTimeOffset(Utc).ToUnixTimeSeconds();
            if (Seconds <= 0)
                return 0;
            if (Seconds > UInt32.MaxValue)
                return UInt32.MaxValue;
            return (uint)Seconds;
        }

        public static bool IsValidGeometryBlock(uint Block, uint Length, uint TotalBlocks)
        {
            if ((Length == 0) || (Block >= TotalBlocks))
                return false;
            return (long)Block + Length <= TotalBlocks;
        }
    }
}
