using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// On-disk constants and encoders for Plan 9 Fossil (the Venti-style
    /// copy-on-write file system used on Plan 9 terminals from the fourth
    /// edition onward). All multi-byte fields are big-endian.
    /// </summary>
    public static class FossilFormat
    {
        public const int HeaderOffset = 128 * 1024;
        public const int HeaderSize = 512;
        public const uint HeaderMagic = 0x3776ae89;
        public const ushort HeaderVersion = 1;

        public const int SuperSize = 512;
        public const uint SuperMagic = 0x2340a3b1;
        public const ushort SuperVersion = 1;

        public const int LabelSize = 14;
        public const int BtData = 0;
        public const int BtDir = 8;
        public const int BtMax = 16;
        public const int BtLevelMask = 7;

        public const uint RootTag = 1;
        public const uint UserTag = 32;
        public const uint NilBlock = 0xFFFFFFFFu;

        public const int EntrySize = 40;
        public const int ScoreSize = 20;
        public const int MetaHeaderSize = 12;
        public const int MetaIndexSize = 4;
        public const int MetaMagic = 0x5656fc7a;
        public const int DirMagic = 0x1c4d9072;

        public const byte BsFree = 0;
        public const byte BsBad = 0xFF;
        public const byte BsAlloc = 1 << 0;
        public const byte BsCopied = 1 << 1;
        public const byte BsVenti = 1 << 2;
        public const byte BsClosed = 1 << 3;
        public const byte BsMask = BsAlloc | BsCopied | BsVenti | BsClosed;

        public const int EntryActive = 1 << 0;
        public const int EntryDir = 1 << 1;
        public const int EntryDepthShift = 2;
        public const int EntryDepthMask = 7 << 2;
        public const int EntryLocal = 1 << 5;

        public const int MinBlockSize = 512;
        public const int MaxBlockSize = 56 * 1024;
        public const int DefaultBlockSize = 8192;

        public const uint ModeDir = 1u << 15;
        public const uint ModeDirBits = 0x1FF;

        // Venti score of the empty block (SHA1 of zero bytes), used for
        // "no block" entries and pointer-block padding.
        public static readonly byte[] ZeroScore =
        {
            0xda, 0x39, 0xa3, 0xee, 0x5e, 0x6b, 0x4b, 0x0d, 0x32, 0x55,
            0xbf, 0xef, 0x95, 0x60, 0x18, 0x90, 0xaf, 0xd8, 0x07, 0x09
        };

        public static ushort ReadU16(byte[] Data, int Offset) =>
            BinaryPrimitives.ReadUInt16BigEndian(Data.AsSpan(Offset, 2));

        public static uint ReadU32(byte[] Data, int Offset) =>
            BinaryPrimitives.ReadUInt32BigEndian(Data.AsSpan(Offset, 4));

        public static ulong ReadU64(byte[] Data, int Offset) =>
            BinaryPrimitives.ReadUInt64BigEndian(Data.AsSpan(Offset, 8));

        public static ulong ReadU48(byte[] Data, int Offset)
        {
            ulong Value = ReadU16(Data, Offset);
            return (Value << 32) | ReadU32(Data, Offset + 2);
        }

        public static void WriteU16(byte[] Data, int Offset, ushort Value) =>
            BinaryPrimitives.WriteUInt16BigEndian(Data.AsSpan(Offset, 2), Value);

        public static void WriteU32(byte[] Data, int Offset, uint Value) =>
            BinaryPrimitives.WriteUInt32BigEndian(Data.AsSpan(Offset, 4), Value);

        public static void WriteU64(byte[] Data, int Offset, ulong Value) =>
            BinaryPrimitives.WriteUInt64BigEndian(Data.AsSpan(Offset, 8), Value);

        public static void WriteU48(byte[] Data, int Offset, ulong Value)
        {
            WriteU16(Data, Offset, (ushort)(Value >> 32));
            WriteU32(Data, Offset + 2, (uint)Value);
        }

        public static void LocalToScore(byte[] Score, uint Addr)
        {
            Array.Clear(Score, 0, ScoreSize);
            WriteU32(Score, ScoreSize - 4, Addr);
        }

        public static bool TryGlobalToLocal(byte[] Score, out uint Addr)
        {
            Addr = NilBlock;
            if ((Score == null) || (Score.Length < ScoreSize))
                return false;
            for (int I = 0; I < ScoreSize - 4; I++)
                if (Score[I] != 0)
                    return false; // global Venti score, not a local block address
            Addr = ReadU32(Score, ScoreSize - 4);
            return true;
        }

        public static bool TryReadHeader(byte[] Data, out FossilHeader Header)
        {
            Header = null;
            if ((Data == null) || (Data.LongLength < HeaderOffset + HeaderSize))
                return false;
            if (ReadU32(Data, HeaderOffset) != HeaderMagic)
                return false;
            ushort Version = ReadU16(Data, HeaderOffset + 4);
            if (Version != HeaderVersion)
                return false;
            int BlockSize = ReadU16(Data, HeaderOffset + 6);
            if ((BlockSize < MinBlockSize) || (BlockSize > MaxBlockSize) ||
                ((BlockSize & 511) != 0))
                return false;
            uint Super = ReadU32(Data, HeaderOffset + 8);
            uint Label = ReadU32(Data, HeaderOffset + 12);
            uint DataStart = ReadU32(Data, HeaderOffset + 16);
            uint End = ReadU32(Data, HeaderOffset + 20);
            if ((Data.LongLength % BlockSize) != 0)
                return false;
            long TotalBlocks = Data.LongLength / BlockSize;
            if ((Super < 1) || (Label <= Super) || (DataStart <= Label) ||
                (End <= DataStart) || (End > TotalBlocks))
                return false;
            if ((long)Super * BlockSize < HeaderOffset + HeaderSize)
                return false;
            Header = new FossilHeader
            {
                BlockSize = BlockSize,
                Super = Super,
                Label = Label,
                Data = DataStart,
                End = End
            };
            return true;
        }

        public static bool TryReadLabel(byte[] LabelBlock, int Slot, out FossilLabel Label)
        {
            Label = default;
            int Off = Slot * LabelSize;
            if ((Slot < 0) || (Off + LabelSize > LabelBlock.Length))
                return false;
            byte State = LabelBlock[Off];
            byte Type = LabelBlock[Off + 1];
            uint Epoch = ReadU32(LabelBlock, Off + 2);
            uint EpochClose = ReadU32(LabelBlock, Off + 6);
            uint Tag = ReadU32(LabelBlock, Off + 10);
            if (Type > BtMax)
                return false;
            if ((State != BsBad) && (State != BsFree))
            {
                if (((State & BsAlloc) == 0) || ((State & ~BsMask) != 0))
                    return false;
                if ((State & BsClosed) != 0)
                {
                    if (EpochClose == NilBlock)
                        return false;
                }
                else if (EpochClose != NilBlock)
                {
                    return false;
                }
            }
            Label = new FossilLabel
            {
                State = State, Type = Type, Epoch = Epoch,
                EpochClose = EpochClose, Tag = Tag
            };
            return true;
        }

        public static void WriteLabel(byte[] LabelBlock, int Slot, FossilLabel Label)
        {
            int Off = Slot * LabelSize;
            LabelBlock[Off] = Label.State;
            LabelBlock[Off + 1] = Label.Type;
            WriteU32(LabelBlock, Off + 2, Label.Epoch);
            WriteU32(LabelBlock, Off + 6, Label.EpochClose);
            WriteU32(LabelBlock, Off + 10, Label.Tag);
        }

        public static bool TryReadSuper(byte[] Block, out FossilSuper Super)
        {
            Super = null;
            if ((Block == null) || (Block.Length < SuperSize))
                return false;
            if (ReadU32(Block, 0) != SuperMagic)
                return false;
            ushort Version = ReadU16(Block, 4);
            if (Version != SuperVersion)
                return false;
            uint EpochLow = ReadU32(Block, 6);
            uint EpochHigh = ReadU32(Block, 10);
            ulong Qid = ReadU64(Block, 14);
            if ((EpochLow == 0) || (EpochLow > EpochHigh) || (Qid == 0))
                return false;
            var S = new FossilSuper
            {
                EpochLow = EpochLow,
                EpochHigh = EpochHigh,
                Qid = Qid,
                Active = ReadU32(Block, 22),
                Next = ReadU32(Block, 26),
                Current = ReadU32(Block, 30),
                Last = new byte[ScoreSize]
            };
            Array.Copy(Block, 34, S.Last, 0, ScoreSize);
            string Name = Encoding.UTF8.GetString(Block, 54, 128);
            int Nul = Name.IndexOf('\0');
            S.Label = (Nul >= 0) ? Name.Substring(0, Nul) : Name;
            Super = S;
            return true;
        }

        public static void WriteSuper(byte[] Block, FossilSuper Super)
        {
            Array.Clear(Block, 0, SuperSize);
            WriteU32(Block, 0, SuperMagic);
            WriteU16(Block, 4, SuperVersion);
            WriteU32(Block, 6, Super.EpochLow);
            WriteU32(Block, 10, Super.EpochHigh);
            WriteU64(Block, 14, Super.Qid);
            WriteU32(Block, 22, Super.Active);
            WriteU32(Block, 26, Super.Next);
            WriteU32(Block, 30, Super.Current);
            if (Super.Last != null)
                Array.Copy(Super.Last, 0, Block, 34,
                    Math.Min(Super.Last.Length, ScoreSize));
            else
                Array.Copy(ZeroScore, 0, Block, 34, ScoreSize);
            byte[] Name = Encoding.UTF8.GetBytes(Super.Label ?? "");
            Array.Copy(Name, 0, Block, 54, Math.Min(Name.Length, 127));
        }

        public static bool TryReadEntry(byte[] Block, int Index, out FossilEntry Entry)
        {
            Entry = null;
            int Off = Index * EntrySize;
            if ((Index < 0) || (Off + EntrySize > Block.Length))
                return false;
            var E = new FossilEntry
            {
                Gen = ReadU32(Block, Off),
                PSize = ReadU16(Block, Off + 4),
                DSize = ReadU16(Block, Off + 6),
                Flags = Block[Off + 8],
                Size = ReadU48(Block, Off + 14),
                Score = new byte[ScoreSize]
            };
            int DepthBits = (E.Flags & EntryDepthMask) >> EntryDepthShift;
            E.Depth = DepthBits;
            E.Flags = (byte)(E.Flags & ~EntryDepthMask);
            if ((E.Flags & EntryLocal) != 0)
            {
                E.Archive = Block[Off + 27];
                E.Snap = ReadU32(Block, Off + 28);
                E.Tag = ReadU32(Block, Off + 32);
                Array.Clear(E.Score, 0, ScoreSize);
                Array.Copy(Block, Off + 36, E.Score, ScoreSize - 4, 4);
            }
            else
            {
                Array.Copy(Block, Off + 20, E.Score, 0, ScoreSize);
            }
            Entry = E;
            return true;
        }

        public static void WriteEntry(byte[] Block, int Index, FossilEntry Entry)
        {
            int Off = Index * EntrySize;
            Array.Clear(Block, Off, EntrySize);
            WriteU32(Block, Off, Entry.Gen);
            WriteU16(Block, Off + 4, Entry.PSize);
            WriteU16(Block, Off + 6, Entry.DSize);
            int Flags = Entry.Flags &
                ~(EntryDepthMask | EntryActive | EntryDir | EntryLocal);
            Flags |= (Entry.Depth << EntryDepthShift) & EntryDepthMask;
            Flags |= Entry.Flags & (EntryActive | EntryDir | EntryLocal);
            Block[Off + 8] = (byte)Flags;
            WriteU48(Block, Off + 14, Entry.Size);
            if ((Entry.Flags & EntryLocal) != 0)
            {
                Block[Off + 27] = Entry.Archive;
                WriteU32(Block, Off + 28, Entry.Snap);
                WriteU32(Block, Off + 32, Entry.Tag);
                Array.Copy(Entry.Score, ScoreSize - 4, Block, Off + 36, 4);
            }
            else
            {
                Array.Copy(Entry.Score, 0, Block, Off + 20,
                    Math.Min(Entry.Score.Length, ScoreSize));
            }
        }

        public static int BaseType(FossilEntry Entry) =>
            ((Entry.Flags & EntryDir) != 0) ? BtDir : BtData;

        public static int EntryType(FossilEntry Entry) =>
            BaseType(Entry) | Entry.Depth;

        public static int SizeToDepth(ulong Size, int PSize, int DSize)
        {
            int PointsPerBlock = PSize / ScoreSize;
            if (PointsPerBlock < 1)
                return Int32.MaxValue;
            ulong Blocks = (Size + (ulong)DSize - 1) / (ulong)DSize;
            int Depth = 0;
            while (Blocks > 1)
            {
                Blocks = (Blocks + (ulong)PointsPerBlock - 1) /
                    (ulong)PointsPerBlock;
                Depth++;
            }
            return Depth;
        }

        public static int DirStreamSlots(ulong Size, int DSize)
        {
            int PerBlock = DSize / EntrySize;
            if (PerBlock < 1)
                return 0;
            ulong Slots = (Size / (ulong)DSize) * (ulong)PerBlock +
                ((Size % (ulong)DSize) / (ulong)EntrySize);
            if (Slots > Int32.MaxValue)
                return -1;
            return (int)Slots;
        }

        public static ulong DirStreamSize(int Slots, int DSize)
        {
            int PerBlock = DSize / EntrySize;
            return (ulong)(Slots / PerBlock) * (ulong)DSize +
                (ulong)(Slots % PerBlock) * (ulong)EntrySize;
        }

        public static bool IsZeroScore(byte[] Score)
        {
            if ((Score == null) || (Score.Length < ScoreSize))
                return false;
            for (int I = 0; I < ScoreSize; I++)
                if (Score[I] != ZeroScore[I])
                    return false;
            return true;
        }

        public static bool TryWriteString(byte[] Data, ref int Offset, string Value)
        {
            byte[] Bytes = Encoding.UTF8.GetBytes(Value ?? "");
            if (Bytes.Length > UInt16.MaxValue)
                return false;
            if (Offset + 2 + Bytes.Length > Data.Length)
                return false;
            WriteU16(Data, Offset, (ushort)Bytes.Length);
            Offset += 2;
            Array.Copy(Bytes, 0, Data, Offset, Bytes.Length);
            Offset += Bytes.Length;
            return true;
        }

        public static bool TryReadString(byte[] Data, ref int Offset, int End,
            out string Value)
        {
            Value = null;
            if (Offset + 2 > End)
                return false;
            int Len = ReadU16(Data, Offset);
            Offset += 2;
            if (Offset + Len > End)
                return false;
            Value = Encoding.UTF8.GetString(Data, Offset, Len);
            Offset += Len;
            return true;
        }

        public static int DirEntrySize(FossilDirEntry Entry)
        {
            int Sum = 58;
            Sum += Encoding.UTF8.GetByteCount(Entry.Elem ?? "");
            Sum += Encoding.UTF8.GetByteCount(Entry.Uid ?? "");
            Sum += Encoding.UTF8.GetByteCount(Entry.Gid ?? "");
            Sum += Encoding.UTF8.GetByteCount(Entry.Mid ?? "");
            return Sum;
        }

        public static bool TryPackDirEntry(FossilDirEntry Entry, byte[] Buffer,
            int Offset, out int Written)
        {
            Written = 0;
            int Start = Offset;
            int End = Buffer.Length;
            if (Offset + 6 > End)
                return false;
            WriteU32(Buffer, Offset, (uint)DirMagic);
            WriteU16(Buffer, Offset + 4, 9);
            Offset += 6;
            if (!TryWriteString(Buffer, ref Offset, Entry.Elem) ||
                Offset + 16 + 8 > End)
                return false;
            WriteU32(Buffer, Offset, Entry.Entry);
            WriteU32(Buffer, Offset + 4, Entry.Gen);
            WriteU32(Buffer, Offset + 8, Entry.MEntry);
            WriteU32(Buffer, Offset + 12, Entry.MGen);
            Offset += 16;
            WriteU64(Buffer, Offset, Entry.Qid);
            Offset += 8;
            if (!TryWriteString(Buffer, ref Offset, Entry.Uid) ||
                !TryWriteString(Buffer, ref Offset, Entry.Gid) ||
                !TryWriteString(Buffer, ref Offset, Entry.Mid) ||
                Offset + 20 > End)
                return false;
            WriteU32(Buffer, Offset, Entry.MTime);
            WriteU32(Buffer, Offset + 4, Entry.MCount);
            WriteU32(Buffer, Offset + 8, Entry.CTime);
            WriteU32(Buffer, Offset + 12, Entry.ATime);
            WriteU32(Buffer, Offset + 16, Entry.Mode);
            Offset += 20;
            Written = Offset - Start;
            return true;
        }

        public static bool TryUnpackDirEntry(byte[] Data, int Offset, int Length,
            out FossilDirEntry Entry)
        {
            Entry = null;
            int End = Offset + Length;
            if ((Offset < 0) || (Length < 0) || (End > Data.Length))
                return false;
            if ((Length < 6) || (ReadU32(Data, Offset) != (uint)DirMagic))
                return false;
            int Version = ReadU16(Data, Offset + 4);
            if ((Version < 7) || (Version > 9))
                return false;
            int P = Offset + 6;
            if (!TryReadString(Data, ref P, End, out string Elem))
                return false;
            if (P + 4 > End)
                return false;
            uint EntryIndex = ReadU32(Data, P);
            P += 4;
            uint Gen = 0, MEntry = EntryIndex + 1, MGen = 0;
            if (Version >= 9)
            {
                if (P + 12 > End)
                    return false;
                Gen = ReadU32(Data, P);
                MEntry = ReadU32(Data, P + 4);
                MGen = ReadU32(Data, P + 8);
                P += 12;
            }
            if (P + 8 > End)
                return false;
            ulong Qid = ReadU64(Data, P);
            P += 8;
            if (Version == 7)
            {
                if (P + ScoreSize > End)
                    return false;
                P += ScoreSize;
            }
            if (!TryReadString(Data, ref P, End, out string Uid) ||
                !TryReadString(Data, ref P, End, out string Gid) ||
                !TryReadString(Data, ref P, End, out string Mid))
                return false;
            if (P + 20 > End)
                return false;
            var D = new FossilDirEntry
            {
                Elem = Elem,
                Entry = EntryIndex,
                Gen = Gen,
                MEntry = MEntry,
                MGen = MGen,
                Qid = Qid,
                Uid = Uid,
                Gid = Gid,
                Mid = Mid,
                MTime = ReadU32(Data, P),
                MCount = ReadU32(Data, P + 4),
                CTime = ReadU32(Data, P + 8),
                ATime = ReadU32(Data, P + 12),
                Mode = ReadU32(Data, P + 16)
            };
            P += 20;
            while (P < End)
            {
                if (P + 3 > End)
                    return false;
                int OptType = Data[P];
                int OptLen = ReadU16(Data, P + 1);
                P += 3;
                if (P + OptLen > End)
                    return false;
                if ((OptType == 3) && (OptLen == 16))
                {
                    // DeQidSpace is accepted but not surfaced by NyaFs.
                }
                P += OptLen;
            }
            if (P != End)
                return false;
            Entry = D;
            return true;
        }

        public static int CompareBytes(byte[] A, byte[] B)
        {
            int N = Math.Min(A.Length, B.Length);
            for (int I = 0; I < N; I++)
            {
                if (A[I] < B[I])
                    return -1;
                if (A[I] > B[I])
                    return 1;
            }
            return A.Length.CompareTo(B.Length);
        }

        public static DateTime FromUnix(uint Seconds)
        {
            try
            {
                return DateTimeOffset.FromUnixTimeSeconds(Seconds).UtcDateTime;
            }
            catch (ArgumentOutOfRangeException)
            {
                return DateTime.MinValue;
            }
        }

        public static uint ToUnix(DateTime Time)
        {
            if (Time == DateTime.MinValue)
                return 0;
            DateTime Utc = (Time.Kind == DateTimeKind.Utc) ?
                Time : Time.ToUniversalTime();
            long Sec = new DateTimeOffset(Utc).ToUnixTimeSeconds();
            if (Sec < 0)
                return 0;
            if (Sec > UInt32.MaxValue)
                return UInt32.MaxValue;
            return (uint)Sec;
        }
    }

    public sealed class FossilHeader
    {
        public int BlockSize;
        public uint Super;
        public uint Label;
        public uint Data;
        public uint End;
        public long DataBlocks => (long)End - Data;
    }

    public struct FossilLabel
    {
        public byte State;
        public byte Type;
        public uint Epoch;
        public uint EpochClose;
        public uint Tag;
    }

    public sealed class FossilSuper
    {
        public uint EpochLow;
        public uint EpochHigh;
        public ulong Qid;
        public uint Active;
        public uint Next;
        public uint Current;
        public byte[] Last;
        public string Label = "";
    }

    public sealed class FossilEntry
    {
        public uint Gen;
        public ushort PSize;
        public ushort DSize;
        public byte Flags;
        public int Depth;
        public ulong Size;
        public byte[] Score = new byte[FossilFormat.ScoreSize];
        public uint Tag;
        public uint Snap;
        public byte Archive;
        public bool IsActive => (Flags & FossilFormat.EntryActive) != 0;
        public bool IsDir => (Flags & FossilFormat.EntryDir) != 0;
        public bool IsLocal => (Flags & FossilFormat.EntryLocal) != 0;
    }

    public sealed class FossilDirEntry
    {
        public string Elem = "";
        public uint Entry;
        public uint Gen;
        public uint MEntry;
        public uint MGen;
        public ulong Qid;
        public string Uid = "";
        public string Gid = "";
        public string Mid = "";
        public uint MTime;
        public uint MCount;
        public uint CTime;
        public uint ATime;
        public uint Mode;
    }
}
