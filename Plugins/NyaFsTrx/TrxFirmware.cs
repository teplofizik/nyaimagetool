using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsTrx
{
    public enum TrxPartKind
    {
        Unknown,
        Kernel,
        RootFs
    }

    public sealed class TrxPart
    {
        public readonly string Name;
        public readonly int Offset;
        public readonly int Size;
        public readonly TrxPartKind Kind;

        public TrxPart(string Name, int Offset, int Size, TrxPartKind Kind)
        {
            this.Name = Name;
            this.Offset = Offset;
            this.Size = Size;
            this.Kind = Kind;
        }

        public bool IsKernel => Kind == TrxPartKind.Kernel;
        public bool IsRootFs => Kind == TrxPartKind.RootFs;
    }

    /// <summary>
    /// Broadcom TRX container (`HDR0`), used by ASUS, Linksys, Netgear and many
    /// other Broadcom/MIPS router firmwares.
    ///
    /// Layout (little-endian):
    ///   0x00 magic "HDR0"
    ///   0x04 total length
    ///   0x08 CRC32
    ///   0x0C flags (u16) + version (u16)
    ///   0x10 offset[0]
    ///   0x14 offset[1]
    ///   0x18 offset[2]
    ///
    /// Each non-zero offset starts a partition; it ends at the next offset or at
    /// the total length. Usually offset[0] is a compressed kernel and offset[1]
    /// (or offset[2]) is a SquashFS/CramFS rootfs.
    /// </summary>
    public sealed class TrxFirmware
    {
        public const uint Magic = 0x30524448; // "HDR0" little-endian
        public const int HeaderSize = 28;

        private static readonly byte[] GzipMagic = { 0x1F, 0x8B };
        private static readonly byte[] XzMagic = { 0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00 };
        private static readonly byte[] LzmaMagic = { 0x5D, 0x00, 0x00 };
        private static readonly byte[] Lz4Magic = { 0x04, 0x22, 0x4D, 0x18 };
        private static readonly byte[] ZstdMagic = { 0x28, 0xB5, 0x2F, 0xFD };
        private static readonly byte[] UImageMagic = { 0x27, 0x05, 0x19, 0x56 };
        private static readonly byte[] DtbMagic = { 0xD0, 0x0D, 0xFE, 0xED };
        private static readonly byte[] SqshLeMagic = Encoding.ASCII.GetBytes("hsqs");
        private static readonly byte[] SqshBeMagic = Encoding.ASCII.GetBytes("sqsh");
        private static readonly byte[] Sqsh3BeLzmaMagic = Encoding.ASCII.GetBytes("qshs");
        private static readonly byte[] Sqsh3BeLzmaMagic2 = Encoding.ASCII.GetBytes("shsq");
        private static readonly byte[] CramFsMagic = { 0x45, 0x3D, 0xCD, 0x28 };
        private static readonly byte[] RomFsMagic = Encoding.ASCII.GetBytes("-rom1fs-");

        public readonly bool Correct;
        public readonly byte[] Raw;
        public readonly uint Length;
        public readonly uint Crc32;
        public readonly ushort Flags;
        public readonly ushort Version;
        public readonly TrxPart[] Parts;
        public readonly string AsusProduct;
        public readonly string AsusVersion;

        private TrxFirmware(byte[] Raw, uint Length, uint Crc32, ushort Flags, ushort Version,
            TrxPart[] Parts, string AsusProduct, string AsusVersion)
        {
            this.Raw = Raw;
            this.Length = Length;
            this.Crc32 = Crc32;
            this.Flags = Flags;
            this.Version = Version;
            this.Parts = Parts;
            this.AsusProduct = AsusProduct;
            this.AsusVersion = AsusVersion;
            Correct = true;
        }

        public bool HasKernel => Array.Exists(Parts, P => P.IsKernel);
        public bool HasRootFs => Array.Exists(Parts, P => P.IsRootFs);

        public TrxPart RootFs
        {
            get
            {
                foreach (var Part in Parts)
                    if (Part.IsRootFs)
                        return Part;
                return null;
            }
        }

        public static TrxFirmware TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < HeaderSize))
                return null;

            if (ReadLe32(Data, 0) != Magic)
                return null;

            var Length = ReadLe32(Data, 4);
            if ((Length < HeaderSize) || (Length > Data.Length))
                return null;

            var Offsets = new[] { ReadLe32(Data, 16), ReadLe32(Data, 20), ReadLe32(Data, 24) };
            var NonZero = new List<uint>();
            foreach (var Offset in Offsets)
            {
                if (Offset == 0)
                    continue;
                if ((Offset < HeaderSize) || (Offset >= Length))
                    return null;
                if ((NonZero.Count > 0) && (Offset <= NonZero[NonZero.Count - 1]))
                    return null;
                NonZero.Add(Offset);
            }

            if (NonZero.Count == 0)
                return null;

            var Parts = new List<TrxPart>();
            var UsedNames = new HashSet<string>();
            for (var I = 0; I < NonZero.Count; I++)
            {
                var Offset = (int)NonZero[I];
                var End = (I + 1 < NonZero.Count) ? (int)NonZero[I + 1] : (int)Length;
                var Size = End - Offset;
                if (Size <= 0)
                    return null;

                var Kind = Classify(Data, Offset, Size);
                var BaseName = NameFor(Kind, I);
                var Name = BaseName;
                var Suffix = 2;
                while (!UsedNames.Add(Name))
                    Name = BaseName + Suffix++;

                Parts.Add(new TrxPart(Name, Offset, Size, Kind));
            }

            var Crc32 = ReadLe32(Data, 8);
            var Flags = ReadLe16(Data, 12);
            var Version = ReadLe16(Data, 14);

            ReadAsusFooter(Data, (int)Length, out var AsusProduct, out var AsusVersion);

            return new TrxFirmware(Data, Length, Crc32, Flags, Version,
                Parts.ToArray(), AsusProduct, AsusVersion);
        }

        private static void ReadAsusFooter(byte[] Data, int Length, out string Product, out string Version)
        {
            Product = null;
            Version = null;

            const int FooterSize = 64;
            var Offset = Length - FooterSize;
            if ((Offset < HeaderSize) || (Offset + FooterSize > Data.Length))
                return;

            for (var I = 32; I < FooterSize; I++)
                if (Data[Offset + I] != 0)
                    return;

            var PackedVersion = new[] { Data[Offset], Data[Offset + 1], Data[Offset + 2], Data[Offset + 3] };
            foreach (var Value in PackedVersion)
                if (Value > 99)
                    return;

            var Prod = Encoding.ASCII.GetString(Data, Offset + 4, 12).Trim();
            if ((Prod.Length == 0) || !IsPrintable(Prod))
                return;

            Product = Prod;
            Version = $"{PackedVersion[0]}.{PackedVersion[1]}.{PackedVersion[2]}.{PackedVersion[3]}";
        }

        private static bool IsPrintable(string Value)
        {
            foreach (var C in Value)
                if ((C < 0x20) || (C > 0x7E))
                    return false;
            return true;
        }

        private static TrxPartKind Classify(byte[] Data, int Offset, int Size)
        {
            if (MatchAt(Data, Offset, SqshLeMagic) || MatchAt(Data, Offset, SqshBeMagic) ||
                MatchAt(Data, Offset, Sqsh3BeLzmaMagic) || MatchAt(Data, Offset, Sqsh3BeLzmaMagic2) ||
                MatchAt(Data, Offset, CramFsMagic) || MatchAt(Data, Offset, RomFsMagic))
                return TrxPartKind.RootFs;

            if (MatchAt(Data, Offset, GzipMagic) || MatchAt(Data, Offset, XzMagic) ||
                MatchAt(Data, Offset, LzmaMagic) || MatchAt(Data, Offset, Lz4Magic) ||
                MatchAt(Data, Offset, ZstdMagic) || MatchAt(Data, Offset, UImageMagic) ||
                MatchAt(Data, Offset, DtbMagic))
                return TrxPartKind.Kernel;

            return TrxPartKind.Unknown;
        }

        private static string NameFor(TrxPartKind Kind, int Index)
        {
            switch (Kind)
            {
                case TrxPartKind.RootFs: return "rootfs";
                case TrxPartKind.Kernel: return "kernel";
                default: return "part" + (Index + 1);
            }
        }

        private static bool MatchAt(byte[] Data, int Offset, byte[] Value)
        {
            if ((Offset < 0) || (Offset + Value.Length > Data.Length))
                return false;
            for (var I = 0; I < Value.Length; I++)
                if (Data[Offset + I] != Value[I])
                    return false;
            return true;
        }

        private static ushort ReadLe16(byte[] Data, int Offset) =>
            (ushort)(Data[Offset] | (Data[Offset + 1] << 8));

        private static uint ReadLe32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));
    }
}
