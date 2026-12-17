using System;
using System.Text;
using System.Text.RegularExpressions;

namespace NyaFsDLink
{
    public enum DLinkVariant
    {
        Unknown,
        Wrgg,
        Wrgn,
        Hdr0,
        Cr6b,
        UImage,
        Honeybee
    }

    /// <summary>
    /// D-Link router firmware containers from ftp.dlink.ru:
    ///  - WRGG (`wrgg..` header, encrypted OEM payload);
    ///  - WRGN (`wrgns01_` header, boot code + SquashFS rootfs);
    ///  - HDR0 (encrypted payload);
    ///  - CR6B (header + SquashFS rootfs);
    ///  - plain uImage + SquashFS (modern DIR-xxx).
    /// Modern images carry a D-Link RU MD5 signature (`00 c0 ff ee`).
    /// </summary>
    public sealed class DLinkFirmware
    {
        private static readonly byte[] UImageMagic = { 0x27, 0x05, 0x19, 0x56 };
        private static readonly byte[] RuMagic = { 0x00, 0xC0, 0xFF, 0xEE };
        private static readonly byte[] SqshLe = Encoding.ASCII.GetBytes("hsqs");
        private static readonly byte[] SqshBe = Encoding.ASCII.GetBytes("sqsh");

        public readonly bool Correct;
        public readonly byte[] Raw;
        public readonly DLinkVariant Variant;
        public readonly string UImageName;
        public readonly string WrggSignature;
        public readonly string WrgnSignature;
        public readonly int RootFsOffset;
        public readonly int RootFsSize;
        public readonly int RootFsBlockSize;
        public readonly int RootFsCompression;
        public readonly int HeaderSize;
        public readonly int PayloadOffset;
        public readonly int PayloadSize;
        public readonly bool Signed;
        public readonly string RuVersion;
        public readonly uint HdrLength;

        private DLinkFirmware(byte[] Raw, DLinkVariant Variant, string UImageName, string WrggSignature,
            string WrgnSignature,
            int RootFsOffset, int RootFsSize, int RootFsBlockSize, int RootFsCompression,
            int HeaderSize, int PayloadOffset, int PayloadSize,
            bool Signed, string RuVersion, uint HdrLength)
        {
            this.Raw = Raw;
            this.Variant = Variant;
            this.UImageName = UImageName;
            this.WrggSignature = WrggSignature;
            this.WrgnSignature = WrgnSignature;
            this.RootFsOffset = RootFsOffset;
            this.RootFsSize = RootFsSize;
            this.RootFsBlockSize = RootFsBlockSize;
            this.RootFsCompression = RootFsCompression;
            this.HeaderSize = HeaderSize;
            this.PayloadOffset = PayloadOffset;
            this.PayloadSize = PayloadSize;
            this.Signed = Signed;
            this.RuVersion = RuVersion;
            this.HdrLength = HdrLength;
            Correct = true;
        }

        public bool HasRootFs => RootFsSize > 0;

        public static DLinkFirmware TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < 0x10000))
                return null;

            DLinkVariant Variant;
            string UImageName = null;
            string WrggSignature = null;
            string WrgnSignature = null;
            uint HdrLength = 0;
            int HeaderSize;
            int ScanStart;

            if (MatchAt(Data, 0, Encoding.ASCII.GetBytes("wrgg")))
            {
                Variant = DLinkVariant.Wrgg;
                WrggSignature = ReadString(Data, 0, 32);
                HeaderSize = 0x50;
                ScanStart = 0x100;
            }
            else if (MatchAt(Data, 0, Encoding.ASCII.GetBytes("wrgn")))
            {
                Variant = DLinkVariant.Wrgn;
                WrgnSignature = ReadString(Data, 0, 32);
                HeaderSize = 0xA0;
                ScanStart = 0xA0;
            }
            else if (MatchAt(Data, 0, Encoding.ASCII.GetBytes("HDR0")))
            {
                Variant = DLinkVariant.Hdr0;
                HdrLength = ReadLe32(Data, 4);
                HeaderSize = 0x20;
                ScanStart = 0x20;
            }
            else if (MatchAt(Data, 0, Encoding.ASCII.GetBytes("cr6b")))
            {
                Variant = DLinkVariant.Cr6b;
                HeaderSize = 0;
                ScanStart = 0x100;
            }
            else if (MatchAt(Data, 0, UImageMagic))
            {
                var Name = ReadString(Data, 32, 32);
                if (String.IsNullOrEmpty(Name) || (Name.IndexOf("DIR_", StringComparison.OrdinalIgnoreCase) < 0))
                    return null;

                Variant = DLinkVariant.UImage;
                UImageName = Name;
                HeaderSize = 0;
                ScanStart = 0x1000;
            }
            else if (TryParseHoneybee(Data, out var HoneybeeHeader, out var HoneybeeName))
            {
                Variant = DLinkVariant.Honeybee;
                UImageName = HoneybeeName;
                HeaderSize = HoneybeeHeader;
                ScanStart = HoneybeeHeader;
            }
            else
            {
                return null;
            }

            var RootFs = FindRootFs(Data, ScanStart);
            if ((Variant == DLinkVariant.UImage || Variant == DLinkVariant.Cr6b ||
                Variant == DLinkVariant.Wrgn || Variant == DLinkVariant.Honeybee) && (RootFs.Offset <= 0))
                return null;

            var Signed = false;
            string RuVersion = null;
            var TailStart = Math.Max(0, Data.Length - 512);
            var RuOffset = Data.AsSpan(TailStart).LastIndexOf(RuMagic);
            if (RuOffset >= 0)
            {
                Signed = true;
                var Absolute = TailStart + RuOffset;
                var Before = Encoding.ASCII.GetString(Data, TailStart, Absolute - TailStart);
                var Match = Regex.Match(Before, "DATAM([\\x20-\\x7e]{1,24})DATAM");
                if (Match.Success)
                    RuVersion = Match.Groups[1].Value;
            }

            var PayloadOffset = (Variant == DLinkVariant.Wrgg || Variant == DLinkVariant.Wrgn ||
                Variant == DLinkVariant.Hdr0)
                ? HeaderSize : 0;
            var PayloadSize = (PayloadOffset > 0) ? Data.Length - PayloadOffset : 0;

            return new DLinkFirmware(Data, Variant, UImageName, WrggSignature, WrgnSignature,
                RootFs.Offset, RootFs.Size, RootFs.BlockSize, RootFs.Compression,
                HeaderSize, PayloadOffset, PayloadSize, Signed, RuVersion, HdrLength);
        }

        private static bool TryParseHoneybee(byte[] Data, out int HeaderSize, out string Product)
        {
            HeaderSize = 0;
            Product = null;
            if (Data.Length < 0x100)
                return false;
            var Size = ReadLe32(Data, 0);
            if ((Size < 0x20) || (Size > 0x1000) || (Size + 4 > Data.Length))
                return false;
            if (Data[Size] != 0x27 || Data[Size + 1] != 0x05 || Data[Size + 2] != 0x19 || Data[Size + 3] != 0x56)
                return false;
            if (Data[Data.Length - 4] != 0xDE || Data[Data.Length - 3] != 0xAD ||
                Data[Data.Length - 2] != 0xC0 || Data[Data.Length - 1] != 0xDE)
                return false;
            var Name = ReadString(Data, 0x10, 0x20);
            if (String.IsNullOrEmpty(Name) || !Name.StartsWith("HONEYBEE-FIRMWARE", StringComparison.OrdinalIgnoreCase))
                return false;
            HeaderSize = (int)Size;
            Product = Name;
            return true;
        }

        private struct SquashFsInfo
        {
            public int Offset;
            public int Size;
            public int BlockSize;
            public int Compression;
        }

        private static SquashFsInfo FindRootFs(byte[] Data, int Start)
        {
            var Result = new SquashFsInfo { Offset = -1 };
            var Position = Math.Max(0, Start);

            while (Position + 96 <= Data.Length)
            {
                var Le = Data.AsSpan(Position).IndexOf(SqshLe);
                var Be = Data.AsSpan(Position).IndexOf(SqshBe);
                var Relative = -1;
                var BigEndian = false;

                if ((Le >= 0) && ((Be < 0) || (Le < Be)))
                    Relative = Le;
                else if (Be >= 0)
                {
                    Relative = Be;
                    BigEndian = true;
                }

                if (Relative < 0)
                    break;

                var Absolute = Position + Relative;
                if (TrySquashFs(Data, Absolute, BigEndian, out var Size, out var BlockSize, out var Compression))
                {
                    Result.Offset = Absolute;
                    Result.Size = Size;
                    Result.BlockSize = BlockSize;
                    Result.Compression = Compression;
                    return Result;
                }

                Position = Absolute + 1;
            }

            return Result;
        }

        private static bool TrySquashFs(byte[] Data, int Offset, bool BigEndian,
            out int Size, out int BlockSize, out int Compression)
        {
            Size = 0;
            BlockSize = 0;
            Compression = 0;

            if (Offset + 96 > Data.Length)
                return false;

            var Block = BigEndian ? ReadBe32(Data, Offset + 12) : ReadLe32(Data, Offset + 12);
            var Comp = BigEndian ? ReadBe16(Data, Offset + 20) : ReadLe16(Data, Offset + 20);
            var BlockLog = BigEndian ? ReadBe16(Data, Offset + 22) : ReadLe16(Data, Offset + 22);
            var Major = BigEndian ? ReadBe16(Data, Offset + 28) : ReadLe16(Data, Offset + 28);
            var Minor = BigEndian ? ReadBe16(Data, Offset + 30) : ReadLe16(Data, Offset + 30);
            var Used = BigEndian ? ReadBe32(Data, Offset + 40) : ReadLe32(Data, Offset + 40);

            // Older D-Link releases (DIR-685) carry a SquashFS 1.x/2.x image where
            // the superblock uses the packed legacy layout; only bytes_used_2 at
            // 0x08 is a plain u32 there.
            if ((Major >= 1) && (Major <= 3) && (Minor == 0))
            {
                var OldInodes = BigEndian ? ReadBe32(Data, Offset + 4) : ReadLe32(Data, Offset + 4);
                var OldUsed = BigEndian ? ReadBe32(Data, Offset + 8) : ReadLe32(Data, Offset + 8);
                var OldUidStart = BigEndian ? ReadBe32(Data, Offset + 12) : ReadLe32(Data, Offset + 12);
                var OldGuidStart = BigEndian ? ReadBe32(Data, Offset + 16) : ReadLe32(Data, Offset + 16);
                var OldInodeTable = BigEndian ? ReadBe32(Data, Offset + 20) : ReadLe32(Data, Offset + 20);
                var OldDirTable = BigEndian ? ReadBe32(Data, Offset + 24) : ReadLe32(Data, Offset + 24);

                if ((OldInodes == 0) || (OldUsed < 0x1000) ||
                    ((long)Offset + OldUsed > Data.Length))
                    return false;
                if ((OldUidStart > OldUsed) || (OldGuidStart > OldUsed))
                    return false;
                if ((OldInodeTable < 0x40) || (OldInodeTable >= OldUsed))
                    return false;
                if ((OldDirTable <= OldInodeTable) || (OldDirTable >= OldUsed))
                    return false;

                Size = (int)OldUsed;
                return true;
            }

            if (Major != 4)
                return false;
            if ((Block < 4096) || (Block > 1048576) || ((Block & (Block - 1)) != 0))
                return false;
            if ((1L << BlockLog) != Block)
                return false;
            if ((Comp == 0) || (Used == 0) || ((long)Offset + Used > Data.Length))
                return false;

            Size = (int)Used;
            BlockSize = (int)Block;
            Compression = (int)Comp;
            return true;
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

        private static string ReadString(byte[] Data, int Offset, int Length)
        {
            var End = Offset;
            var Limit = Math.Min(Offset + Length, Data.Length);
            while ((End < Limit) && (Data[End] != 0))
                End++;
            return Encoding.ASCII.GetString(Data, Offset, End - Offset);
        }

        private static ushort ReadLe16(byte[] Data, int Offset) =>
            (ushort)(Data[Offset] | (Data[Offset + 1] << 8));

        private static uint ReadLe32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));

        private static ushort ReadBe16(byte[] Data, int Offset) =>
            (ushort)((Data[Offset] << 8) | Data[Offset + 1]);

        private static uint ReadBe32(byte[] Data, int Offset) =>
            (uint)((Data[Offset] << 24) | (Data[Offset + 1] << 16) | (Data[Offset + 2] << 8) | Data[Offset + 3]);
    }
}
