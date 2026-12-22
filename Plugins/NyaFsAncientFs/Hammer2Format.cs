using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Constants, on-disk structures and checksum helpers for DragonFly BSD HAMMER2.
    /// All on-disk values are little-endian.
    /// </summary>
    internal static class Hammer2Format
    {
        public const ulong VolumeMagic = 0x48414d3205172011UL;
        public const ulong VolumeMagicRev = 0x11201705324d4148UL;

        public const int VolumeBytes = 65536;
        public const long ZoneBytes = 2L * 1024 * 1024 * 1024;
        public const int NumVolhdrs = 4;
        public const long VolumeAlign = 8L * 1024 * 1024;
        public const long MinVolumeSize = 8L * 1024 * 1024 * 1024;

        public const int PBlockSize = 65536;
        public const int LBlockSize = 16384;
        public const int InodeBytes = 1024;
        public const int InodeMaxName = 256;
        public const int BlockRefBytes = 128;
        public const int SetCount = 4;
        public const int IndBytesMin = 4096;
        public const int AllocMin = 1024;
        public const int AllocMinRadix = 10;
        public const int AllocMaxRadix = 16;

        public const long BootBeg = 0x00400000L;
        public const long BootEnd = 0x04400000L;
        public const long AuxBeg = 0x04400000L;
        public const long AuxEnd = 0x14400000L;
        public const long AllocatorStart = 0x14400000L;
        public const long FreemapLeafOffset = 0x10000L;
        public const int FreemapLeafBytes = 32768;
        public const int FreemapLeafRadix = 15;

        public const byte BrefTypeEmpty = 0;
        public const byte BrefTypeInode = 1;
        public const byte BrefTypeIndirect = 2;
        public const byte BrefTypeData = 3;
        public const byte BrefTypeDirent = 4;
        public const byte BrefTypeFreemapNode = 5;
        public const byte BrefTypeFreemapLeaf = 6;
        public const byte BrefFlagPfsRoot = 0x01;

        public const byte CheckNone = 0;
        public const byte CheckDisabled = 1;
        public const byte CheckIscsi32 = 2;
        public const byte CheckXxhash64 = 3;
        public const byte CheckSha192 = 4;
        public const byte CheckFreemap = 5;

        public const int VolIcrcSect0 = 7;
        public const int VolIcrcSect1 = 6;

        public const byte CompNone = 0;
        public const byte CompAutozero = 1;
        public const byte CompLz4 = 2;
        public const byte CompZlib = 3;

        public const byte ObjUnknown = 0;
        public const byte ObjDirectory = 1;
        public const byte ObjRegFile = 2;
        public const byte ObjFifo = 4;
        public const byte ObjCharDev = 5;
        public const byte ObjBlockDev = 6;
        public const byte ObjSoftLink = 7;
        public const byte ObjSocket = 9;
        public const byte ObjWhiteout = 10;

        public const byte OpFlagDirectData = 0x01;
        public const byte OpFlagPfsRoot = 0x02;
        public const byte OpFlagCopyIds = 0x04;

        public const byte PfsTypeMaster = 6;
        public const byte PfsTypeSupRoot = 8;
        public const byte PfsSubtypeNone = 0;

        public const uint DirHashVisible = 0x80000000U;
        public const ulong DirHashLoMask = 0x7FFFUL;
        public const ulong DirHashVisible64 = 0x8000000000000000UL;

        public const ulong XxHashSeed = 0x4d617474446c6c6eUL;

        public static readonly byte[] Hammer2FsTypeUuid =
        {
            0xd1, 0x9a, 0xbb, 0x5c, 0x2d, 0x86, 0xdc, 0x11,
            0xa9, 0x4d, 0x01, 0x30, 0x1b, 0xb8, 0xa9, 0xf5
        };

        public static readonly byte[] SuperRootClid =
        {
            0x10, 0x20, 0x30, 0x40, 0x50, 0x60, 0x70, 0x80,
            0x90, 0xa0, 0xb0, 0xc0, 0xd0, 0xe0, 0xf0, 0x01
        };

        public static readonly byte[] SuperRootFsid =
        {
            0x11, 0x21, 0x31, 0x41, 0x51, 0x61, 0x71, 0x81,
            0x91, 0xa1, 0xb1, 0xc1, 0xd1, 0xe1, 0xf1, 0x02
        };

        public static readonly byte[] LocalPfsClid =
        {
            0x12, 0x22, 0x32, 0x42, 0x52, 0x62, 0x72, 0x82,
            0x92, 0xa2, 0xb2, 0xc2, 0xd2, 0xe2, 0xf2, 0x03
        };

        public static readonly byte[] LocalPfsFsid =
        {
            0x13, 0x23, 0x33, 0x43, 0x53, 0x63, 0x73, 0x83,
            0x93, 0xa3, 0xb3, 0xc3, 0xd3, 0xe3, 0xf3, 0x04
        };

        public static readonly byte[] DataPfsClid =
        {
            0x14, 0x24, 0x34, 0x44, 0x54, 0x64, 0x74, 0x84,
            0x94, 0xa4, 0xb4, 0xc4, 0xd4, 0xe4, 0xf4, 0x05
        };

        public static readonly byte[] DataPfsFsid =
        {
            0x15, 0x25, 0x35, 0x45, 0x55, 0x65, 0x75, 0x85,
            0x95, 0xa5, 0xb5, 0xc5, 0xd5, 0xe5, 0xf5, 0x06
        };

        public static ushort ReadU16(byte[] Data, int Off) =>
            BinaryPrimitives.ReadUInt16LittleEndian(Data.AsSpan(Off));

        public static uint ReadU32(byte[] Data, int Off) =>
            BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(Off));

        public static int ReadI32(byte[] Data, int Off) =>
            BinaryPrimitives.ReadInt32LittleEndian(Data.AsSpan(Off));

        public static ulong ReadU64(byte[] Data, int Off) =>
            BinaryPrimitives.ReadUInt64LittleEndian(Data.AsSpan(Off));

        public static void WriteU16(byte[] Data, int Off, uint Value) =>
            BinaryPrimitives.WriteUInt16LittleEndian(Data.AsSpan(Off), (ushort)Value);

        public static void WriteU32(byte[] Data, int Off, uint Value) =>
            BinaryPrimitives.WriteUInt32LittleEndian(Data.AsSpan(Off), Value);

        public static void WriteI32(byte[] Data, int Off, int Value) =>
            BinaryPrimitives.WriteInt32LittleEndian(Data.AsSpan(Off), Value);

        public static void WriteU64(byte[] Data, int Off, ulong Value) =>
            BinaryPrimitives.WriteUInt64LittleEndian(Data.AsSpan(Off), Value);

        public static void CopyBytes(byte[] Dst, int DstOff, byte[] Src, int SrcOff, int Count)
        {
            if (Count > 0)
                Buffer.BlockCopy(Src, SrcOff, Dst, DstOff, Count);
        }

        // ---- CRC32C (iSCSI CRC) ----

        private static readonly uint[] Crc32cTable = BuildCrc32cTable();

        private static uint[] BuildCrc32cTable()
        {
            var Table = new uint[256];
            for (uint I = 0; I < 256; I++)
            {
                uint C = I;
                for (int J = 0; J < 8; J++)
                    C = ((C & 1) != 0) ? (0x82F63B78U ^ (C >> 1)) : (C >> 1);
                Table[I] = C;
            }
            return Table;
        }

        public static uint Crc32c(byte[] Data, int Offset, int Count)
        {
            uint C = 0xFFFFFFFFU;
            int End = Offset + Count;
            for (int I = Offset; I < End; I++)
                C = Crc32cTable[(C ^ Data[I]) & 0xFF] ^ (C >> 8);
            return C ^ 0xFFFFFFFFU;
        }

        public static uint Crc32c(byte[] Data) => Crc32c(Data, 0, Data.Length);

        // ---- XXH64 ----

        private const ulong XxPrime1 = 11400714785074694791UL;
        private const ulong XxPrime2 = 14029467366897019727UL;
        private const ulong XxPrime3 = 1609587929392839161UL;
        private const ulong XxPrime4 = 9650029242287828579UL;
        private const ulong XxPrime5 = 2870177450012600261UL;

        private static ulong XxRotl(ulong V, int R) => (V << R) | (V >> (64 - R));

        private static ulong XxRound(ulong Acc, ulong Input)
        {
            Acc += Input * XxPrime2;
            Acc = XxRotl(Acc, 31);
            Acc *= XxPrime1;
            return Acc;
        }

        private static ulong XxMergeRound(ulong Acc, ulong Val)
        {
            Val = XxRound(0, Val);
            Acc ^= Val;
            Acc = Acc * XxPrime1 + XxPrime4;
            return Acc;
        }

        public static ulong XxHash64(byte[] Data, int Offset, int Count, ulong Seed)
        {
            int P = Offset;
            int End = Offset + Count;
            ulong H;

            if (Count >= 32)
            {
                int Limit = End - 32;
                ulong V1 = Seed + XxPrime1 + XxPrime2;
                ulong V2 = Seed + XxPrime2;
                ulong V3 = Seed;
                ulong V4 = Seed - XxPrime1;

                do
                {
                    V1 = XxRound(V1, BinaryPrimitives.ReadUInt64LittleEndian(Data.AsSpan(P)));
                    V2 = XxRound(V2, BinaryPrimitives.ReadUInt64LittleEndian(Data.AsSpan(P + 8)));
                    V3 = XxRound(V3, BinaryPrimitives.ReadUInt64LittleEndian(Data.AsSpan(P + 16)));
                    V4 = XxRound(V4, BinaryPrimitives.ReadUInt64LittleEndian(Data.AsSpan(P + 24)));
                    P += 32;
                }
                while (P <= Limit);

                H = XxRotl(V1, 1) + XxRotl(V2, 7) + XxRotl(V3, 12) + XxRotl(V4, 18);
                H = XxMergeRound(H, V1);
                H = XxMergeRound(H, V2);
                H = XxMergeRound(H, V3);
                H = XxMergeRound(H, V4);
            }
            else
            {
                H = Seed + XxPrime5;
            }

            H += (ulong)Count;

            while (P + 8 <= End)
            {
                ulong K1 = XxRound(0, BinaryPrimitives.ReadUInt64LittleEndian(Data.AsSpan(P)));
                H ^= K1;
                H = XxRotl(H, 27) * XxPrime1 + XxPrime4;
                P += 8;
            }

            if (P + 4 <= End)
            {
                H ^= (ulong)BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(P)) * XxPrime1;
                H = XxRotl(H, 23) * XxPrime2 + XxPrime3;
                P += 4;
            }

            while (P < End)
            {
                H ^= (ulong)Data[P] * XxPrime5;
                H = XxRotl(H, 11) * XxPrime1;
                P++;
            }

            H ^= H >> 33;
            H *= XxPrime2;
            H ^= H >> 29;
            H *= XxPrime3;
            H ^= H >> 32;
            return H;
        }

        public static ulong XxHash64(byte[] Data) => XxHash64(Data, 0, Data.Length, XxHashSeed);

        public static byte DecCheck(byte Methods) => (byte)((Methods >> 4) & 0x0F);
        public static byte DecComp(byte Methods) => (byte)(Methods & 0x0F);
        public static byte EncMethods(byte Check, byte Comp) => (byte)(((Check & 0x0F) << 4) | (Comp & 0x0F));

        public static bool VerifyCheck(Hammer2Ref Ref, byte[] Data, int Offset, int Count)
        {
            switch (DecCheck(Ref.Methods))
            {
                case CheckNone:
                case CheckDisabled:
                    return true;
                case CheckIscsi32:
                    return Ref.GetCheckU32(0) == Crc32c(Data, Offset, Count);
                case CheckXxhash64:
                    return Ref.GetCheckU64(0) == XxHash64(Data, Offset, Count, XxHashSeed);
                case CheckSha192:
                    return VerifySha192(Ref, Data, Offset, Count);
                case CheckFreemap:
                    return Ref.GetCheckU32(0) == Crc32c(Data, Offset, Count);
                default:
                    return false;
            }
        }

        public static void SetCheck(Hammer2Ref Ref, byte[] Data, int Offset, int Count)
        {
            Ref.Check = new byte[64];
            switch (DecCheck(Ref.Methods))
            {
                case CheckIscsi32:
                case CheckFreemap:
                    Ref.SetCheckU32(0, Crc32c(Data, Offset, Count));
                    break;
                case CheckXxhash64:
                    Ref.SetCheckU64(0, XxHash64(Data, Offset, Count, XxHashSeed));
                    break;
                case CheckSha192:
                    SetSha192(Ref, Data, Offset, Count);
                    break;
            }
        }

        private static bool VerifySha192(Hammer2Ref Ref, byte[] Data, int Offset, int Count)
        {
            try
            {
                using var Sha = SHA256.Create();
                byte[] Digest = Sha.ComputeHash(Data, Offset, Count);
                for (int I = 0; I < 8; I++)
                    Digest[16 + I] ^= Digest[24 + I];
                for (int I = 0; I < 24; I++)
                    if (Ref.Check[I] != Digest[I])
                        return false;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void SetSha192(Hammer2Ref Ref, byte[] Data, int Offset, int Count)
        {
            using var Sha = SHA256.Create();
            byte[] Digest = Sha.ComputeHash(Data, Offset, Count);
            for (int I = 0; I < 8; I++)
                Digest[16 + I] ^= Digest[24 + I];
            Buffer.BlockCopy(Digest, 0, Ref.Check, 0, 24);
        }

        // ---- Directory name hash (HAMMER1 #1 modified for HAMMER2) ----

        public static ulong DirHash(byte[] Name)
        {
            uint CrcX = 0;
            int J = 0;
            for (int I = 0; I < Name.Length; I++)
            {
                byte C = Name[I];
                if ((C == (byte)'.') || (C == (byte)'-') || (C == (byte)'_') || (C == (byte)'~'))
                {
                    if (I != J)
                        CrcX += Crc32c(Name, J, I - J);
                    J = I + 1;
                }
            }
            if (J != Name.Length)
                CrcX += Crc32c(Name, J, Name.Length - J);

            CrcX |= DirHashVisible;
            ulong Key = (ulong)CrcX << 32;

            uint All = Crc32c(Name);
            All ^= All << 16;
            Key |= (ulong)(All & 0xFFFF0000U);
            Key |= 0x8000UL;
            return Key;
        }

        public static ulong DirHash(string Name) => DirHash(Encoding.UTF8.GetBytes(Name));

        // ---- Radix helpers ----

        public static int RadixForSize(int Size)
        {
            if (Size <= AllocMin)
                return AllocMinRadix;
            int Radix = AllocMinRadix;
            while (((1L << Radix) < Size) && (Radix < AllocMaxRadix))
                Radix++;
            return Radix;
        }

        public static int PhysicalSize(ulong DataOff)
        {
            int Radix = (int)(DataOff & 0x3F);
            if (Radix == 0)
                return 0;
            if (Radix > 30)
                return 0;
            return 1 << Radix;
        }

        public static long PhysicalOffset(ulong DataOff) => (long)(DataOff & ~0x3FUL);

        public static ulong MakeDataOff(long Offset, int Radix) =>
            ((ulong)Offset & 0xFFFFFFFFFFFFFFC0UL) | (ulong)(uint)Radix;

        // ---- Time / UID helpers ----

        public static ulong ToHammerTime(DateTime Time)
        {
            if (Time == DateTime.MinValue)
                return 0;
            DateTime Utc = (Time.Kind == DateTimeKind.Utc) ? Time : Time.ToUniversalTime();
            long Sec = new DateTimeOffset(Utc).ToUnixTimeSeconds();
            if (Sec < 0)
                return 0;
            long Micro = Sec * 1000000L + (Utc.Ticks % TimeSpan.TicksPerSecond) / 10L;
            return (ulong)Micro;
        }

        public static DateTime FromHammerTime(ulong Value)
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

        // ---- LZ4 block decoder ----

        public static bool TryLz4Decompress(byte[] Input, int InputOffset, int InputLength,
            byte[] Output, out int OutputLength)
        {
            OutputLength = 0;
            int Ip = InputOffset;
            int IEnd = InputOffset + InputLength;
            int Op = 0;
            int OEnd = Output.Length;

            if (InputLength <= 0)
                return false;

            while (Ip < IEnd)
            {
                byte Token = Input[Ip++];
                int LitLen = Token >> 4;
                if (LitLen == 15)
                {
                    byte B;
                    do
                    {
                        if (Ip >= IEnd)
                            return false;
                        B = Input[Ip++];
                        LitLen += B;
                        if (LitLen > InputLength + 255)
                            return false;
                    }
                    while (B == 255);
                }

                if ((Ip + LitLen > IEnd) || (Op + LitLen > OEnd))
                    return false;
                Buffer.BlockCopy(Input, Ip, Output, Op, LitLen);
                Ip += LitLen;
                Op += LitLen;

                if (Ip >= IEnd)
                    break;

                if (Ip + 2 > IEnd)
                    return false;
                int Offset = Input[Ip] | (Input[Ip + 1] << 8);
                Ip += 2;
                if ((Offset == 0) || (Offset > Op))
                    return false;

                int MatchLen = (Token & 0x0F) + 4;
                if ((Token & 0x0F) == 15)
                {
                    byte B;
                    do
                    {
                        if (Ip >= IEnd)
                            return false;
                        B = Input[Ip++];
                        MatchLen += B;
                        if (MatchLen > OEnd + 255)
                            return false;
                    }
                    while (B == 255);
                }

                if (Op + MatchLen > OEnd)
                    return false;
                int Src = Op - Offset;
                for (int K = 0; K < MatchLen; K++)
                    Output[Op++] = Output[Src++];
            }

            OutputLength = Op;
            return true;
        }

        // ---- Zlib decoder ----

        public static bool TryZlibDecompress(byte[] Input, int InputOffset, int InputLength,
            byte[] Output, out int OutputLength)
        {
            OutputLength = 0;
            if (InputLength < 6)
                return false;
            int Cmf = Input[InputOffset];
            int Flg = Input[InputOffset + 1];
            if (((Cmf & 0x0F) != 8) || (((Cmf * 256 + Flg) % 31) != 0))
                return false;
            int Start = 2;
            if ((Flg & 0x20) != 0)
                Start += 4;
            if (Start >= InputLength)
                return false;

            try
            {
                using var Ms = new MemoryStream(Input, InputOffset + Start, InputLength - Start, false);
                using var Ds = new DeflateStream(Ms, CompressionMode.Decompress);
                int Total = 0;
                while (Total < Output.Length)
                {
                    int N = Ds.Read(Output, Total, Output.Length - Total);
                    if (N <= 0)
                        break;
                    Total += N;
                }
                OutputLength = Total;
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static bool DecompressData(byte Comp, byte[] Stored, byte[] Output, out int OutLen)
        {
            OutLen = 0;
            switch (Comp)
            {
                case CompNone:
                    OutLen = Math.Min(Stored.Length, Output.Length);
                    Buffer.BlockCopy(Stored, 0, Output, 0, OutLen);
                    return true;
                case CompAutozero:
                    OutLen = Output.Length;
                    return true;
                case CompLz4:
                    {
                        if (Stored.Length < 4)
                            return false;
                        int CompLen = BinaryPrimitives.ReadInt32LittleEndian(Stored.AsSpan(0));
                        if ((CompLen < 0) || (CompLen > Stored.Length - 4))
                            return false;
                        if (!TryLz4Decompress(Stored, 4, CompLen, Output, out OutLen))
                            return false;
                        return true;
                    }
                case CompZlib:
                    return TryZlibDecompress(Stored, 0, Stored.Length, Output, out OutLen);
                default:
                    return false;
            }
        }
    }

    internal sealed class Hammer2Ref
    {
        public byte Type;
        public byte Methods;
        public byte CopyId;
        public byte KeyBits;
        public byte VRadix;
        public byte Flags;
        public ushort LeafCount;
        public ulong Key;
        public ulong MirrorTid;
        public ulong ModifyTid;
        public ulong DataOff;
        public ulong UpdateTid;
        public byte[] Embed = new byte[16];
        public byte[] Check = new byte[64];

        public uint GetCheckU32(int Off) => Hammer2Format.ReadU32(Check, Off);
        public ulong GetCheckU64(int Off) => Hammer2Format.ReadU64(Check, Off);
        public void SetCheckU32(int Off, uint Value) => Hammer2Format.WriteU32(Check, Off, Value);
        public void SetCheckU64(int Off, ulong Value) => Hammer2Format.WriteU64(Check, Off, Value);

        public static Hammer2Ref Parse(byte[] Data, int Offset)
        {
            var R = new Hammer2Ref
            {
                Type = Data[Offset],
                Methods = Data[Offset + 1],
                CopyId = Data[Offset + 2],
                KeyBits = Data[Offset + 3],
                VRadix = Data[Offset + 4],
                Flags = Data[Offset + 5],
                LeafCount = Hammer2Format.ReadU16(Data, Offset + 6),
                Key = Hammer2Format.ReadU64(Data, Offset + 8),
                MirrorTid = Hammer2Format.ReadU64(Data, Offset + 16),
                ModifyTid = Hammer2Format.ReadU64(Data, Offset + 24),
                DataOff = Hammer2Format.ReadU64(Data, Offset + 32),
                UpdateTid = Hammer2Format.ReadU64(Data, Offset + 40)
            };
            Buffer.BlockCopy(Data, Offset + 48, R.Embed, 0, 16);
            Buffer.BlockCopy(Data, Offset + 64, R.Check, 0, 64);
            return R;
        }

        public void Write(byte[] Data, int Offset)
        {
            Data[Offset] = Type;
            Data[Offset + 1] = Methods;
            Data[Offset + 2] = CopyId;
            Data[Offset + 3] = KeyBits;
            Data[Offset + 4] = VRadix;
            Data[Offset + 5] = Flags;
            Hammer2Format.WriteU16(Data, Offset + 6, LeafCount);
            Hammer2Format.WriteU64(Data, Offset + 8, Key);
            Hammer2Format.WriteU64(Data, Offset + 16, MirrorTid);
            Hammer2Format.WriteU64(Data, Offset + 24, ModifyTid);
            Hammer2Format.WriteU64(Data, Offset + 32, DataOff);
            Hammer2Format.WriteU64(Data, Offset + 40, UpdateTid);
            Buffer.BlockCopy(Embed, 0, Data, Offset + 48, 16);
            Buffer.BlockCopy(Check, 0, Data, Offset + 64, 64);
        }

        public int PhysicalSize => Hammer2Format.PhysicalSize(DataOff);
        public long PhysicalOffset => Hammer2Format.PhysicalOffset(DataOff);
        public bool IsEmpty => Type == Hammer2Format.BrefTypeEmpty;
    }

    internal sealed class Hammer2Inode
    {
        public ushort Version;
        public byte PfsSubtype;
        public uint UFlags;
        public uint RMajor;
        public uint RMinor;
        public ulong CTime;
        public ulong MTime;
        public ulong ATime;
        public ulong BTime;
        public readonly byte[] UidUuid = new byte[16];
        public readonly byte[] GidUuid = new byte[16];
        public byte Type;
        public byte OpFlags;
        public ushort CapFlags;
        public uint Mode;
        public ulong Inum;
        public ulong Size;
        public ulong NLinks;
        public ulong IParent;
        public ulong NameKey;
        public ushort NameLen;
        public byte NCopies;
        public byte CompAlgo;
        public byte CheckAlgo;
        public byte PfsNMaster;
        public byte PfsType;
        public ulong PfsInum;
        public readonly byte[] PfsClid = new byte[16];
        public readonly byte[] PfsFsid = new byte[16];
        public ulong PfsLSnapTid;
        public readonly byte[] Filename = new byte[Hammer2Format.InodeMaxName];
        public readonly byte[] Data = new byte[512];

        public uint User => Hammer2Format.GetUuidUid(UidUuid, 0);
        public uint Group => Hammer2Format.GetUuidUid(GidUuid, 0);
        public bool IsDirectory => Type == Hammer2Format.ObjDirectory;
        public bool IsRegular => Type == Hammer2Format.ObjRegFile;
        public bool IsSymLink => Type == Hammer2Format.ObjSoftLink;
        public bool IsDirectData => (OpFlags & Hammer2Format.OpFlagDirectData) != 0;

        public string FilenameString()
        {
            int Len = Math.Min((int)NameLen, Hammer2Format.InodeMaxName);
            return Encoding.UTF8.GetString(Filename, 0, Len);
        }

        public static Hammer2Inode Parse(byte[] Data, int Offset)
        {
            var I = new Hammer2Inode
            {
                Version = Hammer2Format.ReadU16(Data, Offset + 0x00),
                PfsSubtype = Data[Offset + 0x03],
                UFlags = Hammer2Format.ReadU32(Data, Offset + 0x04),
                RMajor = Hammer2Format.ReadU32(Data, Offset + 0x08),
                RMinor = Hammer2Format.ReadU32(Data, Offset + 0x0C),
                CTime = Hammer2Format.ReadU64(Data, Offset + 0x10),
                MTime = Hammer2Format.ReadU64(Data, Offset + 0x18),
                ATime = Hammer2Format.ReadU64(Data, Offset + 0x20),
                BTime = Hammer2Format.ReadU64(Data, Offset + 0x28),
                Type = Data[Offset + 0x50],
                OpFlags = Data[Offset + 0x51],
                CapFlags = Hammer2Format.ReadU16(Data, Offset + 0x52),
                Mode = Hammer2Format.ReadU32(Data, Offset + 0x54),
                Inum = Hammer2Format.ReadU64(Data, Offset + 0x58),
                Size = Hammer2Format.ReadU64(Data, Offset + 0x60),
                NLinks = Hammer2Format.ReadU64(Data, Offset + 0x68),
                IParent = Hammer2Format.ReadU64(Data, Offset + 0x70),
                NameKey = Hammer2Format.ReadU64(Data, Offset + 0x78),
                NameLen = Hammer2Format.ReadU16(Data, Offset + 0x80),
                NCopies = Data[Offset + 0x82],
                CompAlgo = Data[Offset + 0x83],
                CheckAlgo = Data[Offset + 0x85],
                PfsNMaster = Data[Offset + 0x86],
                PfsType = Data[Offset + 0x87],
                PfsInum = Hammer2Format.ReadU64(Data, Offset + 0x88),
                PfsLSnapTid = Hammer2Format.ReadU64(Data, Offset + 0xD0)
            };
            Buffer.BlockCopy(Data, Offset + 0x30, I.UidUuid, 0, 16);
            Buffer.BlockCopy(Data, Offset + 0x40, I.GidUuid, 0, 16);
            Buffer.BlockCopy(Data, Offset + 0x90, I.PfsClid, 0, 16);
            Buffer.BlockCopy(Data, Offset + 0xA0, I.PfsFsid, 0, 16);
            Buffer.BlockCopy(Data, Offset + 0x100, I.Filename, 0, Hammer2Format.InodeMaxName);
            Buffer.BlockCopy(Data, Offset + 0x200, I.Data, 0, 512);
            return I;
        }

        public byte[] ToBytes()
        {
            var D = new byte[Hammer2Format.InodeBytes];
            Hammer2Format.WriteU16(D, 0x00, Version);
            D[0x03] = PfsSubtype;
            Hammer2Format.WriteU32(D, 0x04, UFlags);
            Hammer2Format.WriteU32(D, 0x08, RMajor);
            Hammer2Format.WriteU32(D, 0x0C, RMinor);
            Hammer2Format.WriteU64(D, 0x10, CTime);
            Hammer2Format.WriteU64(D, 0x18, MTime);
            Hammer2Format.WriteU64(D, 0x20, ATime);
            Hammer2Format.WriteU64(D, 0x28, BTime);
            Buffer.BlockCopy(UidUuid, 0, D, 0x30, 16);
            Buffer.BlockCopy(GidUuid, 0, D, 0x40, 16);
            D[0x50] = Type;
            D[0x51] = OpFlags;
            Hammer2Format.WriteU16(D, 0x52, CapFlags);
            Hammer2Format.WriteU32(D, 0x54, Mode);
            Hammer2Format.WriteU64(D, 0x58, Inum);
            Hammer2Format.WriteU64(D, 0x60, Size);
            Hammer2Format.WriteU64(D, 0x68, NLinks);
            Hammer2Format.WriteU64(D, 0x70, IParent);
            Hammer2Format.WriteU64(D, 0x78, NameKey);
            Hammer2Format.WriteU16(D, 0x80, NameLen);
            D[0x82] = NCopies;
            D[0x83] = CompAlgo;
            D[0x85] = CheckAlgo;
            D[0x86] = PfsNMaster;
            D[0x87] = PfsType;
            Hammer2Format.WriteU64(D, 0x88, PfsInum);
            Buffer.BlockCopy(PfsClid, 0, D, 0x90, 16);
            Buffer.BlockCopy(PfsFsid, 0, D, 0xA0, 16);
            Hammer2Format.WriteU64(D, 0xD0, PfsLSnapTid);
            Buffer.BlockCopy(Filename, 0, D, 0x100, Hammer2Format.InodeMaxName);
            Buffer.BlockCopy(Data, 0, D, 0x200, 512);
            return D;
        }
    }

    internal sealed class Hammer2VolumeHeader
    {
        public byte[] Raw = new byte[Hammer2Format.VolumeBytes];
        public int Zone;
        public ulong Magic;
        public long BootBeg;
        public long BootEnd;
        public long AuxBeg;
        public long AuxEnd;
        public ulong VolumeSize;
        public uint Version;
        public uint Flags;
        public byte CopyId;
        public byte FreemapVersion;
        public byte PeerType;
        public byte VolumeId;
        public byte NVolumes;
        public byte[] FsId = new byte[16];
        public byte[] FsType = new byte[16];
        public ulong AllocatorSize;
        public ulong AllocatorFree;
        public ulong AllocatorBeg;
        public ulong MirrorTid;
        public ulong FreemapTid;
        public ulong BulkfreeTid;
        public ulong TotalSize;
        public Hammer2Ref[] SRoot = new Hammer2Ref[Hammer2Format.SetCount];
        public Hammer2Ref[] Freemap = new Hammer2Ref[Hammer2Format.SetCount];

        public static Hammer2VolumeHeader Parse(byte[] Raw, int Zone)
        {
            var V = new Hammer2VolumeHeader { Raw = Raw, Zone = Zone };
            V.Magic = Hammer2Format.ReadU64(Raw, 0x00);
            if ((V.Magic != Hammer2Format.VolumeMagic) && (V.Magic != Hammer2Format.VolumeMagicRev))
                return null;
            V.BootBeg = (long)Hammer2Format.ReadU64(Raw, 0x08);
            V.BootEnd = (long)Hammer2Format.ReadU64(Raw, 0x10);
            V.AuxBeg = (long)Hammer2Format.ReadU64(Raw, 0x18);
            V.AuxEnd = (long)Hammer2Format.ReadU64(Raw, 0x20);
            V.VolumeSize = Hammer2Format.ReadU64(Raw, 0x28);
            V.Version = Hammer2Format.ReadU32(Raw, 0x30);
            V.Flags = Hammer2Format.ReadU32(Raw, 0x34);
            V.CopyId = Raw[0x38];
            V.FreemapVersion = Raw[0x39];
            V.PeerType = Raw[0x3A];
            V.VolumeId = Raw[0x3B];
            V.NVolumes = Raw[0x3C];
            Buffer.BlockCopy(Raw, 0x40, V.FsId, 0, 16);
            Buffer.BlockCopy(Raw, 0x50, V.FsType, 0, 16);
            V.AllocatorSize = Hammer2Format.ReadU64(Raw, 0x60);
            V.AllocatorFree = Hammer2Format.ReadU64(Raw, 0x68);
            V.AllocatorBeg = Hammer2Format.ReadU64(Raw, 0x70);
            V.MirrorTid = Hammer2Format.ReadU64(Raw, 0x78);
            V.FreemapTid = Hammer2Format.ReadU64(Raw, 0x90);
            V.BulkfreeTid = Hammer2Format.ReadU64(Raw, 0x98);
            V.TotalSize = Hammer2Format.ReadU64(Raw, 0xC0);
            for (int I = 0; I < Hammer2Format.SetCount; I++)
            {
                V.SRoot[I] = Hammer2Ref.Parse(Raw, 0x200 + I * Hammer2Format.BlockRefBytes);
                V.Freemap[I] = Hammer2Ref.Parse(Raw, 0x800 + I * Hammer2Format.BlockRefBytes);
            }
            return V;
        }

        public bool IsValidChecksums()
        {
            uint C0 = Hammer2Format.ReadU32(Raw, 0x1E0 + Hammer2Format.VolIcrcSect0 * 4);
            uint C1 = Hammer2Format.ReadU32(Raw, 0x1E0 + Hammer2Format.VolIcrcSect1 * 4);
            uint CV = Hammer2Format.ReadU32(Raw, 0xFFFC);
            if (C0 != Hammer2Format.Crc32c(Raw, 0, 508))
                return false;
            if (C1 != Hammer2Format.Crc32c(Raw, 512, 512))
                return false;
            if (CV != Hammer2Format.Crc32c(Raw, 0, Hammer2Format.VolumeBytes - 4))
                return false;
            return true;
        }

        public void FinalizeChecksums()
        {
            // Sector 0's CRC covers bytes 0..507, which include the sector-1 CRC slot,
            // so sector 1 must be finalized first.
            Hammer2Format.WriteU32(Raw, 0x1E0 + Hammer2Format.VolIcrcSect1 * 4,
                Hammer2Format.Crc32c(Raw, 512, 512));
            Hammer2Format.WriteU32(Raw, 0x1E0 + Hammer2Format.VolIcrcSect0 * 4,
                Hammer2Format.Crc32c(Raw, 0, 508));
            Hammer2Format.WriteU32(Raw, 0xFFFC,
                Hammer2Format.Crc32c(Raw, 0, Hammer2Format.VolumeBytes - 4));
        }

        public byte[] ToBytes()
        {
            var R = new byte[Hammer2Format.VolumeBytes];
            Hammer2Format.WriteU64(R, 0x00, Hammer2Format.VolumeMagic);
            Hammer2Format.WriteU64(R, 0x08, (ulong)BootBeg);
            Hammer2Format.WriteU64(R, 0x10, (ulong)BootEnd);
            Hammer2Format.WriteU64(R, 0x18, (ulong)AuxBeg);
            Hammer2Format.WriteU64(R, 0x20, (ulong)AuxEnd);
            Hammer2Format.WriteU64(R, 0x28, VolumeSize);
            Hammer2Format.WriteU32(R, 0x30, Version);
            Hammer2Format.WriteU32(R, 0x34, Flags);
            R[0x38] = CopyId;
            R[0x39] = FreemapVersion;
            R[0x3A] = PeerType;
            R[0x3B] = VolumeId;
            R[0x3C] = NVolumes;
            System.Buffer.BlockCopy(FsId, 0, R, 0x40, 16);
            System.Buffer.BlockCopy(FsType, 0, R, 0x50, 16);
            Hammer2Format.WriteU64(R, 0x60, AllocatorSize);
            Hammer2Format.WriteU64(R, 0x68, AllocatorFree);
            Hammer2Format.WriteU64(R, 0x70, AllocatorBeg);
            Hammer2Format.WriteU64(R, 0x78, MirrorTid);
            Hammer2Format.WriteU64(R, 0x90, FreemapTid);
            Hammer2Format.WriteU64(R, 0x98, BulkfreeTid);
            Hammer2Format.WriteU64(R, 0xC0, TotalSize);
            Hammer2Format.WriteU64(R, 0xE00, 0);
            for (int I = 1; I < 64; I++)
                Hammer2Format.WriteU64(R, 0xE00 + I * 8, 0xFFFFFFFFFFFFFFFFUL);
            for (int I = 0; I < Hammer2Format.SetCount; I++)
            {
                if (SRoot[I] != null)
                    SRoot[I].Write(R, 0x200 + I * Hammer2Format.BlockRefBytes);
                if (Freemap[I] != null)
                    Freemap[I].Write(R, 0x800 + I * Hammer2Format.BlockRefBytes);
            }
            // Sector 0's CRC covers bytes 0..507, which include the sector-1 CRC slot,
            // so sector 1 must be finalized first.
            Hammer2Format.WriteU32(R, 0x1E0 + Hammer2Format.VolIcrcSect1 * 4,
                Hammer2Format.Crc32c(R, 512, 512));
            Hammer2Format.WriteU32(R, 0x1E0 + Hammer2Format.VolIcrcSect0 * 4,
                Hammer2Format.Crc32c(R, 0, 508));
            Hammer2Format.WriteU32(R, 0xFFFC,
                Hammer2Format.Crc32c(R, 0, Hammer2Format.VolumeBytes - 4));
            return R;
        }
    }

}
