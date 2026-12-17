using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Security.Cryptography;

namespace NyaFsUboot
{
    public sealed class Imx8ImageEntry
    {
        public int ContainerIndex;
        public int Index;
        public uint Offset;
        public uint Size;
        public ulong Dst;
        public ulong Entry;
        public uint HabFlags;
        public uint Meta;
        public byte[] Hash;
        public byte[] IV;
        public long AbsoluteOffset;
        public int Type;
        public int CoreId;
        public string Label;
        public int HashAlgorithm;
        public bool HashValid;

        public string ImageName => $"c{ContainerIndex}_i{Index}_{Label}.bin";
    }

    public sealed class Imx8Container
    {
        public int Index;
        public long Offset;
        public int Version;
        public int Length;
        public uint Flags;
        public int SwVersion;
        public int FuseVersion;
        public int NumImages;
        public int SigBlkOffset;
        public int SigBlkVersion;
        public int SigBlkLength;
        public int SigBlkTag;
        public List<Imx8ImageEntry> Images = new List<Imx8ImageEntry>();
    }

    /// <summary>
    /// NXP i.MX8QM/QXP Boot Container format (U-Boot `mkimage -T imx8image`):
    /// one or two serialized flash_header_v3_t containers (tag 0x87) with
    /// boot_img_t entries (offset/size/dst/entry/hab_flags/meta/hash/iv).
    /// </summary>
    public sealed class Imx8Image
    {
        public const long MaxParseSize = 128L * 1024 * 1024;
        public const int BootImageSize = 128;
        public const int SigHeaderSize = 16;
        public const int HeaderMinSize = 16;

        public readonly bool Correct;
        public readonly List<Imx8Container> Containers;

        private Imx8Image(bool Correct, List<Imx8Container> Containers)
        {
            this.Correct = Correct;
            this.Containers = Containers;
        }

        public static bool LooksLike(byte[] Prefix, long TotalLength)
        {
            if ((Prefix == null) || (Prefix.Length < HeaderMinSize) || (TotalLength < HeaderMinSize))
                return false;
            if ((Prefix[3] != 0x87) || ((Prefix[0] != 0) && (Prefix[0] != 2)))
                return false;
            int Length = BinaryPrimitives.ReadUInt16LittleEndian(Prefix.AsSpan(1, 2));
            int NumImages = Prefix[11];
            if ((NumImages < 1) || (NumImages > 6))
                return false;
            if (Length != 16 + NumImages * BootImageSize + SigHeaderSize)
                return false;
            if (Prefix.Length < Length)
                return false;
            int SigOffset = BinaryPrimitives.ReadUInt16LittleEndian(Prefix.AsSpan(12, 2));
            if ((SigOffset != 16 + NumImages * BootImageSize) ||
                (Prefix[SigOffset + 3] != 0x90))
                return false;
            for (int I = 0; I < NumImages; I++)
            {
                int Pos = 16 + I * BootImageSize;
                uint ImageOffset = BinaryPrimitives.ReadUInt32LittleEndian(Prefix.AsSpan(Pos, 4));
                uint ImageSize = BinaryPrimitives.ReadUInt32LittleEndian(Prefix.AsSpan(Pos + 4, 4));
                if ((ImageSize > 0) && ((long)ImageOffset + ImageSize > TotalLength))
                    return false;
            }
            return true;
        }

        public static Imx8Image TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < HeaderMinSize) || (Data.Length > MaxParseSize))
                return null;

            var List = new List<Imx8Container>();
            long Cursor = 0;
            while ((Cursor + HeaderMinSize <= Data.Length) && (List.Count < 8))
            {
                if (!TryParseContainer(Data, Cursor, List.Count, out var Container))
                    break;
                List.Add(Container);
                int Padding = (Container.Version == 2) ? 0x4000 : 0x400;
                long Span = ((long)Container.Length + Padding - 1) / Padding * Padding;
                if (Span <= 0)
                    break;
                Cursor += Span;
            }
            if (List.Count == 0)
                return null;
            return new Imx8Image(true, List);
        }

        private static bool TryParseContainer(byte[] Data, long Start, int ContainerIndex,
            out Imx8Container Container)
        {
            Container = null;
            if ((Start < 0) || (Start + HeaderMinSize > Data.Length))
                return false;
            int Version = Data[Start];
            int Length = BinaryPrimitives.ReadUInt16LittleEndian(Data.AsSpan((int)Start + 1, 2));
            int Tag = Data[Start + 3];
            if ((Tag != 0x87) || ((Version != 0) && (Version != 2)))
                return false;
            uint Flags = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan((int)Start + 4, 4));
            int SwVersion = BinaryPrimitives.ReadUInt16LittleEndian(Data.AsSpan((int)Start + 8, 2));
            int FuseVersion = Data[Start + 10];
            int NumImages = Data[Start + 11];
            int SigOffset = BinaryPrimitives.ReadUInt16LittleEndian(Data.AsSpan((int)Start + 12, 2));
            if ((NumImages < 1) || (NumImages > 6))
                return false;
            int ExpectedLength = 16 + NumImages * BootImageSize + SigHeaderSize;
            if ((Length != ExpectedLength) || (Start + Length > Data.Length))
                return false;
            if (SigOffset != 16 + NumImages * BootImageSize)
                return false;
            long SigPos = Start + SigOffset;
            if ((SigPos + SigHeaderSize > Data.Length) || (Data[SigPos + 3] != 0x90))
                return false;

            var C = new Imx8Container
            {
                Index = ContainerIndex,
                Offset = Start,
                Version = Version,
                Length = Length,
                Flags = Flags,
                SwVersion = SwVersion,
                FuseVersion = FuseVersion,
                NumImages = NumImages,
                SigBlkOffset = SigOffset,
                SigBlkVersion = Data[SigPos],
                SigBlkLength = BinaryPrimitives.ReadUInt16LittleEndian(Data.AsSpan((int)SigPos + 1, 2)),
                SigBlkTag = Data[SigPos + 3]
            };

            for (int I = 0; I < NumImages; I++)
            {
                int Pos = (int)Start + 16 + I * BootImageSize;
                uint Offset = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(Pos, 4));
                uint Size = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(Pos + 4, 4));
                ulong Dst = BinaryPrimitives.ReadUInt64LittleEndian(Data.AsSpan(Pos + 8, 8));
                ulong Entry = BinaryPrimitives.ReadUInt64LittleEndian(Data.AsSpan(Pos + 16, 8));
                uint HabFlags = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(Pos + 24, 4));
                uint Meta = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(Pos + 28, 4));
                var Hash = new byte[64];
                var IV = new byte[32];
                Array.Copy(Data, Pos + 32, Hash, 0, 64);
                Array.Copy(Data, Pos + 96, IV, 0, 32);
                long Abs = Start + Offset;
                if (Size > 0)
                {
                    if ((Abs < 0) || (Abs > Data.Length) || ((long)Size > Data.Length - Abs))
                        return false;
                }
                int Type = (int)(HabFlags & 0x0F);
                int CoreId = (int)((HabFlags >> 4) & 0xF);
                int HashCode = (int)((HabFlags >> 8) & 0x3);
                int HashBits = (HashCode == 2) ? 512 : ((HashCode == 1) ? 384 : 256);
                bool HashOk = false;
                if ((Size > 0) && (HashCode <= 2))
                    HashOk = VerifyHash(Data, (int)Abs, (int)Size, HashBits, Hash);
                else if (Size == 0)
                    HashOk = VerifyHash(Data, 0, 0, 384, Hash);
                C.Images.Add(new Imx8ImageEntry
                {
                    ContainerIndex = ContainerIndex,
                    Index = I,
                    Offset = Offset,
                    Size = Size,
                    Dst = Dst,
                    Entry = Entry,
                    HabFlags = HabFlags,
                    Meta = Meta,
                    Hash = Hash,
                    IV = IV,
                    AbsoluteOffset = Abs,
                    Type = Type,
                    CoreId = CoreId,
                    Label = LabelFor(Type, CoreId),
                    HashAlgorithm = HashBits,
                    HashValid = HashOk
                });
            }
            Container = C;
            return true;
        }

        private static bool VerifyHash(byte[] Data, int Offset, int Length, int Bits, byte[] Stored)
        {
            byte[] Actual;
            var Span = new ReadOnlySpan<byte>(Data, Offset, Length);
            if (Bits == 256)
                Actual = SHA256.HashData(Span);
            else if (Bits == 384)
                Actual = SHA384.HashData(Span);
            else
                Actual = SHA512.HashData(Span);
            int Count = Math.Min(Actual.Length, Stored.Length);
            for (int I = 0; I < Count; I++)
                if (Actual[I] != Stored[I])
                    return false;
            return Count > 0;
        }

        private static string LabelFor(int Type, int CoreId)
        {
            if (Type == 3)
            {
                switch (CoreId)
                {
                    case 1: return "scfw";
                    case 2: return "m4_0";
                    case 3: return "m4_1";
                    case 4: return "ap";
                    case 5: return "a72";
                    case 7: return "m33";
                }
            }
            switch (Type)
            {
                case 1: return "csf";
                case 2: return "scd";
                case 4: return "data";
                case 5: return "dcd";
                case 6: return "seco";
                case 7: return "prov";
                case 8: return "dek";
                case 0x0D: return "v2x_dummy";
                case 0x0E: return "ddr_dummy";
            }
            return $"core{CoreId}_type{Type}";
        }
    }
}
