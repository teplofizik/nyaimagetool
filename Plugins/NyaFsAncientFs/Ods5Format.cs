using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Files-11 ODS-5 (OpenVMS Extended File Specifications) on-disk
    /// structures. Extends the ODS-2 layout with structure level 5,
    /// FI5 file identification records, ISO Latin-1/UCS-2 names up to 236
    /// bytes, hardlinks and symbolic link special files.
    /// </summary>
    public static class Ods5Format
    {
        public const int BlockSize = 512;
        public const ushort StructureLevel = 0x0501;
        public const int DefaultIdOffset = 40;   // 80 bytes
        public const int DefaultMpOffset = 202;  // FI5 is 324 bytes: 80 + 324 = 404
        public const int Fi5Size = 324;
        public const int Fi5NameOffset = 76;
        public const int Fi5NameCapacity = 248;
        public const byte Fi5Ods2 = 0;
        public const byte Fi5Isl1 = 1;
        public const byte Fi5Ucs2 = 3;
        public const byte DirTypeFid = 0;
        public const byte DirNameOds2 = 0;
        public const byte DirNameIsl1 = 1;
        public const byte DirNameUcs2 = 3;
        public const byte VolumeCharHardlinks = 0x40;
        public const byte FileOrgSpecial = 4;
        public const byte SpecialFifo = 1;
        public const byte SpecialChar = 2;
        public const byte SpecialBlock = 3;
        public const byte SpecialSymlinkOld = 4;
        public const byte SpecialSymlink = 5;

        public static byte DirFlags(byte NameType) => (byte)((NameType & 0x07) << 3);
        public static byte DirNameType(byte Flags) => (byte)((Flags >> 3) & 0x07);
        public static byte DirType(byte Flags) => (byte)(Flags & 0x07);
        public static byte RecordTypeByte(int RecordFormat, int FileOrg) =>
            (byte)(((FileOrg & 0x0F) << 4) | (RecordFormat & 0x0F));
        public static int FileOrg(byte RecordType) => (RecordType >> 4) & 0x0F;
        public static int RecordFormat(byte RecordType) => RecordType & 0x0F;

        public static byte[] Latin1Bytes(string Text)
        {
            byte[] Result = new byte[Text.Length];
            for (int I = 0; I < Text.Length; I++)
            {
                char C = Text[I];
                if (C > 0xFF)
                    throw new InvalidOperationException("character is outside ISO Latin-1");
                Result[I] = (byte)C;
            }
            return Result;
        }

        public static string Latin1String(byte[] Data, int Offset, int Length)
        {
            char[] Chars = new char[Length];
            for (int I = 0; I < Length; I++)
                Chars[I] = (char)Data[Offset + I];
            return new string(Chars);
        }

        public static byte[] Ucs2Bytes(string Text)
        {
            byte[] Result = new byte[Text.Length * 2];
            for (int I = 0; I < Text.Length; I++)
            {
                char C = Text[I];
                if (Char.IsSurrogate(C) || (C > 0xFFFD))
                    throw new InvalidOperationException("character is outside UCS-2");
                Result[I * 2] = (byte)(C & 0xFF);
                Result[I * 2 + 1] = (byte)(C >> 8);
            }
            return Result;
        }

        public static string Ucs2String(byte[] Data, int Offset, int Length)
        {
            int Count = Length / 2;
            char[] Chars = new char[Count];
            for (int I = 0; I < Count; I++)
                Chars[I] = (char)(Data[Offset + I * 2] | (Data[Offset + I * 2 + 1] << 8));
            return new string(Chars);
        }

        public static bool IsOds2Name(string Name, bool IsDirectory)
        {
            if (String.IsNullOrEmpty(Name))
                return false;
            if (IsDirectory)
            {
                if (Name.IndexOf('.') >= 0)
                    return false;
                if ((Name.Length < 1) || (Name.Length > 39))
                    return false;
                foreach (char C in Name)
                    if (!IsOds2NameChar(C))
                        return false;
                return true;
            }
            int Dot = Name.IndexOf('.');
            if ((Dot >= 0) && (Name.IndexOf('.', Dot + 1) >= 0))
                return false;
            string Base = (Dot < 0) ? Name : Name.Substring(0, Dot);
            string Type = (Dot < 0) ? "" : Name.Substring(Dot + 1);
            if ((Base.Length < 1) || (Base.Length > 39) || (Type.Length > 39))
                return false;
            foreach (char C in Base)
                if (!IsOds2NameChar(C))
                    return false;
            foreach (char C in Type)
                if (!IsOds2NameChar(C))
                    return false;
            return true;
        }

        private static bool IsOds2NameChar(char C) =>
            ((C >= 'A') && (C <= 'Z')) || ((C >= '0') && (C <= '9')) ||
            (C == '$') || (C == '_') || (C == '-');

        /// <summary>Checks an ODS-5 user name (without .DIR or version).</summary>
        public static bool IsValidName(string Name, bool IsDirectory)
        {
            if (String.IsNullOrEmpty(Name))
                return false;
            if ((Name == ".") || (Name == ".."))
                return false;
            foreach (char C in Name)
            {
                if ((C < 0x20) || (C == 0x7F) || (C == '"') || (C == '*') ||
                    (C == '\\') || (C == ':') || (C == '<') || (C == '>') ||
                    (C == '/') || (C == '?') || (C == '|') || Char.IsSurrogate(C))
                    return false;
            }
            return true;
        }

        public static bool IsOds2RecordName(string Name, bool IsDirectory)
        {
            if (IsDirectory)
            {
                if ((Name == null) || !Name.EndsWith(".DIR", StringComparison.Ordinal))
                    return false;
                return IsOds2Name(Name.Substring(0, Name.Length - 4), true);
            }
            return IsOds2Name(Name, false);
        }

        public static byte[] EncodeName(string Text, bool IsDirectory, out byte Kind)
        {
            if (IsOds2RecordName(Text, IsDirectory))
            {
                Kind = Fi5Ods2;
                return Encoding.ASCII.GetBytes(Text);
            }
            bool Latin = true;
            foreach (char C in Text)
            {
                if (C > 0xFF)
                {
                    Latin = false;
                    break;
                }
            }
            if (Latin)
            {
                Kind = Fi5Isl1;
                return Latin1Bytes(Text);
            }
            Kind = Fi5Ucs2;
            return Ucs2Bytes(Text);
        }

        public static string DecodeName(byte[] Data, int Offset, int Length, int Kind)
        {
            if (Length <= 0)
                return "";
            if (Kind == Fi5Ucs2)
                return Ucs2String(Data, Offset, Length);
            return Latin1String(Data, Offset, Length);
        }

        public static string StringFromNameBytes(byte[] Bytes, byte Kind) =>
            DecodeName(Bytes, 0, Bytes.Length, Kind);
    }

    public sealed class Ods5Home
    {
        public uint HomeLbn;
        public uint AltHomeLbn;
        public uint AltIdxLbn;
        public ushort StructureLevel;
        public ushort Cluster;
        public ushort HomeVbn;
        public ushort AltHomeVbn;
        public ushort AltIdxVbn;
        public ushort IbmapVbn;
        public uint IbmapLbn;
        public uint MaxFiles;
        public ushort IbmapSize;
        public ushort ResFiles;
        public ushort DevType;
        public ushort Rvn;
        public ushort SetCount;
        public ushort VolChar;
        public ushort Protect;
        public ushort FileProt;
        public ulong CreateDate;
        public string Format = "";
        public string VolumeName = "";
        public string OwnerName = "";
        public string StructName = "";
        public string Label => VolumeName;
        public bool Hardlinks => (VolChar & Ods5Format.VolumeCharHardlinks) != 0;

        public static bool TryParse(byte[] Block, out Ods5Home Home)
        {
            Home = null;
            if ((Block == null) || (Block.Length < 512) ||
                (Ods2Format.ReadU16(Block, 510) != Ods2Format.Checksum(Block, 255)))
                return false;
            var H = new Ods5Home
            {
                HomeLbn = Ods2Format.ReadU32(Block, 0),
                AltHomeLbn = Ods2Format.ReadU32(Block, 4),
                AltIdxLbn = Ods2Format.ReadU32(Block, 8),
                StructureLevel = Ods2Format.ReadU16(Block, 12),
                Cluster = Ods2Format.ReadU16(Block, 14),
                HomeVbn = Ods2Format.ReadU16(Block, 16),
                AltHomeVbn = Ods2Format.ReadU16(Block, 18),
                AltIdxVbn = Ods2Format.ReadU16(Block, 20),
                IbmapVbn = Ods2Format.ReadU16(Block, 22),
                IbmapLbn = Ods2Format.ReadU32(Block, 24),
                MaxFiles = Ods2Format.ReadU32(Block, 28),
                IbmapSize = Ods2Format.ReadU16(Block, 32),
                ResFiles = Ods2Format.ReadU16(Block, 34),
                DevType = Ods2Format.ReadU16(Block, 36),
                Rvn = Ods2Format.ReadU16(Block, 38),
                SetCount = Ods2Format.ReadU16(Block, 40),
                VolChar = Ods2Format.ReadU16(Block, 42),
                Protect = Ods2Format.ReadU16(Block, 52),
                FileProt = Ods2Format.ReadU16(Block, 54),
                CreateDate = Ods2Format.ReadU64(Block, 60),
                Format = Ods2Format.ReadPaddedAscii(Block, 496, 12),
                StructName = Ods2Format.ReadPaddedAscii(Block, 460, 12),
                VolumeName = Ods2Format.ReadPaddedAscii(Block, 472, 12),
                OwnerName = Ods2Format.ReadPaddedAscii(Block, 484, 12)
            };
            if ((H.HomeLbn == 0) || (H.AltHomeLbn == 0) || (H.AltIdxLbn == 0) ||
                (H.Format != "DECFILE11B") ||
                ((H.StructureLevel >> 8) != 5) ||
                ((H.StructureLevel & 0xFF) < 1) ||
                (H.Cluster == 0) || (H.HomeVbn == 0) || (H.IbmapVbn == 0) ||
                (H.IbmapSize == 0) || (H.IbmapLbn == 0) ||
                (H.MaxFiles <= H.ResFiles) || (H.ResFiles < 5) || (H.Rvn != 0))
                return false;
            if ((H.VolChar & ~0x7F) != 0)
                return false;
            Home = H;
            return true;
        }

        public byte[] Build(bool Backup)
        {
            byte[] B = new byte[512];
            Ods2Format.WriteU32(B, 0, Backup ? AltHomeLbn : HomeLbn);
            Ods2Format.WriteU32(B, 4, AltHomeLbn);
            Ods2Format.WriteU32(B, 8, AltIdxLbn);
            Ods2Format.WriteU16(B, 12, StructureLevel);
            Ods2Format.WriteU16(B, 14, Cluster);
            Ods2Format.WriteU16(B, 16, Backup ? AltHomeVbn : HomeVbn);
            Ods2Format.WriteU16(B, 18, AltHomeVbn);
            Ods2Format.WriteU16(B, 20, AltIdxVbn);
            Ods2Format.WriteU16(B, 22, IbmapVbn);
            Ods2Format.WriteU32(B, 24, IbmapLbn);
            Ods2Format.WriteU32(B, 28, MaxFiles);
            Ods2Format.WriteU16(B, 32, IbmapSize);
            Ods2Format.WriteU16(B, 34, ResFiles);
            Ods2Format.WriteU16(B, 36, DevType);
            Ods2Format.WriteU16(B, 38, Rvn);
            Ods2Format.WriteU16(B, 40, SetCount);
            Ods2Format.WriteU16(B, 42, VolChar);
            Ods2Format.WriteU16(B, 52, Protect);
            Ods2Format.WriteU16(B, 54, FileProt);
            Ods2Format.WriteU16(B, 58, Ods2Format.Checksum(B, 29));
            Ods2Format.WriteU64(B, 60, CreateDate);
            Ods2Format.PadAscii(B, 460, 12, StructName);
            Ods2Format.PadAscii(B, 472, 12, VolumeName);
            Ods2Format.PadAscii(B, 484, 12, OwnerName);
            Ods2Format.PadAscii(B, 496, 12, "DECFILE11B");
            Ods2Format.UpdateChecksum(B);
            return B;
        }
    }

    public sealed class Ods5DirEntry
    {
        public string Name = "";
        public ushort Version;
        public Ods2Fid Fid = new Ods2Fid();
        public byte NameType;
    }

    public sealed class Ods5FileHeader
    {
        public int IdOffset = Ods5Format.DefaultIdOffset;
        public int MpOffset = Ods5Format.DefaultMpOffset;
        public int AcOffset;
        public int RsOffset;
        public ushort SegNum;
        public ushort StructureLevel = Ods5Format.StructureLevel;
        public Ods2Fid Fid = new Ods2Fid();
        public Ods2Fid ExtFid = new Ods2Fid();
        public byte RecordType;
        public byte RecordAttrib;
        public ushort RecordSize;
        public uint HiBlock;
        public uint EfBlock;
        public ushort FirstFreeByte;
        public byte BucketSize;
        public byte VfcSize;
        public ushort MaxRecord;
        public ushort DefExtend;
        public ushort Gbc;
        public ushort Versions;
        public uint FileChar;
        public byte MapInUse;
        public byte AccMode;
        public ushort OwnerMember;
        public ushort OwnerGroup;
        public ushort FileProt;
        public Ods2Fid BackLink = new Ods2Fid();
        public byte Journal;
        public byte RuActive;
        public ushort LinkCount;
        public uint HighWater;
        public byte IdentControl;
        public int IdentNameLength;
        public string IdentFileName = "";
        public ushort Revision;
        public ulong CreateDate;
        public ulong RevDate;
        public ulong ExpDate;
        public ulong BakDate;
        public ulong AccessDate;
        public ulong AttributeDate;
        public readonly List<Ods2Extent> Extents = new List<Ods2Extent>();

        public bool IsDirectory => (FileChar & Ods2Format.FchDirectory) != 0;
        public int FileOrganization => Ods5Format.FileOrg(RecordType);
        public int RecordFormat => Ods5Format.RecordFormat(RecordType);
        public bool IsSymlink =>
            !IsDirectory && (FileOrganization == Ods5Format.FileOrgSpecial) &&
            ((RecordAttrib == Ods5Format.SpecialSymlink) ||
             (RecordAttrib == Ods5Format.SpecialSymlinkOld));
        public bool IsSpecial =>
            !IsDirectory && (FileOrganization == Ods5Format.FileOrgSpecial) && !IsSymlink;

        public long FileSize
        {
            get
            {
                if (EfBlock > 0)
                    return ((long)EfBlock - 1L) * 512L + FirstFreeByte;
                return (long)HiBlock * 512L;
            }
        }

        public static bool TryParse(byte[] Block, out Ods5FileHeader H, bool ParseMap = true)
        {
            H = null;
            if ((Block == null) || (Block.Length < 512) ||
                !Ods2Format.CheckChecksum(Block))
                return false;
            int Id = Block[0];
            int Mp = Block[1];
            int Ac = Block[2];
            int Rs = Block[3];
            if ((Id < 38) || (Id > Mp) || (Mp > Ac) || (Ac > Rs) || (Rs > 255))
                return false;
            int MapInUse = Block[58];
            if (MapInUse > Ac - Mp)
                return false;
            ushort Level = Ods2Format.ReadU16(Block, 6);
            if (((Level >> 8) != 2) && ((Level >> 8) != 5))
                return false;
            if ((Level & 0xFF) < 1)
                return false;
            if ((Block[8] == 0) && (Block[9] == 0) && (Block[4] == 0) && (Block[5] == 0))
                return false;
            var F = new Ods5FileHeader
            {
                IdOffset = Id,
                MpOffset = Mp,
                AcOffset = Ac,
                RsOffset = Rs,
                SegNum = Ods2Format.ReadU16(Block, 4),
                StructureLevel = Level,
                Fid = Ods2Fid.Read(Block, 8),
                ExtFid = Ods2Fid.Read(Block, 14),
                RecordType = Block[20],
                RecordAttrib = Block[21],
                RecordSize = Ods2Format.ReadU16(Block, 22),
                HiBlock = Ods2Format.ReadSwapped32(Block, 24),
                EfBlock = Ods2Format.ReadSwapped32(Block, 28),
                FirstFreeByte = Ods2Format.ReadU16(Block, 32),
                BucketSize = Block[34],
                VfcSize = Block[35],
                MaxRecord = Ods2Format.ReadU16(Block, 36),
                DefExtend = Ods2Format.ReadU16(Block, 38),
                Gbc = Ods2Format.ReadU16(Block, 40),
                Versions = Ods2Format.ReadU16(Block, 50),
                FileChar = Ods2Format.ReadU32(Block, 52),
                MapInUse = (byte)MapInUse,
                AccMode = Block[59],
                OwnerMember = Ods2Format.ReadU16(Block, 60),
                OwnerGroup = Ods2Format.ReadU16(Block, 62),
                FileProt = Ods2Format.ReadU16(Block, 64),
                BackLink = Ods2Fid.Read(Block, 66),
                Journal = Block[72],
                RuActive = Block[73],
                LinkCount = Ods2Format.ReadU16(Block, 74),
                HighWater = Ods2Format.ReadU32(Block, 76)
            };
            int Ident = Id * 2;
            int IdentEnd = Mp * 2;
            if ((Level >> 8) == 2)
            {
                F.IdentControl = Ods5Format.Fi5Ods2;
                if (Ident + 20 <= IdentEnd)
                    F.IdentFileName = Ods2Format.ReadPaddedAscii(Block, Ident, 20);
                if (Ident + 120 <= IdentEnd)
                    F.IdentFileName += Ods2Format.ReadPaddedAscii(Block, Ident + 54, 66);
                F.IdentNameLength = F.IdentFileName.Length;
                if (Ident + 54 <= IdentEnd)
                {
                    F.Revision = Ods2Format.ReadU16(Block, Ident + 20);
                    F.CreateDate = Ods2Format.ReadU64(Block, Ident + 22);
                    F.RevDate = Ods2Format.ReadU64(Block, Ident + 30);
                    F.ExpDate = Ods2Format.ReadU64(Block, Ident + 38);
                    F.BakDate = Ods2Format.ReadU64(Block, Ident + 46);
                    F.AccessDate = F.RevDate;
                    F.AttributeDate = F.CreateDate;
                }
            }
            else
            {
                if (Ident + Ods5Format.Fi5Size > IdentEnd)
                    return false;
                F.IdentControl = Block[Ident];
                F.IdentNameLength = Block[Ident + 1];
                F.Revision = Ods2Format.ReadU16(Block, Ident + 2);
                F.CreateDate = Ods2Format.ReadU64(Block, Ident + 4);
                F.RevDate = Ods2Format.ReadU64(Block, Ident + 12);
                F.ExpDate = Ods2Format.ReadU64(Block, Ident + 20);
                F.BakDate = Ods2Format.ReadU64(Block, Ident + 28);
                F.AccessDate = Ods2Format.ReadU64(Block, Ident + 36);
                F.AttributeDate = Ods2Format.ReadU64(Block, Ident + 44);
                int Len = Math.Min(F.IdentNameLength, Ods5Format.Fi5NameCapacity);
                int Bytes = (F.IdentControl == Ods5Format.Fi5Ucs2) ? (Len & ~1) : Len;
                F.IdentFileName = Ods5Format.DecodeName(Block,
                    Ident + Ods5Format.Fi5NameOffset, Bytes, F.IdentControl);
            }
            if (ParseMap && !TryParseMap(Block, F))
                return false;
            H = F;
            return true;
        }

        private static bool TryParseMap(byte[] Block, Ods5FileHeader F)
        {
            int WordBase = F.MpOffset;
            int Words = F.MapInUse;
            if ((WordBase * 2 + Words * 2) > 512)
                return false;
            int I = 0;
            while (I < Words)
            {
                ushort W = Ods2Format.ReadU16(Block, (WordBase + I) * 2);
                int Fmt = W >> 14;
                uint Lbn, Count;
                if (Fmt == 0)
                {
                    I += 1;
                    continue;
                }
                if (Fmt == 1)
                {
                    if (I + 1 >= Words) return false;
                    Count = (uint)(W & 0xFF) + 1;
                    Lbn = ((uint)(W & 0x3F00) << 8) |
                        Ods2Format.ReadU16(Block, (WordBase + I + 1) * 2);
                    I += 2;
                }
                else if (Fmt == 2)
                {
                    if (I + 2 >= Words) return false;
                    Count = (uint)(W & 0x3FFF) + 1;
                    Lbn = Ods2Format.ReadU16(Block, (WordBase + I + 1) * 2) |
                        ((uint)Ods2Format.ReadU16(Block, (WordBase + I + 2) * 2) << 16);
                    I += 3;
                }
                else
                {
                    if (I + 3 >= Words) return false;
                    Count = (((uint)(W & 0x3FFF) << 16) |
                        Ods2Format.ReadU16(Block, (WordBase + I + 1) * 2)) + 1;
                    Lbn = Ods2Format.ReadU16(Block, (WordBase + I + 2) * 2) |
                        ((uint)Ods2Format.ReadU16(Block, (WordBase + I + 3) * 2) << 16);
                    I += 4;
                }
                if (Count == 0)
                    return false;
                F.Extents.Add(new Ods2Extent { StartLbn = Lbn, BlockCount = Count });
            }
            return I == Words;
        }
    }
}
