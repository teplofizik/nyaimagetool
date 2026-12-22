using System;
using System.Buffers.Binary;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Constants and low-level helpers for RedoxFS (Redox OS default
    /// copy-on-write filesystem, on-disk version 8).
    /// </summary>
    internal static class RedoxFsFormat
    {
        public const int BlockSize = 4096;
        public const int HeaderRingBlocks = 256;
        public const int RecordLevel = 5;
        public const int RecordSize = BlockSize << RecordLevel; // 128 KiB
        public const int DirEntryMaxLength = 252;
        public const int TreeListEntries = 254;
        public const int HTreeIndexEntries = 204;
        public const int AllocListEntries = 255;
        public const int NodeHeaderSize = 128;
        public const int NodeInlineDataSize = BlockSize - NodeHeaderSize;
        public const uint NodeModeFile = 0x8000;
        public const uint NodeModeDir = 0x4000;
        public const uint NodeModeSymlink = 0xA000;
        public const uint NodeModeSocket = 0xC000;
        public const uint NodeModeMask = 0xF000;
        public const uint NodePermMask = 0x0FFF;
        public const uint NodeFlagInlineData = 0x1;
        public const int MaxTreeI1 = 253;

        public static readonly byte[] Signature = new byte[] { (byte)'R', (byte)'e', (byte)'d', (byte)'o', (byte)'x', (byte)'F', (byte)'S', 0 };
        public const ulong Version = 8;

        // NodeLevelData table offsets inside a 4096-byte node.
        public const int NodeTableL0Offset = 128;
        public const int NodeTableL1Offset = 128 + 128 * 16;        // 2176
        public const int NodeTableL2Offset = NodeTableL1Offset + 64 * 16;  // 3200
        public const int NodeTableL3Offset = NodeTableL2Offset + 32 * 16;  // 3712
        public const int NodeTableL4Offset = NodeTableL3Offset + 16 * 16;  // 3968

        public struct BlockPtr
        {
            public ulong Addr;
            public ulong Hash;

            public bool IsNull => (Addr >> 8) == 0;
            public ulong Index => Addr >> 8;
            public int Level => (int)(Addr & 0xF);
            public int DecompLevel => (int)((Addr >> 4) & 0xF);
            public bool IsMarker => (Addr | 0xFUL) == ulong.MaxValue && Hash == ulong.MaxValue;
            public int MarkerLevel => (int)(Addr & 0xF);
        }

        public sealed class HeaderInfo
        {
            public int HeaderRingBlock;
            public int BaseBlock;
            public byte[] Uuid = new byte[16];
            public ulong Size;
            public ulong Generation;
            public BlockPtr Tree;
            public BlockPtr Alloc;
            public BlockPtr Release;
        }

        public static ushort ReadLe16(byte[] Data, int Offset) =>
            BinaryPrimitives.ReadUInt16LittleEndian(Data.AsSpan(Offset));

        public static uint ReadLe32(byte[] Data, int Offset) =>
            BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(Offset));

        public static int ReadLe32Signed(byte[] Data, int Offset) =>
            BinaryPrimitives.ReadInt32LittleEndian(Data.AsSpan(Offset));

        public static ulong ReadLe64(byte[] Data, int Offset) =>
            BinaryPrimitives.ReadUInt64LittleEndian(Data.AsSpan(Offset));

        public static long ReadLe64Signed(byte[] Data, int Offset) =>
            BinaryPrimitives.ReadInt64LittleEndian(Data.AsSpan(Offset));

        public static void WriteLe16(byte[] Data, int Offset, uint Value) =>
            BinaryPrimitives.WriteUInt16LittleEndian(Data.AsSpan(Offset), (ushort)Value);

        public static void WriteLe32(byte[] Data, int Offset, uint Value) =>
            BinaryPrimitives.WriteUInt32LittleEndian(Data.AsSpan(Offset), Value);

        public static void WriteLe64(byte[] Data, int Offset, ulong Value) =>
            BinaryPrimitives.WriteUInt64LittleEndian(Data.AsSpan(Offset), Value);

        public static void WriteLe64Signed(byte[] Data, int Offset, long Value) =>
            BinaryPrimitives.WriteInt64LittleEndian(Data.AsSpan(Offset), Value);

        public static BlockPtr ReadPtr(byte[] Data, int Offset) =>
            new BlockPtr { Addr = ReadLe64(Data, Offset), Hash = ReadLe64(Data, Offset + 8) };

        public static void WritePtr(byte[] Data, int Offset, BlockPtr Ptr)
        {
            WriteLe64(Data, Offset, Ptr.Addr);
            WriteLe64(Data, Offset + 8, Ptr.Hash);
        }

        public static BlockPtr MakePtr(ulong BlockIndex, ulong Hash, int Level = 0, int DecompLevel = 0)
        {
            ulong Addr = (BlockIndex << 8) | (uint)((DecompLevel & 0xF) << 4) | (uint)(Level & 0xF);
            return new BlockPtr { Addr = Addr, Hash = Hash };
        }

        public static BlockPtr MakeMarker(int Level) =>
            new BlockPtr { Addr = 0xFFFFFFFFFFFFFFF0UL | (uint)(Level & 0xF), Hash = ulong.MaxValue };

        public static BlockPtr NullPtr => new BlockPtr { Addr = 0, Hash = 0 };

        public static string DecodeUtf8(byte[] Data, int Offset, int Length)
        {
            if ((Offset < 0) || (Length < 0) || (Offset + Length > Data.Length))
                throw new InvalidOperationException("RedoxFS: UTF-8 string is out of bounds");
            return Encoding.UTF8.GetString(Data, Offset, Length);
        }

        public static byte[] EncodeUtf8(string Text) =>
            Encoding.UTF8.GetBytes(Text ?? "");

        public static DateTime UnixToDateTime(ulong Seconds, uint Nanoseconds)
        {
            try
            {
                long Sec = Seconds > (ulong)long.MaxValue / 2 ? long.MaxValue / 2 : (long)Seconds;
                if (Sec > 253402300799L)
                    Sec = 253402300799L;
                long Ticks = Sec * TimeSpan.TicksPerSecond + Math.Min(Nanoseconds, 999_999_999u) / 100L;
                return DateTimeOffset.FromUnixTimeSeconds(Sec).UtcDateTime.AddTicks(
                    Math.Min(Nanoseconds, 999_999_999u) / 100L);
            }
            catch
            {
                return DateTime.MinValue;
            }
        }

        public static void DateTimeToUnix(DateTime Time, out ulong Seconds, out uint Nanoseconds)
        {
            Seconds = 0;
            Nanoseconds = 0;
            if (Time == DateTime.MinValue)
                return;
            DateTime Utc;
            if (Time.Kind == DateTimeKind.Utc)
                Utc = Time;
            else if (Time.Kind == DateTimeKind.Local)
                Utc = Time.ToUniversalTime();
            else
                Utc = DateTime.SpecifyKind(Time, DateTimeKind.Utc);
            long Sec = new DateTimeOffset(Utc).ToUnixTimeSeconds();
            if (Sec < 0)
            {
                Seconds = 0;
                Nanoseconds = 0;
                return;
            }
            Seconds = (ulong)Sec;
            long TicksInSecond = Utc.Ticks % TimeSpan.TicksPerSecond;
            Nanoseconds = (uint)(TicksInSecond * 100L);
        }

        // ---------------------------------------------------------------- SeaHash
        private const ulong SeaA = 0x16f11fe89b0d677cUL;
        private const ulong SeaB = 0xb480a793d8e6c86cUL;
        private const ulong SeaC = 0x6fe2e5aaf078ebc9UL;
        private const ulong SeaD = 0x14f994a4c5259381UL;
        private const ulong SeaDiffuseMult = 0x6eed0e9da4d94a4fUL;

        private static ulong Diffuse(ulong X)
        {
            unchecked
            {
                X *= SeaDiffuseMult;
                ulong A = X >> 32;
                ulong B = X >> 60;
                X ^= A >> (int)B;
                X *= SeaDiffuseMult;
                return X;
            }
        }

        public static ulong SeaHash(byte[] Data, int Offset, int Length)
        {
            unchecked
            {
                ulong A = SeaA, B = SeaB, C = SeaC, D = SeaD;
                int Pos = Offset;
                int End = Offset + Length;
                while (Pos < End)
                {
                    int Chunk = Math.Min(8, End - Pos);
                    ulong X = 0;
                    for (int I = 0; I < Chunk; I++)
                        X |= (ulong)Data[Pos + I] << (8 * I);
                    Pos += Chunk;
                    ulong NewA = Diffuse(A ^ X);
                    A = B;
                    B = C;
                    C = D;
                    D = NewA;
                }
                return Diffuse(A ^ B ^ C ^ D ^ (ulong)Length);
            }
        }

        public static ulong SeaHash(byte[] Data) => SeaHash(Data, 0, Data.Length);

        public static uint HTreeHash(byte[] Name)
        {
            uint H = (uint)(SeaHash(Name) & 0xFFFFFFFFUL);
            if (H == UInt32.MaxValue)
                H = UInt32.MaxValue - 1;
            return H;
        }

        public static int LevelForBytes(long Bytes)
        {
            if (Bytes <= 0)
                return 0;
            long Blocks = (Bytes + BlockSize - 1) / BlockSize;
            long Pow = 1;
            int Level = 0;
            while (Pow < Blocks)
            {
                Pow <<= 1;
                Level++;
            }
            return Level;
        }

        // ---------------------------------------------------------------- LZ4
        /// <summary>Decompresses one raw LZ4 block into Destination. Returns false on malformed input.</summary>
        public static bool Lz4Decompress(byte[] Source, int SourceOffset, int SourceLength, byte[] Destination)
        {
            try
            {
                int Src = SourceOffset;
                int SrcEnd = SourceOffset + SourceLength;
                int Dst = 0;
                int DstEnd = Destination.Length;
                if ((SourceOffset < 0) || (SourceLength < 0) || (SrcEnd > Source.Length))
                    return false;
                while (Src < SrcEnd)
                {
                    int Token = Source[Src++];
                    int LiteralLength = Token >> 4;
                    if (LiteralLength == 15)
                    {
                        int Add;
                        do
                        {
                            if (Src >= SrcEnd)
                                return false;
                            Add = Source[Src++];
                            LiteralLength += Add;
                        } while (Add == 255);
                    }
                    if (LiteralLength < 0 || Src + LiteralLength > SrcEnd || Dst + LiteralLength > DstEnd)
                        return false;
                    Buffer.BlockCopy(Source, Src, Destination, Dst, LiteralLength);
                    Src += LiteralLength;
                    Dst += LiteralLength;
                    if (Src >= SrcEnd)
                        break;
                    if (Src + 2 > SrcEnd)
                        return false;
                    int Offset = Source[Src] | (Source[Src + 1] << 8);
                    Src += 2;
                    if (Offset == 0 || Offset > Dst)
                        return false;
                    int MatchLength = Token & 0xF;
                    if (MatchLength == 15)
                    {
                        int Add;
                        do
                        {
                            if (Src >= SrcEnd)
                                return false;
                            Add = Source[Src++];
                            MatchLength += Add;
                        } while (Add == 255);
                    }
                    MatchLength += 4;
                    if (Dst + MatchLength > DstEnd)
                        return false;
                    int Match = Dst - Offset;
                    for (int I = 0; I < MatchLength; I++)
                        Destination[Dst++] = Destination[Match++];
                }
                return Dst == DstEnd;
            }
            catch
            {
                return false;
            }
        }

        // ---------------------------------------------------------------- header
        public static bool TryParseHeader(byte[] Data, int BlockNumber, out HeaderInfo Info)
        {
            Info = null;
            long Off = (long)BlockNumber * BlockSize;
            if ((BlockNumber < 0) || (Off < 0) || (Off + BlockSize > Data.Length))
                return false;
            int O = checked((int)Off);
            for (int I = 0; I < Signature.Length; I++)
                if (Data[O + I] != Signature[I])
                    return false;
            if (ReadLe64(Data, O + 8) != Version)
                return false;
            ulong Size = ReadLe64(Data, O + 32);
            ulong Generation = ReadLe64(Data, O + 40);
            if ((Size == 0) || ((Size % BlockSize) != 0))
                return false;
            BlockPtr Tree = ReadPtr(Data, O + 48);
            BlockPtr Alloc = ReadPtr(Data, O + 64);
            BlockPtr Release = ReadPtr(Data, O + 3152);
            if (Tree.IsNull || Alloc.IsNull)
                return false;
            ulong Hash = SeaHash(Data, O, 4072);
            if (ReadLe64(Data, O + 4088) != Hash)
                return false;
            // Unencrypted headers store the first 8 hash bytes at 4072 followed by zeros.
            for (int I = 0; I < 8; I++)
            {
                if (Data[O + 4072 + I] != (byte)(Hash >> (8 * I)))
                    return false;
            }
            for (int I = 8; I < 16; I++)
                if (Data[O + 4072 + I] != 0)
                    return false;
            var Result = new HeaderInfo
            {
                HeaderRingBlock = BlockNumber,
                Size = Size,
                Generation = Generation,
                Tree = Tree,
                Alloc = Alloc,
                Release = Release
            };
            Buffer.BlockCopy(Data, O + 16, Result.Uuid, 0, 16);
            Info = Result;
            return true;
        }

        public static bool TryFindVolume(byte[] Data, out HeaderInfo Header)
        {
            Header = null;
            if ((Data == null) || (Data.Length < BlockSize))
                return false;
            int DiskBlocks = Data.Length / BlockSize;
            int ScanBlocks = Math.Min(DiskBlocks, 65536);
            int FirstValid = -1;
            HeaderInfo FirstHeader = null;
            for (int B = 0; B < ScanBlocks; B++)
            {
                if (TryParseHeader(Data, B, out HeaderInfo H))
                {
                    FirstValid = B;
                    FirstHeader = H;
                    break;
                }
            }
            if (FirstValid < 0)
                return false;
            ulong Slot = FirstHeader.Generation % HeaderRingBlocks;
            if ((ulong)FirstValid < Slot)
                return false;
            int Base = FirstValid - (int)Slot;
            HeaderInfo Best = null;
            for (int I = 0; I < HeaderRingBlocks; I++)
            {
                int B = Base + I;
                if (B >= DiskBlocks)
                    break;
                if (TryParseHeader(Data, B, out HeaderInfo H))
                {
                    if ((Best == null) || (H.Generation > Best.Generation))
                    {
                        Best = H;
                        Best.HeaderRingBlock = B;
                    }
                }
            }
            if (Best == null)
                return false;
            ulong TotalBlocks = Best.Size / BlockSize;
            if ((TotalBlocks < 260) || ((ulong)Base + TotalBlocks > (ulong)DiskBlocks))
                return false;
            Best.BaseBlock = Base;
            if (Best.Tree.Index >= TotalBlocks || Best.Alloc.Index >= TotalBlocks)
                return false;
            if (Best.Tree.Level != 0 || Best.Tree.DecompLevel != 0)
                return false;
            long TreeOffset = ((long)Base + (long)Best.Tree.Index) * BlockSize;
            if ((TreeOffset < 0) || (TreeOffset + BlockSize > Data.Length))
                return false;
            if (SeaHash(Data, checked((int)TreeOffset), BlockSize) != Best.Tree.Hash)
                return false;
            Header = Best;
            return true;
        }

        public static bool IsRedoxFs(byte[] Data) => TryFindVolume(Data, out _);

        public static void SealHeader(byte[] Header, bool Unencrypted = true)
        {
            ulong Hash = SeaHash(Header, 0, 4072);
            if (Unencrypted)
            {
                for (int I = 0; I < 8; I++)
                    Header[4072 + I] = (byte)(Hash >> (8 * I));
                for (int I = 8; I < 16; I++)
                    Header[4072 + I] = 0;
            }
            WriteLe64(Header, 4088, Hash);
        }
    }
}
