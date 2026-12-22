using System;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// On-disk constants and structures for the SCO UnixWare/OpenServer BFS
    /// filesystem (magic 0x1BADFACE, 512-byte blocks, 64-byte inodes).
    /// </summary>
    internal static class ScoBfsFormat
    {
        public const int BlockSize = 512;
        public const int SuperblockSize = 512;
        public const int InodeSize = 64;
        public const int DirEntrySize = 16;
        public const int NameLength = 14;
        public const int InodesPerBlock = 8;
        public const uint Magic = 0x1BADFACEu;
        public const ushort RootIno = 2;
        public const uint TypeFile = 1;
        public const uint TypeDir = 2;
        public const int MaxInodes = 512;
        public const int MaxDataBlock = 0x7FFFFF; // 4 GiB byte address space; byte[] limit is lower
        public const uint EmptyEOffset = 0xFFFFFFFFu;

        public const uint ModeTypeDir = 0x4000;
        public const uint ModeTypeReg = 0x8000;
        public const uint ModePermMask = 0x0FFF;
        public const uint ModeDirDefault = 0x1ED; // 0755

        public static ushort ReadU16(byte[] B, long O) =>
            (ushort)(B[O] | (B[O + 1] << 8));

        public static uint ReadU32(byte[] B, long O) =>
            (uint)(B[O] | (B[O + 1] << 8) | (B[O + 2] << 16) | (B[O + 3] << 24));

        public static int ReadI32(byte[] B, long O) => (int)ReadU32(B, O);

        public static void WriteU16(byte[] B, long O, ushort V)
        {
            B[O] = (byte)V;
            B[O + 1] = (byte)(V >> 8);
        }

        public static void WriteU32(byte[] B, long O, uint V)
        {
            B[O] = (byte)V;
            B[O + 1] = (byte)(V >> 8);
            B[O + 2] = (byte)(V >> 16);
            B[O + 3] = (byte)(V >> 24);
        }

        public static int InodeOffset(int Count, int Ino) =>
            SuperblockSize + (Ino - RootIno) * InodeSize;

        public static int InodeBlocks(int InodeCount) =>
            (InodeCount * InodeSize + BlockSize - 1) / BlockSize;

        public static int RootDirBlocks(int InodeCount) =>
            (InodeCount * DirEntrySize + BlockSize - 1) / BlockSize;

        public static DateTime FromUnix(uint Seconds)
        {
            try
            {
                return DateTimeOffset.FromUnixTimeSeconds((long)Seconds).UtcDateTime;
            }
            catch
            {
                return DateTime.MinValue;
            }
        }

        public static uint ToUnix(DateTime Time)
        {
            if (Time == DateTime.MinValue)
                return 0;
            DateTime U = Time.Kind == DateTimeKind.Local ? Time.ToUniversalTime() : Time;
            long S = new DateTimeOffset(DateTime.SpecifyKind(U, DateTimeKind.Utc)).ToUnixTimeSeconds();
            if (S < 0)
                return 0;
            if (S > UInt32.MaxValue)
                return UInt32.MaxValue;
            return (uint)S;
        }

        public static string DecodeLabel(byte[] Bytes, int Offset)
        {
            int N = 0;
            while (N < 6 && Bytes[Offset + N] != 0 && Bytes[Offset + N] != 0x20)
                N++;
            // Labels are stored as raw bytes; UTF-8 is standard for our writer,
            // fall back to Latin-1 for old vendor labels.
            try
            {
                var Strict = new UTF8Encoding(false, true);
                return Strict.GetString(Bytes, Offset, N);
            }
            catch
            {
                return Encoding.Latin1.GetString(Bytes, Offset, N);
            }
        }
    }

    internal sealed class ScoBfsSuperblock
    {
        public uint Magic;
        public uint Start;
        public uint End;
        public int From;
        public int To;
        public int BackupFrom;
        public int BackupTo;
        public string FsName;
        public string Volume;

        public static ScoBfsSuperblock Parse(byte[] Data)
        {
            if (Data == null || Data.Length < ScoBfsFormat.SuperblockSize)
                throw new InvalidOperationException("SCO BFS: image is too small");
            var S = new ScoBfsSuperblock
            {
                Magic = ScoBfsFormat.ReadU32(Data, 0),
                Start = ScoBfsFormat.ReadU32(Data, 4),
                End = ScoBfsFormat.ReadU32(Data, 8),
                From = ScoBfsFormat.ReadI32(Data, 12),
                To = ScoBfsFormat.ReadI32(Data, 16),
                BackupFrom = ScoBfsFormat.ReadI32(Data, 20),
                BackupTo = ScoBfsFormat.ReadI32(Data, 24),
                FsName = ScoBfsFormat.DecodeLabel(Data, 28),
                Volume = ScoBfsFormat.DecodeLabel(Data, 34)
            };
            return S;
        }
    }

    internal sealed class ScoBfsInode
    {
        public ushort Ino;
        public uint SBlock;
        public uint EBlock;
        public uint EOffset;
        public uint VType;
        public uint Mode;
        public uint Uid;
        public uint Gid;
        public uint NLink;
        public uint ATime;
        public uint MTime;
        public uint CTime;

        public static ScoBfsInode Parse(byte[] Data, int Count, int Ino)
        {
            long O = ScoBfsFormat.InodeOffset(Count, Ino);
            if (O < 0 || O + ScoBfsFormat.InodeSize > Data.Length)
                throw new InvalidOperationException("SCO BFS: inode is out of range");
            return new ScoBfsInode
            {
                Ino = ScoBfsFormat.ReadU16(Data, O),
                SBlock = ScoBfsFormat.ReadU32(Data, O + 4),
                EBlock = ScoBfsFormat.ReadU32(Data, O + 8),
                EOffset = ScoBfsFormat.ReadU32(Data, O + 12),
                VType = ScoBfsFormat.ReadU32(Data, O + 16),
                Mode = ScoBfsFormat.ReadU32(Data, O + 20),
                Uid = ScoBfsFormat.ReadU32(Data, O + 24),
                Gid = ScoBfsFormat.ReadU32(Data, O + 28),
                NLink = ScoBfsFormat.ReadU32(Data, O + 32),
                ATime = ScoBfsFormat.ReadU32(Data, O + 36),
                MTime = ScoBfsFormat.ReadU32(Data, O + 40),
                CTime = ScoBfsFormat.ReadU32(Data, O + 44)
            };
        }

        public static void Write(byte[] Data, int Count, int Ino, ScoBfsInode I)
        {
            long O = ScoBfsFormat.InodeOffset(Count, Ino);
            Array.Clear(Data, (int)O, ScoBfsFormat.InodeSize);
            ScoBfsFormat.WriteU16(Data, O, (ushort)Ino);
            ScoBfsFormat.WriteU32(Data, O + 4, I.SBlock);
            ScoBfsFormat.WriteU32(Data, O + 8, I.EBlock);
            ScoBfsFormat.WriteU32(Data, O + 12, I.EOffset);
            ScoBfsFormat.WriteU32(Data, O + 16, I.VType);
            ScoBfsFormat.WriteU32(Data, O + 20, I.Mode);
            ScoBfsFormat.WriteU32(Data, O + 24, I.Uid);
            ScoBfsFormat.WriteU32(Data, O + 28, I.Gid);
            ScoBfsFormat.WriteU32(Data, O + 32, I.NLink);
            ScoBfsFormat.WriteU32(Data, O + 36, I.ATime);
            ScoBfsFormat.WriteU32(Data, O + 40, I.MTime);
            ScoBfsFormat.WriteU32(Data, O + 44, I.CTime);
            // bytes 46..63 (pad2[16], plus unused high byte of pad) stay zero
        }

        public long FileSize()
        {
            if (SBlock == 0)
                return 0;
            long First = (long)SBlock * ScoBfsFormat.BlockSize;
            if (EOffset == ScoBfsFormat.EmptyEOffset || EOffset < First)
                return 0;
            return (long)EOffset - First + 1;
        }
    }
}
