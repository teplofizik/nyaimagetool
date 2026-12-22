using System;
using System.Buffers.Binary;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Constants and on-disk structures for DragonFly BSD HAMMER (HAMMER1).
    /// </summary>
    internal static class Hammer1Format
    {
        public const ulong VolumeSignature = 0xC8414D4DC5523031UL;
        public const int BufSize = 16384;
        public const int BigBlockSize = 8 * 1024 * 1024;
        public const int UndoAlign = 512;
        public const int VolumeHeaderSize = 1928;
        public const int InodeDataSize = 128;
        public const int PseudoFsDataSize = 292;
        public const int BtreeNodeSize = 4096;
        public const int BtreeLeafElms = 63;
        public const int BtreeIntElms = 62;
        public const int MinVolumeSize = 64 * 1024 * 1024;
        public const long MaxVolumeSize = 512L * 1024 * 1024;

        public const long HeaderJunkSize = 0x40000;
        public const long BootBeg = 0x40000;
        public const long MemBeg = 0x48000;
        public const long BufBeg = 0x88000;

        public const int ZoneRawVolume = 1;
        public const int ZoneRawBuffer = 2;
        public const int ZoneUndo = 3;
        public const int ZoneFreemap = 4;
        public const int ZoneBtree = 8;
        public const int ZoneMeta = 9;
        public const int ZoneLargeData = 10;
        public const int ZoneSmallData = 11;
        public const int ZoneUnavail = 15;

        public const ushort RectypeInode = 0x0001;
        public const ushort RectypeData = 0x0010;
        public const ushort RectypeDirentry = 0x0011;
        public const ushort RectypeFix = 0x0014;
        public const ushort RectypePfs = 0x0015;

        public const uint FixKeySymlink = 1;

        public const byte ObjDirectory = 1;
        public const byte ObjRegFile = 2;
        public const byte ObjFifo = 4;
        public const byte ObjCharDev = 5;
        public const byte ObjBlockDev = 6;
        public const byte ObjSoftLink = 7;
        public const byte ObjSocket = 9;

        public const uint LocInode = 0x0001;
        public const uint LocMisc = 0x0002;
        public const uint LocPfsMask = 0xFFFF0000;

        public const byte BtreeTypeInternal = (byte)'I';
        public const byte BtreeTypeLeaf = (byte)'L';
        public const byte BtreeTypeRecord = (byte)'R';
        public const byte BtreeTypeDeleted = (byte)'D';

        public const byte CapDirLocalIno = 0x04;
        public const byte CapDirHashAlg1 = 0x01;
        public const byte CapDirDefault = CapDirLocalIno | CapDirHashAlg1;

        public const ushort FifoHeadSignature = 0xC84E;
        public const ushort FifoTailSignature = 0xC74F;
        public const ushort FifoTypeDummy = 0x0041;

        public static readonly byte[] FsTypeUuid =
        {
            0xac, 0x63, 0xdc, 0x61, 0x38, 0x6e, 0xdc, 0x11,
            0x85, 0x13, 0x01, 0x30, 0x1b, 0xb8, 0xa9, 0xf5
        };

        public static readonly byte[] DefaultFsId =
        {
            0x71, 0x62, 0x53, 0x84, 0x95, 0xa6, 0xb7, 0xc8,
            0xd9, 0xea, 0xfb, 0x0c, 0x1d, 0x2e, 0x3f, 0x40
        };

        public static ushort ReadU16(byte[] D, int O) => BinaryPrimitives.ReadUInt16LittleEndian(D.AsSpan(O));
        public static uint ReadU32(byte[] D, int O) => BinaryPrimitives.ReadUInt32LittleEndian(D.AsSpan(O));
        public static int ReadI32(byte[] D, int O) => BinaryPrimitives.ReadInt32LittleEndian(D.AsSpan(O));
        public static ulong ReadU64(byte[] D, int O) => BinaryPrimitives.ReadUInt64LittleEndian(D.AsSpan(O));
        public static long ReadI64(byte[] D, int O) => BinaryPrimitives.ReadInt64LittleEndian(D.AsSpan(O));
        public static void WriteU16(byte[] D, int O, uint V) => BinaryPrimitives.WriteUInt16LittleEndian(D.AsSpan(O), (ushort)V);
        public static void WriteU32(byte[] D, int O, uint V) => BinaryPrimitives.WriteUInt32LittleEndian(D.AsSpan(O), V);
        public static void WriteI32(byte[] D, int O, int V) => BinaryPrimitives.WriteInt32LittleEndian(D.AsSpan(O), V);
        public static void WriteU64(byte[] D, int O, ulong V) => BinaryPrimitives.WriteUInt64LittleEndian(D.AsSpan(O), V);
        public static void WriteI64(byte[] D, int O, long V) => BinaryPrimitives.WriteInt64LittleEndian(D.AsSpan(O), V);

        // ---- CRC32 (zlib, used by HAMMER versions <= 6) ----

        private static readonly uint[] Crc32Table = BuildCrc32Table();

        private static uint[] BuildCrc32Table()
        {
            var T = new uint[256];
            for (uint I = 0; I < 256; I++)
            {
                uint C = I;
                for (int J = 0; J < 8; J++)
                    C = ((C & 1) != 0) ? (0xEDB88320U ^ (C >> 1)) : (C >> 1);
                T[I] = C;
            }
            return T;
        }

        public static uint Crc32(byte[] Data, int Offset, int Count)
        {
            uint C = 0xFFFFFFFFU;
            int End = Offset + Count;
            for (int I = Offset; I < End; I++)
                C = Crc32Table[(C ^ Data[I]) & 0xFF] ^ (C >> 8);
            return C ^ 0xFFFFFFFFU;
        }

        public static uint Crc32(byte[] Data) => Crc32(Data, 0, Data.Length);

        public static uint DataCrc(uint Version, byte[] Data, int Offset, int Count) =>
            Version >= 7 ? Hammer2Format.Crc32c(Data, Offset, Count) : Crc32(Data, Offset, Count);

        public static uint BlockMapCrc(uint Version, byte[] Data, int Offset) =>
            DataCrc(Version, Data, Offset, 36);

        public static uint Layer1Crc(uint Version, byte[] Data, int Offset) =>
            DataCrc(Version, Data, Offset, 28);

        public static uint Layer2Crc(uint Version, byte[] Data, int Offset) =>
            DataCrc(Version, Data, Offset, 12);

        public static uint BtreeCrc(uint Version, byte[] Node, int Offset = 0) =>
            DataCrc(Version, Node, Offset + 4, Hammer1Format.BtreeNodeSize - 4);

        public static uint InodeCrc(uint Version, byte[] Inode, int Offset = 0) =>
            DataCrc(Version, Inode, Offset, 112);

        public static uint FifoHeadCrc(uint Version, byte[] Data, int Offset, int Bytes) =>
            DataCrc(Version, Data, Offset, 12) ^ DataCrc(Version, Data, Offset + 16, Bytes - 16);

        public static uint CutCrc(uint Version, byte[] Data, int Offset, int Count) =>
            DataCrc(Version, Data, Offset, Count);

        public static string TrimNul(byte[] Data, int Offset, int Max)
        {
            int N = 0;
            while ((N < Max) && (Data[Offset + N] != 0))
                N++;
            return Encoding.UTF8.GetString(Data, Offset, N);
        }

        public static void WriteFixedString(byte[] Dst, int Off, int Max, string Text)
        {
            Array.Clear(Dst, Off, Max);
            byte[] B = Encoding.UTF8.GetBytes(Text ?? "");
            int N = Math.Min(B.Length, Max - 1);
            Buffer.BlockCopy(B, 0, Dst, Off, N);
        }

        public static uint GetUuidUid(byte[] Uuid, int Offset) =>
            (Uuid[Offset + 12]) | ((uint)Uuid[Offset + 13] << 8) |
            ((uint)Uuid[Offset + 14] << 16) | ((uint)Uuid[Offset + 15] << 24);

        public static void SetUuidUid(byte[] Uuid, int Offset, uint Value)
        {
            Array.Clear(Uuid, Offset, 16);
            Uuid[Offset + 12] = (byte)(Value & 0xFF);
            Uuid[Offset + 13] = (byte)((Value >> 8) & 0xFF);
            Uuid[Offset + 14] = (byte)((Value >> 16) & 0xFF);
            Uuid[Offset + 15] = (byte)((Value >> 24) & 0xFF);
        }

        public static ulong NameKey1(string Name) => NameKey1(Encoding.UTF8.GetBytes(Name));

        public static ulong NameKey1(byte[] Name)
        {
            ulong Key = ((ulong)(Crc32(Name, 0, Name.Length) & 0x7FFFFFFFU)) << 32;
            if (Key == 0)
                Key |= 0x100000000UL;
            return Key;
        }

        public static ulong EncodeZone(int Zone, int VolNo, ulong Offset) =>
            ((ulong)Zone << 60) | (((ulong)(VolNo & 0xFF)) << 52) | (Offset & 0x000FFFFFFFFFFFFFUL);

        public static int DecodeZone(ulong Offset) => (int)(Offset >> 60);

        public static long ShortOffset(ulong Offset) => (long)(Offset & 0x000FFFFFFFFFFFFFUL);

        public static long PhysicalFromZone2(Hammer1VolumeHeader Vol, ulong Offset) =>
            Vol.BufBeg + (long)(Offset & 0x000FFFFFFFFFFFFFUL);

        public static ulong ZoneAllocOffset(int Zone) => ((ulong)Zone << 60) | 0x0FFFFFFFFFFFFFFFUL;

        public static ulong ToMicros(DateTime Time)
        {
            if (Time == DateTime.MinValue)
                return 0;
            DateTime Utc = (Time.Kind == DateTimeKind.Utc) ? Time : Time.ToUniversalTime();
            long Sec = new DateTimeOffset(Utc).ToUnixTimeSeconds();
            if (Sec < 0)
                return 0;
            return (ulong)(Sec * 1000000L + (Utc.Ticks % TimeSpan.TicksPerSecond) / 10L);
        }

        public static DateTime FromMicros(ulong Value)
        {
            if (Value == 0)
                return DateTime.MinValue;
            long Micro = (long)Math.Min(Value, (ulong)long.MaxValue);
            long Sec = Micro / 1000000L;
            long Rem = Micro % 1000000L;
            try
            {
                if (Sec > 253402300799L)
                    return DateTime.MaxValue;
                return DateTimeOffset.FromUnixTimeSeconds(Sec).UtcDateTime.AddTicks(Rem * 10L);
            }
            catch
            {
                return DateTime.MinValue;
            }
        }
    }

    internal sealed class Hammer1BlockMap
    {
        public ulong PhysOffset;
        public ulong FirstOffset;
        public ulong NextOffset;
        public ulong AllocOffset;
        public uint Reserved01;
        public uint EntryCrc;

        public static Hammer1BlockMap Parse(byte[] D, int O)
        {
            return new Hammer1BlockMap
            {
                PhysOffset = Hammer1Format.ReadU64(D, O),
                FirstOffset = Hammer1Format.ReadU64(D, O + 8),
                NextOffset = Hammer1Format.ReadU64(D, O + 16),
                AllocOffset = Hammer1Format.ReadU64(D, O + 24),
                Reserved01 = Hammer1Format.ReadU32(D, O + 32),
                EntryCrc = Hammer1Format.ReadU32(D, O + 36)
            };
        }

        public void Write(byte[] D, int O, uint Version)
        {
            Hammer1Format.WriteU64(D, O, PhysOffset);
            Hammer1Format.WriteU64(D, O + 8, FirstOffset);
            Hammer1Format.WriteU64(D, O + 16, NextOffset);
            Hammer1Format.WriteU64(D, O + 24, AllocOffset);
            Hammer1Format.WriteU32(D, O + 32, Reserved01);
            EntryCrc = Hammer1Format.BlockMapCrc(Version, D, O);
            Hammer1Format.WriteU32(D, O + 36, EntryCrc);
        }

        public bool IsValidCrc(uint Version, byte[] D, int O)
        {
            return EntryCrc == Hammer1Format.BlockMapCrc(Version, D, O);
        }
    }

    internal sealed class Hammer1VolumeHeader
    {
        public byte[] Raw = new byte[Hammer1Format.BufSize];
        public ulong Signature;
        public long BotBeg, MemBeg, BufBeg, BufEnd;
        public byte[] FsId = new byte[16];
        public byte[] FsType = new byte[16];
        public string Label = "";
        public int VolNo, VolCount;
        public uint Version, Flags, RootVol;
        public long StatBigBlocks, StatFreeBigBlocks, StatInodes;
        public ulong BtreeRoot, NextTid;
        public Hammer1BlockMap[] BlockMaps = new Hammer1BlockMap[16];
        public ulong[] UndoArray = new ulong[128];

        public static Hammer1VolumeHeader Parse(byte[] Raw)
        {
            if (Raw == null || Raw.Length < Hammer1Format.VolumeHeaderSize)
                return null;
            var V = new Hammer1VolumeHeader();
            V.Raw = Raw;
            V.Signature = Hammer1Format.ReadU64(Raw, 0);
            if (V.Signature != Hammer1Format.VolumeSignature)
                return null;
            V.BotBeg = Hammer1Format.ReadI64(Raw, 8);
            V.MemBeg = Hammer1Format.ReadI64(Raw, 16);
            V.BufBeg = Hammer1Format.ReadI64(Raw, 24);
            V.BufEnd = Hammer1Format.ReadI64(Raw, 32);
            Buffer.BlockCopy(Raw, 48, V.FsId, 0, 16);
            Buffer.BlockCopy(Raw, 64, V.FsType, 0, 16);
            V.Label = Hammer1Format.TrimNul(Raw, 80, 64);
            V.VolNo = Hammer1Format.ReadI32(Raw, 144);
            V.VolCount = Hammer1Format.ReadI32(Raw, 148);
            V.Version = Hammer1Format.ReadU32(Raw, 152);
            V.Flags = Hammer1Format.ReadU32(Raw, 160);
            V.RootVol = Hammer1Format.ReadU32(Raw, 164);
            V.StatBigBlocks = Hammer1Format.ReadI64(Raw, 200);
            V.StatFreeBigBlocks = Hammer1Format.ReadI64(Raw, 208);
            V.StatInodes = Hammer1Format.ReadI64(Raw, 224);
            V.BtreeRoot = Hammer1Format.ReadU64(Raw, 240);
            V.NextTid = Hammer1Format.ReadU64(Raw, 248);
            for (int I = 0; I < 16; I++)
                V.BlockMaps[I] = Hammer1BlockMap.Parse(Raw, 264 + I * 40);
            for (int I = 0; I < 128; I++)
                V.UndoArray[I] = Hammer1Format.ReadU64(Raw, 904 + I * 8);
            return V;
        }

        public bool IsValidCrc()
        {
            uint Stored = Hammer1Format.ReadU32(Raw, 156);
            uint Calc = Hammer1Format.DataCrc(Version, Raw, 0, 156) ^
                        Hammer1Format.DataCrc(Version, Raw, 160, Hammer1Format.VolumeHeaderSize - 160);
            return (Stored == 0) || (Stored == Calc);
        }

        public bool FsTypeMatches()
        {
            if (FsType == null || FsType.Length < 16)
                return false;
            for (int I = 0; I < 16; I++)
                if (FsType[I] != Hammer1Format.FsTypeUuid[I])
                    return false;
            return true;
        }

        public byte[] Serialize()
        {
            var D = new byte[Hammer1Format.BufSize];
            Hammer1Format.WriteU64(D, 0, Hammer1Format.VolumeSignature);
            Hammer1Format.WriteI64(D, 8, BotBeg);
            Hammer1Format.WriteI64(D, 16, MemBeg);
            Hammer1Format.WriteI64(D, 24, BufBeg);
            Hammer1Format.WriteI64(D, 32, BufEnd);
            Buffer.BlockCopy(FsId, 0, D, 48, 16);
            Buffer.BlockCopy(FsType, 0, D, 64, 16);
            Hammer1Format.WriteFixedString(D, 80, 64, Label);
            Hammer1Format.WriteI32(D, 144, VolNo);
            Hammer1Format.WriteI32(D, 148, VolCount);
            Hammer1Format.WriteU32(D, 152, Version);
            Hammer1Format.WriteU32(D, 160, Flags);
            Hammer1Format.WriteU32(D, 164, RootVol);
            Hammer1Format.WriteI64(D, 200, StatBigBlocks);
            Hammer1Format.WriteI64(D, 208, StatFreeBigBlocks);
            Hammer1Format.WriteI64(D, 224, StatInodes);
            Hammer1Format.WriteU64(D, 240, BtreeRoot);
            Hammer1Format.WriteU64(D, 248, NextTid);
            for (int I = 0; I < 16; I++)
                BlockMaps[I].Write(D, 264 + I * 40, Version);
            for (int I = 0; I < 128; I++)
                Hammer1Format.WriteU64(D, 904 + I * 8, UndoArray[I]);
            uint Crc = Hammer1Format.DataCrc(Version, D, 0, 156) ^
                       Hammer1Format.DataCrc(Version, D, 160, Hammer1Format.VolumeHeaderSize - 160);
            Hammer1Format.WriteU32(D, 156, Crc);
            return D;
        }
    }

    internal sealed class Hammer1BaseElm
    {
        public long ObjId;
        public long Key;
        public ulong CreateTid;
        public ulong DeleteTid;
        public ushort RecType;
        public byte ObjType;
        public byte BType;
        public uint Localization;

        public static Hammer1BaseElm Parse(byte[] D, int O)
        {
            return new Hammer1BaseElm
            {
                ObjId = Hammer1Format.ReadI64(D, O),
                Key = Hammer1Format.ReadI64(D, O + 8),
                CreateTid = Hammer1Format.ReadU64(D, O + 16),
                DeleteTid = Hammer1Format.ReadU64(D, O + 24),
                RecType = Hammer1Format.ReadU16(D, O + 32),
                ObjType = D[O + 34],
                BType = D[O + 35],
                Localization = Hammer1Format.ReadU32(D, O + 36)
            };
        }

        public void Write(byte[] D, int O)
        {
            Hammer1Format.WriteI64(D, O, ObjId);
            Hammer1Format.WriteI64(D, O + 8, Key);
            Hammer1Format.WriteU64(D, O + 16, CreateTid);
            Hammer1Format.WriteU64(D, O + 24, DeleteTid);
            Hammer1Format.WriteU16(D, O + 32, RecType);
            D[O + 34] = ObjType;
            D[O + 35] = BType;
            Hammer1Format.WriteU32(D, O + 36, Localization);
        }

        public Hammer1BaseElm Clone() => new Hammer1BaseElm
        {
            ObjId = ObjId,
            Key = Key,
            CreateTid = CreateTid,
            DeleteTid = DeleteTid,
            RecType = RecType,
            ObjType = ObjType,
            BType = BType,
            Localization = Localization
        };

        public int CompareTo(Hammer1BaseElm B)
        {
            if (Localization < B.Localization) return -5;
            if (Localization > B.Localization) return 5;
            if (ObjId < B.ObjId) return -4;
            if (ObjId > B.ObjId) return 4;
            if (RecType < B.RecType) return -3;
            if (RecType > B.RecType) return 3;
            if (Key < B.Key) return -2;
            if (Key > B.Key) return 2;
            if (CreateTid == 0)
            {
                return B.CreateTid == 0 ? 0 : 1;
            }
            if (B.CreateTid == 0)
                return -1;
            if (CreateTid < B.CreateTid) return -1;
            if (CreateTid > B.CreateTid) return 1;
            return 0;
        }
    }

    internal sealed class Hammer1LeafElm
    {
        public Hammer1BaseElm Base = new Hammer1BaseElm();
        public uint CreateTs;
        public uint DeleteTs;
        public ulong DataOffset;
        public int DataLen;
        public uint DataCrc;

        public static Hammer1LeafElm Parse(byte[] D, int O)
        {
            return new Hammer1LeafElm
            {
                Base = Hammer1BaseElm.Parse(D, O),
                CreateTs = Hammer1Format.ReadU32(D, O + 40),
                DeleteTs = Hammer1Format.ReadU32(D, O + 44),
                DataOffset = Hammer1Format.ReadU64(D, O + 48),
                DataLen = Hammer1Format.ReadI32(D, O + 56),
                DataCrc = Hammer1Format.ReadU32(D, O + 60)
            };
        }

        public void Write(byte[] D, int O)
        {
            Base.Write(D, O);
            Hammer1Format.WriteU32(D, O + 40, CreateTs);
            Hammer1Format.WriteU32(D, O + 44, DeleteTs);
            Hammer1Format.WriteU64(D, O + 48, DataOffset);
            Hammer1Format.WriteI32(D, O + 56, DataLen);
            Hammer1Format.WriteU32(D, O + 60, DataCrc);
        }

        public Hammer1LeafElm Clone() => new Hammer1LeafElm
        {
            Base = Base.Clone(),
            CreateTs = CreateTs,
            DeleteTs = DeleteTs,
            DataOffset = DataOffset,
            DataLen = DataLen,
            DataCrc = DataCrc
        };
    }

    internal sealed class Hammer1InternalElm
    {
        public Hammer1BaseElm Base = new Hammer1BaseElm();
        public ulong MirrorTid;
        public ulong SubtreeOffset;
        public int Reserved01;
        public int Reserved02;

        public static Hammer1InternalElm Parse(byte[] D, int O)
        {
            return new Hammer1InternalElm
            {
                Base = Hammer1BaseElm.Parse(D, O),
                MirrorTid = Hammer1Format.ReadU64(D, O + 40),
                SubtreeOffset = Hammer1Format.ReadU64(D, O + 48),
                Reserved01 = Hammer1Format.ReadI32(D, O + 56),
                Reserved02 = Hammer1Format.ReadI32(D, O + 60)
            };
        }

        public void Write(byte[] D, int O)
        {
            Base.Write(D, O);
            Hammer1Format.WriteU64(D, O + 40, MirrorTid);
            Hammer1Format.WriteU64(D, O + 48, SubtreeOffset);
            Hammer1Format.WriteI32(D, O + 56, Reserved01);
            Hammer1Format.WriteI32(D, O + 60, Reserved02);
        }
    }

    internal sealed class Hammer1InodeData
    {
        public ushort Version = 1;
        public ushort Mode;
        public uint UFlags;
        public uint RMajor;
        public uint RMinor;
        public ulong CTime;
        public long ParentObjId;
        public byte[] Uid = new byte[16];
        public byte[] Gid = new byte[16];
        public byte ObjType;
        public byte CapFlags;
        public ulong NLinks;
        public ulong Size;
        public byte[] ExtSymlink = new byte[24];
        public ulong MTime;
        public ulong ATime;

        public static Hammer1InodeData Parse(byte[] D, int O)
        {
            var I = new Hammer1InodeData
            {
                Version = Hammer1Format.ReadU16(D, O),
                Mode = Hammer1Format.ReadU16(D, O + 2),
                UFlags = Hammer1Format.ReadU32(D, O + 4),
                RMajor = Hammer1Format.ReadU32(D, O + 8),
                RMinor = Hammer1Format.ReadU32(D, O + 12),
                CTime = Hammer1Format.ReadU64(D, O + 16),
                ParentObjId = Hammer1Format.ReadI64(D, O + 24),
                ObjType = D[O + 64],
                CapFlags = D[O + 65],
                NLinks = Hammer1Format.ReadU64(D, O + 72),
                Size = Hammer1Format.ReadU64(D, O + 80),
                MTime = Hammer1Format.ReadU64(D, O + 112),
                ATime = Hammer1Format.ReadU64(D, O + 120)
            };
            Buffer.BlockCopy(D, O + 32, I.Uid, 0, 16);
            Buffer.BlockCopy(D, O + 48, I.Gid, 0, 16);
            Buffer.BlockCopy(D, O + 88, I.ExtSymlink, 0, 24);
            return I;
        }

        public byte[] Serialize()
        {
            var D = new byte[Hammer1Format.InodeDataSize];
            Hammer1Format.WriteU16(D, 0, Version);
            Hammer1Format.WriteU16(D, 2, Mode);
            Hammer1Format.WriteU32(D, 4, UFlags);
            Hammer1Format.WriteU32(D, 8, RMajor);
            Hammer1Format.WriteU32(D, 12, RMinor);
            Hammer1Format.WriteU64(D, 16, CTime);
            Hammer1Format.WriteI64(D, 24, ParentObjId);
            Buffer.BlockCopy(Uid, 0, D, 32, 16);
            Buffer.BlockCopy(Gid, 0, D, 48, 16);
            D[64] = ObjType;
            D[65] = CapFlags;
            Hammer1Format.WriteU64(D, 72, NLinks);
            Hammer1Format.WriteU64(D, 80, Size);
            Buffer.BlockCopy(ExtSymlink, 0, D, 88, 24);
            Hammer1Format.WriteU64(D, 112, MTime);
            Hammer1Format.WriteU64(D, 120, ATime);
            return D;
        }

        public uint User => Hammer1Format.GetUuidUid(Uid, 0);
        public uint Group => Hammer1Format.GetUuidUid(Gid, 0);
    }

    internal sealed class Hammer1PfsData
    {
        public ulong SyncLowTid = 1;
        public ulong SyncBegTid;
        public ulong SyncEndTid;
        public byte[] SharedUuid = new byte[16];
        public byte[] UniqueUuid = new byte[16];
        public int MirrorFlags;
        public string Label = "";

        public byte[] Serialize()
        {
            var D = new byte[Hammer1Format.PseudoFsDataSize];
            Hammer1Format.WriteU64(D, 0, SyncLowTid);
            Hammer1Format.WriteU64(D, 8, SyncBegTid);
            Hammer1Format.WriteU64(D, 16, SyncEndTid);
            Buffer.BlockCopy(SharedUuid, 0, D, 40, 16);
            Buffer.BlockCopy(UniqueUuid, 0, D, 56, 16);
            Hammer1Format.WriteI32(D, 72, 0);
            Hammer1Format.WriteI32(D, 76, MirrorFlags);
            Hammer1Format.WriteFixedString(D, 80, 64, Label);
            return D;
        }

        public static Hammer1PfsData Parse(byte[] D, int O)
        {
            var P = new Hammer1PfsData
            {
                SyncLowTid = Hammer1Format.ReadU64(D, O),
                SyncBegTid = Hammer1Format.ReadU64(D, O + 8),
                SyncEndTid = Hammer1Format.ReadU64(D, O + 16),
                MirrorFlags = Hammer1Format.ReadI32(D, O + 76),
                Label = Hammer1Format.TrimNul(D, O + 80, 64)
            };
            Buffer.BlockCopy(D, O + 40, P.SharedUuid, 0, 16);
            Buffer.BlockCopy(D, O + 56, P.UniqueUuid, 0, 16);
            return P;
        }
    }
}
