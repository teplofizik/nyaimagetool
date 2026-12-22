using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// On-disk constants and helpers shared by the Amiga Smart File System
    /// (SFS\0) and AmigaOS 4 / MorphOS SFS\2 reader and writer.
    /// </summary>
    internal static class SfsFormat
    {
        public const uint IdSfs0 = 0x53465300;      // SFS\0
        public const uint IdSfs2 = 0x53465302;      // SFS\2

        public const uint ObjcId = 0x4F424A43;      // OBJC
        public const uint BndcId = 0x424E4443;      // BNDC
        public const uint HtabId = 0x48544142;      // HTAB
        public const uint SlnkId = 0x534C4E4B;      // SLNK
        public const uint AdmcId = 0x41444D43;      // ADMC
        public const uint NodcId = 0x4E444320;      // NDC 
        public const uint BtmpId = 0x42544D50;      // BTMP
        public const uint TrokId = 0x54524F4B;      // TROK
        public const uint TrfaId = 0x54524641;      // TRFA
        public const uint TrstId = 0x54525354;      // TRST

        public const byte OtypeHidden = 0x01;
        public const byte OtypeUndeletable = 0x02;
        public const byte OtypeQuickDir = 0x04;
        public const byte OtypeRingList = 0x08;
        public const byte OtypeHardLink = 0x20;
        public const byte OtypeLink = 0x40;
        public const byte OtypeDir = 0x80;

        public const byte RootBitCaseSensitive = 0x80;
        public const byte RootBitRecycled = 0x40;

        public const uint RootNode = 1;
        public const uint RecycledNode = 2;
        public const uint ReservedNode = 0xFFFFFFFF;
        public const uint FirstUserNode = 7;

        public const int RootInfoSize = 36;
        public const int ObjcFirst = 24;
        public const int AdminArea = 32;
        public const int DataReserve = 8;
        public const int MaxNameLength = 107;
        public const int MaxCommentLength = 79;
        public const int MaxChain = 1_000_000;
        public const int RootBlockHeaderSize = 12;
        public const int BTreeHeaderSize = 16;
        public const int NodeTreeHeaderSize = 20;
        public const int AdminHeaderSize = 24;

        public const long AmigaEpochOffset = 2922L * 86400L;
        public const uint MaxExtentBlocksSfs0 = 0xFFFF;
        public const uint MaxExtentBlocksSfs2 = 0x7FFFFFFF;
        public const ulong MaxFileSizeSfs0 = 0xFFFFFFFDu;
        public const ulong MaxFileSizeSfs2 = (1UL << 48) - 1UL;

        internal sealed class Variant
        {
            public bool IsSfs2;
            public uint RootId => IsSfs2 ? IdSfs2 : IdSfs0;
            public ushort Version => (ushort)(IsSfs2 ? 4 : 3);
            public uint ChecksumK => IsSfs2 ? 2u : 1u;
            public int RecordHeaderSize => IsSfs2 ? 27 : 25;
            public int DateOffset => IsSfs2 ? 22 : 20;
            public int BitsOffset => IsSfs2 ? 26 : 24;
            public int ExtentLeafSize => IsSfs2 ? 16 : 14;
            public uint MaxExtentBlocks => IsSfs2 ? MaxExtentBlocksSfs2 : MaxExtentBlocksSfs0;
            public ulong MaxFileSize => IsSfs2 ? MaxFileSizeSfs2 : MaxFileSizeSfs0;

            public int NodeShift(int BlockSize)
            {
                if (IsSfs2)
                    return 1;
                int Log = 0;
                while ((1 << (Log + 1)) <= BlockSize)
                    Log++;
                // SFS\0 uses log2(blocksize) - 5; blocksize is at least 512.
                return Log - 5;
            }
        }

        private static readonly Variant Sfs0Variant = new Variant { IsSfs2 = false };
        private static readonly Variant Sfs2Variant = new Variant { IsSfs2 = true };

        public static Variant GetVariant(bool Sfs2) => Sfs2 ? Sfs2Variant : Sfs0Variant;

        public static ushort ReadBe16(byte[] Data, int Offset) =>
            (ushort)((Data[Offset] << 8) | Data[Offset + 1]);

        public static uint ReadBe32(byte[] Data, int Offset) =>
            ((uint)Data[Offset] << 24) | ((uint)Data[Offset + 1] << 16) |
            ((uint)Data[Offset + 2] << 8) | Data[Offset + 3];

        public static ulong ReadBe64(byte[] Data, int Offset) =>
            ((ulong)ReadBe32(Data, Offset) << 32) | ReadBe32(Data, Offset + 4);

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

        public static void WriteBe64(byte[] Data, int Offset, ulong Value)
        {
            WriteBe32(Data, Offset, (uint)(Value >> 32));
            WriteBe32(Data, Offset + 4, (uint)Value);
        }

        public static string DecodeLatin1(byte[] Data, int Offset, int Length)
        {
            var Sb = new StringBuilder(Length);
            for (int I = 0; I < Length; I++)
                Sb.Append((char)Data[Offset + I]);
            return Sb.ToString();
        }

        public static string DecodeLatin1(byte[] Data)
        {
            return DecodeLatin1(Data, 0, Data.Length);
        }

        public static byte[] EncodeLatin1(string Text, bool AllowUtf8Fallback = false)
        {
            if (Text == null)
                return Array.Empty<byte>();
            var Result = new byte[Text.Length];
            for (int I = 0; I < Text.Length; I++)
            {
                char C = Text[I];
                if (C <= 0xFF)
                    Result[I] = (byte)C;
                else if (AllowUtf8Fallback)
                {
                    string Fallback = Text.Substring(I);
                    byte[] Utf8 = Encoding.UTF8.GetBytes(Fallback);
                    byte[] Combined = new byte[I + Utf8.Length];
                    Array.Copy(Result, Combined, I);
                    Array.Copy(Utf8, 0, Combined, I, Utf8.Length);
                    return Combined;
                }
                else
                    throw new InvalidOperationException("SFS: name contains a character outside Latin-1");
            }
            return Result;
        }

        public static bool IsValidName(byte[] Name)
        {
            if ((Name == null) || (Name.Length == 0) || (Name.Length > MaxNameLength))
                return false;
            if ((Name.Length == 1) && (Name[0] == (byte)'.'))
                return false;
            if ((Name.Length == 2) && (Name[0] == (byte)'.') && (Name[1] == (byte)'.'))
                return false;
            foreach (byte B in Name)
            {
                if ((B < 0x20) || (B == (byte)'/') || (B == (byte)':'))
                    return false;
            }
            return true;
        }

        public static byte UpperByte(byte C, bool CaseSensitive)
        {
            if (CaseSensitive)
                return C;
            if ((C >= (byte)'a') && (C <= (byte)'z'))
                return (byte)(C - 0x20);
            if ((C >= 0xE0) && (C <= 0xFE) && (C != 0xF7))
                return (byte)(C - 0x20);
            return C;
        }

        public static ushort HashName(byte[] Name, bool CaseSensitive)
        {
            if (Name == null)
                return 0;
            uint H = 0;
            int Len = 0;
            while ((Len < Name.Length) && (Name[Len] != (byte)'/'))
                Len++;
            H = (uint)Len;
            for (int I = 0; I < Len; I++)
                H = (H * 13u + UpperByte(Name[I], CaseSensitive)) & 0xFFFFu;
            return (ushort)H;
        }

        public static bool NameEquals(byte[] Left, byte[] Right, bool CaseSensitive)
        {
            if ((Left == null) || (Right == null) || (Left.Length != Right.Length))
                return false;
            for (int I = 0; I < Left.Length; I++)
                if (UpperByte(Left[I], CaseSensitive) != UpperByte(Right[I], CaseSensitive))
                    return false;
            return true;
        }

        public static uint LongSum(byte[] Data, int Offset, int Length)
        {
            uint Sum = 0;
            for (int I = 0; I + 3 < Length; I += 4)
                Sum = unchecked(Sum + ReadBe32(Data, Offset + I));
            return Sum;
        }

        public static bool ChecksumValid(byte[] Data, int Offset, int BlockSize, bool Sfs2)
        {
            if ((BlockSize < 12) || ((BlockSize & 3) != 0) || (Offset < 0) ||
                (Offset + BlockSize > Data.Length))
                return false;
            uint Sum = LongSum(Data, Offset, BlockSize);
            uint K = Sfs2 ? 2u : 1u;
            return unchecked(Sum + K) == 0;
        }

        public static void SealBlock(byte[] Data, int Offset, int BlockSize, bool Sfs2)
        {
            WriteBe32(Data, Offset + 4, 0);
            uint Sum = LongSum(Data, Offset, BlockSize);
            uint K = Sfs2 ? 2u : 1u;
            WriteBe32(Data, Offset + 4, unchecked(0u - (Sum + K)));
        }

        public static void SealBlock(byte[] Block, bool Sfs2)
        {
            SealBlock(Block, 0, Block.Length, Sfs2);
        }

        public static bool VerifyBlock(byte[] Data, int Offset, int BlockSize, uint ExpectedId,
            uint ExpectedOwnBlock, bool Sfs2)
        {
            if ((BlockSize < 12) || ((BlockSize & 3) != 0) || (Offset < 0) ||
                (Offset + BlockSize > Data.Length))
                return false;
            if (ReadBe32(Data, Offset) != ExpectedId)
                return false;
            if (ReadBe32(Data, Offset + 8) != ExpectedOwnBlock)
                return false;
            return ChecksumValid(Data, Offset, BlockSize, Sfs2);
        }

        public static DateTime AmigaSecondsToDateTime(uint Seconds)
        {
            try
            {
                long Unix = checked(AmigaEpochOffset + Seconds);
                return DateTimeOffset.FromUnixTimeSeconds(Unix).UtcDateTime;
            }
            catch
            {
                return DateTime.MinValue;
            }
        }

        public static uint DateTimeToAmigaSeconds(DateTime Time)
        {
            if (Time == DateTime.MinValue)
                return 0;
            DateTime Utc;
            if (Time.Kind == DateTimeKind.Utc)
                Utc = Time;
            else if (Time.Kind == DateTimeKind.Local)
                Utc = Time.ToUniversalTime();
            else
                Utc = DateTime.SpecifyKind(Time, DateTimeKind.Utc);
            long Seconds;
            try
            {
                Seconds = new DateTimeOffset(Utc).ToUnixTimeSeconds();
            }
            catch
            {
                return 0;
            }
            long Amiga = Seconds - AmigaEpochOffset;
            if (Amiga <= 0)
                return 0;
            if (Amiga > UInt32.MaxValue)
                return UInt32.MaxValue;
            return (uint)Amiga;
        }

        public static uint ProtectionToPerm(uint StoredProtection, bool IsDirectory = false)
        {
            byte Protection = (byte)((StoredProtection ^ 0x0Fu) & 0xFFu);
            return ProtectionToPermRaw(Protection, IsDirectory);
        }

        public static uint ProtectionToPermRaw(byte Protection, bool IsDirectory = false)
        {
            uint Perm = 0;
            if ((Protection & 0x08) == 0)
                Perm |= 0x124u; // read
            if ((Protection & 0x04) == 0)
                Perm |= 0x092u; // write
            if ((Protection & 0x02) == 0)
                Perm |= 0x049u; // execute
            return Perm;
        }

        public static byte PermToProtectionRaw(uint Perm)
        {
            byte Protection = 0x0F;
            if ((Perm & 0x124u) != 0)
                Protection &= unchecked((byte)~0x08);
            if ((Perm & 0x092u) != 0)
            {
                Protection &= unchecked((byte)~0x04);
                Protection &= unchecked((byte)~0x01);
            }
            if ((Perm & 0x049u) != 0)
                Protection &= unchecked((byte)~0x02);
            return Protection;
        }

        public static uint StoredProtectionFromPerm(uint Perm)
        {
            return (uint)(PermToProtectionRaw(Perm) ^ 0x0F);
        }

        public static bool IsPowerOfTwo(uint Value) => (Value != 0) && ((Value & (Value - 1)) == 0);

        private static int BitmapCount(int TotalBlocks, int BlockSize)
        {
            long BitsPerBitmap = (long)(BlockSize - 12) * 8;
            return (int)((TotalBlocks + BitsPerBitmap - 1) / BitsPerBitmap);
        }

        private static bool ValidateRootAt(byte[] Data, long Offset, Variant V, out uint TotalBlocks,
            out int BlockSize)
        {
            TotalBlocks = 0;
            BlockSize = 0;
            if ((Offset < 0) || (Offset + 512 > Data.Length))
                return false;
            if (ReadBe32(Data, checked((int)Offset)) != V.RootId)
                return false;
            if (ReadBe16(Data, checked((int)Offset + 12)) != V.Version)
                return false;
            TotalBlocks = ReadBe32(Data, checked((int)Offset + 48));
            BlockSize = checked((int)ReadBe32(Data, checked((int)Offset + 52)));
            if ((TotalBlocks < 4) || (BlockSize < 512) || (BlockSize > 32768) ||
                !IsPowerOfTwo((uint)BlockSize))
                return false;
            long VolumeBytes = (long)TotalBlocks * BlockSize;
            if ((long)Offset + VolumeBytes > Data.Length)
                return false;
            bool PrimaryValid = VerifyBlock(Data, checked((int)Offset), BlockSize, V.RootId, 0, V.IsSfs2);
            long LastOffset = Offset + (long)(TotalBlocks - 1) * BlockSize;
            bool SecondaryValid = (LastOffset + BlockSize <= Data.Length) &&
                VerifyBlock(Data, checked((int)LastOffset), BlockSize, V.RootId, TotalBlocks - 1, V.IsSfs2);
            if (!PrimaryValid && !SecondaryValid)
                return false;
            long Selected = PrimaryValid ? Offset : LastOffset;
            if ((ReadBe32(Data, checked((int)Selected)) != V.RootId) ||
                (ReadBe16(Data, checked((int)Selected + 12)) != V.Version))
                return false;
            // A real SFS volume always has a readable root object container.
            uint RootContainer = ReadBe32(Data, checked((int)Selected + 104));
            if ((RootContainer >= TotalBlocks) || (RootContainer == 0))
                return false;
            long RcOffset = Offset + (long)RootContainer * BlockSize;
            if (!VerifyBlock(Data, checked((int)RcOffset), BlockSize, ObjcId, RootContainer, V.IsSfs2))
                return false;
            return true;
        }

        public static bool TryFindVolume(byte[] Data, bool? ExpectSfs2, out long Offset, out long Length,
            out bool IsSfs2)
        {
            Offset = 0;
            Length = 0;
            IsSfs2 = false;
            if ((Data == null) || (Data.Length < 1024))
                return false;

            Variant[] Candidates = ExpectSfs2.HasValue
                ? new[] { GetVariant(ExpectSfs2.Value) }
                : new[] { Sfs0Variant, Sfs2Variant };

            // Raw partition image at offset 0.
            foreach (Variant V in Candidates)
            {
                if (ValidateRootAt(Data, 0, V, out uint Total, out int Bs))
                {
                    Offset = 0;
                    Length = (long)Total * Bs;
                    IsSfs2 = V.IsSfs2;
                    return true;
                }
            }

            // Amiga Rigid Disk Block container: inspect partitions.
            if (AmigaRdb.TryParse(Data, out var Parts))
            {
                foreach (Variant V in Candidates)
                {
                    foreach (var Part in Parts)
                    {
                        if ((Part.Offset < 0) || ((ulong)Part.Offset + 512UL > (ulong)Data.Length))
                            continue;
                        if ((Part.DosType >= 0x53465300u) && (Part.DosType <= 0x5346530Fu) &&
                            (Part.DosType != V.RootId))
                            continue;
                        if (ValidateRootAt(Data, Part.Offset, V, out uint Total, out int Bs))
                        {
                            Offset = Part.Offset;
                            Length = (long)Total * Bs;
                            if ((Part.Length > 0) && (Length > Part.Length))
                                Length = Part.Length;
                            IsSfs2 = V.IsSfs2;
                            return true;
                        }
                    }
                }
            }
            return false;
        }

        public static bool IsSfs0(byte[] Data) => TryFindVolume(Data, false, out _, out _, out _);

        public static bool IsSfs2(byte[] Data) => TryFindVolume(Data, true, out _, out _, out _);

        /// <summary>Builds a packed SFS object record.</summary>
        public static byte[] BuildRecord(Variant V, byte[] Name, byte[] Comment, uint NodeId,
            uint ProtectionStored, uint Data, ulong Size, uint Date, byte Bits, ushort Uid, ushort Gid,
            bool IsDirectory)
        {
            byte[] CommentBytes = Comment ?? Array.Empty<byte>();
            if (CommentBytes.Length > MaxCommentLength)
                CommentBytes = CommentBytes.AsSpan(0, MaxCommentLength).ToArray();
            int Fixed = V.RecordHeaderSize;
            int Len = Fixed + Name.Length + 1 + CommentBytes.Length + 1;
            if ((Len & 1) != 0)
                Len++;
            byte[] Rec = new byte[Len];
            WriteBe16(Rec, 0, Uid);
            WriteBe16(Rec, 2, Gid);
            WriteBe32(Rec, 4, NodeId);
            WriteBe32(Rec, 8, ProtectionStored);
            WriteBe32(Rec, 12, Data);
            if (IsDirectory)
            {
                WriteBe32(Rec, 16, (uint)Size);
                if (V.IsSfs2)
                {
                    Rec[20] = 0;
                    Rec[21] = 0;
                }
            }
            else if (V.IsSfs2)
            {
                WriteBe16(Rec, 16, (uint)(Size >> 32));
                WriteBe32(Rec, 18, (uint)Size);
            }
            else
            {
                WriteBe32(Rec, 16, (uint)Size);
            }
            WriteBe32(Rec, V.DateOffset, Date);
            Rec[V.BitsOffset] = Bits;
            Buffer.BlockCopy(Name, 0, Rec, Fixed, Name.Length);
            Rec[Fixed + Name.Length] = 0;
            Buffer.BlockCopy(CommentBytes, 0, Rec, Fixed + Name.Length + 1, CommentBytes.Length);
            Rec[Fixed + Name.Length + 1 + CommentBytes.Length] = 0;
            return Rec;
        }

        public static uint BitsDirectoryOrFile(bool IsDirectory) => IsDirectory ? OtypeDir : (byte)0;
    }
}
