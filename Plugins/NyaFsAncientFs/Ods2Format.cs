using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Files-11 ODS-2 (OpenVMS) on-disk structures. VMS stores 16-bit words
    /// little-endian; 32-bit values are normally LE except the "swapped"
    /// high-word-first fields in RECATTR (HIBLK/EFBLK).
    /// </summary>
    public static class Ods2Format
    {
        public const int BlockSize = 512;
        public const int HeaderSize = 512;
        public const int DefaultIdOffset = 40;   // 80-byte header area
        public const int DefaultMpOffset = 100;  // + 120-byte ident area
        public const ushort StructureLevel = 0x0201;
        public const ushort Ods2Offset = 0;
        public const uint FchDirectory = 0x2000;
        public const uint FchContig = 0x80;
        public const int ReservedFiles = 5;

        public static ushort ReadU16(byte[] D, int O) =>
            BinaryPrimitives.ReadUInt16LittleEndian(D.AsSpan(O, 2));
        public static short ReadI16(byte[] D, int O) =>
            BinaryPrimitives.ReadInt16LittleEndian(D.AsSpan(O, 2));
        public static uint ReadU32(byte[] D, int O) =>
            BinaryPrimitives.ReadUInt32LittleEndian(D.AsSpan(O, 4));
        public static ulong ReadU64(byte[] D, int O) =>
            BinaryPrimitives.ReadUInt64LittleEndian(D.AsSpan(O, 8));
        /// <summary>VMS "swapped" 32-bit: high 16-bit word first, each word LE.</summary>
        public static uint ReadSwapped32(byte[] D, int O) =>
            ((uint)ReadU16(D, O) << 16) | ReadU16(D, O + 2);

        public static void WriteU16(byte[] D, int O, ushort V) =>
            BinaryPrimitives.WriteUInt16LittleEndian(D.AsSpan(O, 2), V);
        public static void WriteI16(byte[] D, int O, short V) =>
            BinaryPrimitives.WriteInt16LittleEndian(D.AsSpan(O, 2), V);
        public static void WriteU32(byte[] D, int O, uint V) =>
            BinaryPrimitives.WriteUInt32LittleEndian(D.AsSpan(O, 4), V);
        public static void WriteU64(byte[] D, int O, ulong V) =>
            BinaryPrimitives.WriteUInt64LittleEndian(D.AsSpan(O, 8), V);
        public static void WriteSwapped32(byte[] D, int O, uint V)
        {
            WriteU16(D, O, (ushort)(V >> 16));
            WriteU16(D, O + 2, (ushort)V);
        }

        public static ushort Checksum(byte[] Block, int Words = 255)
        {
            uint Sum = 0;
            for (int I = 0; I < Words; I++)
                Sum += ReadU16(Block, I * 2);
            return (ushort)Sum;
        }

        public static void UpdateChecksum(byte[] Block)
        {
            WriteU16(Block, 510, Checksum(Block, 255));
        }

        public static bool CheckChecksum(byte[] Block)
        {
            if ((Block == null) || (Block.Length < BlockSize))
                return false;
            return ReadU16(Block, 510) == Checksum(Block, 255);
        }

        public static ulong ToVmsTime(DateTime Time)
        {
            if (Time == DateTime.MinValue)
                return 0;
            DateTime Utc = (Time.Kind == DateTimeKind.Utc) ? Time : Time.ToUniversalTime();
            long Ticks = Utc.Ticks - new DateTime(1858, 11, 17, 0, 0, 0, DateTimeKind.Utc).Ticks;
            if (Ticks < 0)
                return 0;
            return (ulong)Ticks;
        }

        public static DateTime FromVmsTime(ulong Value)
        {
            if (Value == 0)
                return DateTime.MinValue;
            long Ticks = (long)Math.Min(Value, (ulong)(DateTime.MaxValue.Ticks -
                new DateTime(1858, 11, 17, 0, 0, 0, DateTimeKind.Utc).Ticks));
            return new DateTime(1858, 11, 17, 0, 0, 0, DateTimeKind.Utc)
                .AddTicks(Ticks);
        }

        public static uint EncodeProtection(uint Mode)
        {
            uint Nibble(int Shift)
            {
                uint Perm = (Mode >> Shift) & 7;
                uint Deny = 0;
                if ((Perm & 4) == 0) Deny |= 1; // read
                if ((Perm & 2) == 0) Deny |= 2; // write
                if ((Perm & 1) == 0) Deny |= 4; // execute
                return Deny;
            }
            // system nibble allows everything; owner/group/world mirror rwx bits
            return 0u | (Nibble(6) << 4) | (Nibble(3) << 8) | (Nibble(0) << 12);
        }

        public static uint DecodeProtection(uint Prot)
        {
            uint Mode = 0;
            foreach (var Pair in new[] { (6, 4), (3, 8), (0, 12) })
            {
                uint Deny = (Prot >> Pair.Item2) & 0xF;
                uint Perm = 0;
                if ((Deny & 1) == 0) Perm |= 4;
                if ((Deny & 2) == 0) Perm |= 2;
                if ((Deny & 4) == 0) Perm |= 1;
                Mode |= Perm << Pair.Item1;
            }
            return Mode;
        }

        public static void PadAscii(byte[] Block, int Offset, int Length, string Text)
        {
            for (int I = 0; I < Length; I++)
                Block[Offset + I] = (byte)' ';
            if (!String.IsNullOrEmpty(Text))
            {
                byte[] Bytes = Encoding.ASCII.GetBytes(Text);
                Array.Copy(Bytes, 0, Block, Offset, Math.Min(Length, Bytes.Length));
            }
        }

        public static string ReadPaddedAscii(byte[] Block, int Offset, int Length)
        {
            int End = Offset + Length;
            while ((End > Offset) &&
                ((Block[End - 1] == 0) || (Block[End - 1] == (byte)' ')))
                End--;
            return Encoding.ASCII.GetString(Block, Offset, End - Offset);
        }
    }

    public sealed class Ods2Fid
    {
        public ushort Num;
        public ushort Seq;
        public byte Rvn;
        public byte Nmx;
        public uint FileNumber => ((uint)Nmx << 16) | Num;

        public static Ods2Fid Read(byte[] D, int O) => new Ods2Fid
        {
            Num = Ods2Format.ReadU16(D, O),
            Seq = Ods2Format.ReadU16(D, O + 2),
            Rvn = D[O + 4],
            Nmx = D[O + 5]
        };

        public void Write(byte[] D, int O)
        {
            Ods2Format.WriteU16(D, O, Num);
            Ods2Format.WriteU16(D, O + 2, Seq);
            D[O + 4] = Rvn;
            D[O + 5] = Nmx;
        }

        public bool Matches(Ods2Fid Other) =>
            (Num == Other.Num) && (Seq == Other.Seq) &&
            (Rvn == Other.Rvn) && (Nmx == Other.Nmx);

        public bool SameFileId(Ods2Fid Other) =>
            (Num == Other.Num) && (Nmx == Other.Nmx) && (Rvn == Other.Rvn);
    }

    public sealed class Ods2Home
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

        public static bool TryParse(byte[] Block, out Ods2Home Home)
        {
            Home = null;
            if ((Block == null) || (Block.Length < 512) ||
                (Ods2Format.ReadU16(Block, 510) != Ods2Format.Checksum(Block, 255)))
                return false;
            var H = new Ods2Home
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
                ((H.StructureLevel >> 8) != 2) ||
                ((H.StructureLevel & 0xFF) < 1) ||
                (H.Cluster == 0) || (H.HomeVbn == 0) || (H.IbmapVbn == 0) ||
                (H.IbmapSize == 0) || (H.IbmapLbn == 0) ||
                (H.MaxFiles <= H.ResFiles) || (H.ResFiles < 5))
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
            Ods2Format.WriteU16(B, 58,
                Ods2Format.Checksum(B, 29)); // checksum1: words 0..28
            Ods2Format.WriteU64(B, 60, CreateDate);
            Ods2Format.PadAscii(B, 460, 12, StructName);
            Ods2Format.PadAscii(B, 472, 12, VolumeName);
            Ods2Format.PadAscii(B, 484, 12, OwnerName);
            Ods2Format.PadAscii(B, 496, 12, "DECFILE11B");
            Ods2Format.UpdateChecksum(B);
            return B;
        }
    }

    public sealed class Ods2Extent
    {
        public uint StartLbn;
        public uint BlockCount;
    }

    public sealed class Ods2DirEntry
    {
        public string Name = "";
        public ushort Version;
        public Ods2Fid Fid = new Ods2Fid();
    }

    public sealed class Ods2FileHeader
    {
        public int IdOffset = Ods2Format.DefaultIdOffset;
        public int MpOffset = Ods2Format.DefaultMpOffset;
        public int AcOffset;
        public int RsOffset;
        public ushort SegNum;
        public ushort StructureLevel = Ods2Format.StructureLevel;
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
        public uint HighWater;
        public string IdentFileName = "";
        public ushort Revision;
        public ulong CreateDate;
        public ulong RevDate;
        public ulong ExpDate;
        public ulong BakDate;
        public readonly List<Ods2Extent> Extents = new List<Ods2Extent>();

        public bool IsDirectory => (FileChar & Ods2Format.FchDirectory) != 0;

        public long FileSize
        {
            get
            {
                if (EfBlock > 0)
                    return ((long)EfBlock - 1L) * 512L + FirstFreeByte;
                return (long)HiBlock * 512L;
            }
        }

        public static bool TryParse(byte[] Block, out Ods2FileHeader H, bool ParseMap = true)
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
            var F = new Ods2FileHeader
            {
                IdOffset = Id, MpOffset = Mp, AcOffset = Ac, RsOffset = Rs,
                SegNum = Ods2Format.ReadU16(Block, 4),
                StructureLevel = Ods2Format.ReadU16(Block, 6),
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
                HighWater = Ods2Format.ReadU32(Block, 76)
            };
            if (((F.StructureLevel >> 8) != 2) || ((F.StructureLevel & 0xFF) < 1))
                return false;
            if ((F.Fid.Num == 0) && (F.SegNum == 0))
                return false;
            int Ident = Id * 2;
            int IdentEnd = Mp * 2;
            if (Ident + 20 <= IdentEnd)
                F.IdentFileName = Ods2Format.ReadPaddedAscii(Block, Ident, 20);
            if (Ident + 120 <= IdentEnd)
                F.IdentFileName += Ods2Format.ReadPaddedAscii(Block, Ident + 54, 66);
            if (Ident + 54 <= IdentEnd)
            {
                F.Revision = Ods2Format.ReadU16(Block, Ident + 20);
                F.CreateDate = Ods2Format.ReadU64(Block, Ident + 22);
                F.RevDate = Ods2Format.ReadU64(Block, Ident + 30);
                F.ExpDate = Ods2Format.ReadU64(Block, Ident + 38);
                F.BakDate = Ods2Format.ReadU64(Block, Ident + 46);
            }

            if (ParseMap && !TryParseMap(Block, F))
                return false;
            H = F;
            return true;
        }

        private static bool TryParseMap(byte[] Block, Ods2FileHeader F)
        {
            int WordBase = F.MpOffset;
            int Words = F.MapInUse;
            if (WordBase * 2 + Words * 2 > 512)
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
                else if (Fmt == 1)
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

        public byte[] Build()
        {
            byte[] B = new byte[512];
            // Build map area first to know offsets.
            var MapWords = new List<ushort>();
            foreach (Ods2Extent E in Extents)
            {
                uint Count = E.BlockCount - 1;
                MapWords.Add((ushort)(0xC000 | ((Count >> 16) & 0x3FFF)));
                MapWords.Add((ushort)Count);
                MapWords.Add((ushort)E.StartLbn);
                MapWords.Add((ushort)(E.StartLbn >> 16));
            }
            if (MapWords.Count > 155)
                throw new InvalidOperationException("ODS-2 map area overflow");
            MpOffset = Ods2Format.DefaultMpOffset;
            IdOffset = Ods2Format.DefaultIdOffset;
            MapInUse = (byte)MapWords.Count;
            AcOffset = MpOffset + MapInUse;
            RsOffset = AcOffset;
            if (AcOffset > 255)
                throw new InvalidOperationException("ODS-2 header area overflow");

            B[0] = (byte)IdOffset;
            B[1] = (byte)MpOffset;
            B[2] = (byte)AcOffset;
            B[3] = (byte)RsOffset;
            Ods2Format.WriteU16(B, 4, SegNum);
            Ods2Format.WriteU16(B, 6, StructureLevel);
            Fid.Write(B, 8);
            ExtFid.Write(B, 14);
            B[20] = RecordType;
            B[21] = RecordAttrib;
            Ods2Format.WriteU16(B, 22, RecordSize);
            Ods2Format.WriteSwapped32(B, 24, HiBlock);
            Ods2Format.WriteSwapped32(B, 28, EfBlock);
            Ods2Format.WriteU16(B, 32, FirstFreeByte);
            B[34] = BucketSize;
            B[35] = VfcSize;
            Ods2Format.WriteU16(B, 36, MaxRecord);
            Ods2Format.WriteU16(B, 38, DefExtend);
            Ods2Format.WriteU16(B, 40, Gbc);
            Ods2Format.WriteU16(B, 50, Versions);
            Ods2Format.WriteU32(B, 52, FileChar);
            B[58] = MapInUse;
            B[59] = AccMode;
            Ods2Format.WriteU16(B, 60, OwnerMember);
            Ods2Format.WriteU16(B, 62, OwnerGroup);
            Ods2Format.WriteU16(B, 64, FileProt);
            BackLink.Write(B, 66);
            B[72] = Journal;
            B[73] = RuActive;
            Ods2Format.WriteU32(B, 76, HighWater);
            for (int I = 0; I < MapWords.Count; I++)
                Ods2Format.WriteU16(B, (MpOffset + I) * 2, MapWords[I]);

            int Ident = IdOffset * 2;
            string Name = IdentFileName ?? "";
            if (Name.Length > 86)
                Name = Name.Substring(0, 86);
            Ods2Format.PadAscii(B, Ident, 20, Name.Substring(0, Math.Min(20, Name.Length)));
            Ods2Format.PadAscii(B, Ident + 54, 66,
                (Name.Length > 20) ? Name.Substring(20) : "");
            Ods2Format.WriteU16(B, Ident + 20, Revision);
            Ods2Format.WriteU64(B, Ident + 22, CreateDate);
            Ods2Format.WriteU64(B, Ident + 30, RevDate);
            Ods2Format.WriteU64(B, Ident + 38, ExpDate);
            Ods2Format.WriteU64(B, Ident + 46, BakDate);
            Ods2Format.UpdateChecksum(B);
            return B;
        }
    }
}
