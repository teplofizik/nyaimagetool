using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Files-11 ODS-1 (RSX-11M) on-disk structures: home block, 512-byte
    /// blocks, 32-byte UFAT in file headers, RADIX-50 names, 16-byte
    /// directory entries and 4-byte retrieval pointers.
    /// </summary>
    public static class Ods1Format
    {
        public const int BlockSize = 512;
        public const ushort StructureLevel = 0x0101;
        public const int ReservedFiles = 5;
        public const ushort DefaultProtection = 0xE000;
        public const string FormatName = "DECFILE11A";
        private const string Rad50Chars =
            " ABCDEFGHIJKLMNOPQRSTUVWXYZ$.%0123456789";

        public static ushort ReadU16(byte[] D, int O) =>
            BinaryPrimitives.ReadUInt16LittleEndian(D.AsSpan(O, 2));
        public static void WriteU16(byte[] D, int O, ushort V) =>
            BinaryPrimitives.WriteUInt16LittleEndian(D.AsSpan(O, 2), V);
        public static void WriteU32(byte[] D, int O, uint V) =>
            BinaryPrimitives.WriteUInt32LittleEndian(D.AsSpan(O, 4), V);
        public static uint ReadU32(byte[] D, int O) =>
            BinaryPrimitives.ReadUInt32LittleEndian(D.AsSpan(O, 4));

        public static ushort Checksum(byte[] Block, int Words = 255)
        {
            uint Sum = 0;
            for (int I = 0; I < Words; I++)
                Sum += ReadU16(Block, I * 2);
            return (ushort)Sum;
        }

        public static bool CheckChecksum(byte[] Block)
        {
            if ((Block == null) || (Block.Length < BlockSize))
                return false;
            return ReadU16(Block, 510) == Checksum(Block, 255);
        }

        public static void UpdateChecksum(byte[] Block) =>
            WriteU16(Block, 510, Checksum(Block, 255));

        public static void PadFields(byte[] Block, int Offset, int Length,
            string Text, byte Pad = (byte)' ')
        {
            for (int I = 0; I < Length; I++)
                Block[Offset + I] = Pad;
            if (!String.IsNullOrEmpty(Text))
            {
                byte[] Bytes = Encoding.ASCII.GetBytes(Text);
                Array.Copy(Bytes, 0, Block, Offset, Math.Min(Length, Bytes.Length));
            }
        }

        public static string ReadTrimmed(byte[] Block, int Offset, int Length)
        {
            int End = Offset + Length;
            while ((End > Offset) &&
                ((Block[End - 1] == 0) || (Block[End - 1] == (byte)' ')))
                End--;
            return Encoding.ASCII.GetString(Block, Offset, End - Offset);
        }

        public static bool TryDecodeRad50Word(ushort Word, out string Text)
        {
            Text = null;
            if (Word >= 40 * 40 * 40)
                return false;
            int A = Word / 1600;
            int B = (Word / 40) % 40;
            int C = Word % 40;
            Text = new string(new[] { Rad50Chars[A], Rad50Chars[B], Rad50Chars[C] });
            return true;
        }

        public static string DecodeRad50(ushort[] Words, int Count)
        {
            var S = new StringBuilder(Count * 3);
            for (int I = 0; I < Count; I++)
            {
                if (!TryDecodeRad50Word(Words[I], out string T))
                    return "";
                S.Append(T);
            }
            return S.ToString().TrimEnd(' ');
        }

        public static bool TryEncodeRad50(string Text, int Words,
            out ushort[] Result)
        {
            Result = new ushort[Words];
            string S = (Text ?? "").ToUpperInvariant();
            if (S.Length > Words * 3)
                return false;
            for (int W = 0; W < Words; W++)
            {
                int Value = 0;
                for (int I = 0; I < 3; I++)
                {
                    int Pos = W * 3 + I;
                    char Ch = (Pos < S.Length) ? S[Pos] : ' ';
                    int Index = Rad50Chars.IndexOf(Ch);
                    if (Index < 0)
                        return false;
                    Value = Value * 40 + Index;
                }
                Result[W] = (ushort)Value;
            }
            return true;
        }

        public static bool IsRad50NameChar(char Ch, bool UpperOnly = true)
        {
            if ((Ch >= 'a') && (Ch <= 'z'))
                Ch = (char)(Ch - 'a' + 'A');
            return ((Ch >= 'A') && (Ch <= 'Z')) ||
                ((Ch >= '0') && (Ch <= '9')) || (Ch == '$') || (Ch == '%');
        }

        public static bool TrySplitFileName(string Name, out string Base,
            out string Type)
        {
            Base = Type = "";
            if (String.IsNullOrEmpty(Name))
                return false;
            int Dot = Name.IndexOf('.');
            if (Dot >= 0)
            {
                if (Name.IndexOf('.', Dot + 1) >= 0)
                    return false;
                Base = Name.Substring(0, Dot);
                Type = Name.Substring(Dot + 1);
            }
            else
            {
                Base = Name;
                Type = "";
            }
            if ((Base.Length < 1) || (Base.Length > 9) || (Type.Length > 3))
                return false;
            foreach (char C in Base)
                if (!IsRad50NameChar(C))
                    return false;
            foreach (char C in Type)
                if (!IsRad50NameChar(C))
                    return false;
            Base = Base.ToUpperInvariant();
            Type = Type.ToUpperInvariant();
            return true;
        }

        public static bool TryNormalizeDirName(string Name, out string Base)
        {
            Base = "";
            if (String.IsNullOrEmpty(Name) || (Name.Length > 9) ||
                (Name.IndexOf('.') >= 0))
                return false;
            foreach (char C in Name)
                if (!IsRad50NameChar(C))
                    return false;
            Base = Name.ToUpperInvariant();
            return true;
        }

        private static readonly string[] MonthNames =
        {
            "JAN", "FEB", "MAR", "APR", "MAY", "JUN",
            "JUL", "AUG", "SEP", "OCT", "NOV", "DEC"
        };

        public static bool TryWriteDateTime(byte[] Block, int DateOffset,
            int TimeOffset, DateTime Time)
        {
            DateTime Utc = (Time.Kind == DateTimeKind.Utc) ? Time :
                (Time.Kind == DateTimeKind.Local ? Time.ToUniversalTime() : Time);
            int Offset = Utc.Year - 1900;
            if ((Utc.Year < 1900) || (Offset > 255) ||
                (Utc.Month < 1) || (Utc.Month > 12))
            {
                for (int I = 0; I < 7; I++) Block[DateOffset + I] = 0;
                for (int I = 0; I < 6; I++) Block[TimeOffset + I] = 0;
                return false;
            }
            char YTens = (char)('0' + (Offset / 10));
            char YOnes = (char)('0' + (Offset % 10));
            string Date = Utc.Day.ToString("D2", CultureInfo.InvariantCulture) +
                MonthNames[Utc.Month - 1] + YTens + YOnes;
            string Clock = Utc.Hour.ToString("D2", CultureInfo.InvariantCulture) +
                Utc.Minute.ToString("D2", CultureInfo.InvariantCulture) +
                Utc.Second.ToString("D2", CultureInfo.InvariantCulture);
            Array.Copy(Encoding.ASCII.GetBytes(Date), 0, Block, DateOffset, 7);
            Array.Copy(Encoding.ASCII.GetBytes(Clock), 0, Block, TimeOffset, 6);
            return true;
        }

        public static DateTime ReadDateTime(byte[] Block, int DateOffset,
            int TimeOffset)
        {
            if ((DateOffset < 0) || (DateOffset + 7 > Block.Length) ||
                (TimeOffset < 0) || (TimeOffset + 6 > Block.Length))
                return DateTime.MinValue;
            bool Zero = true;
            for (int I = 0; I < 7; I++)
                if (Block[DateOffset + I] != 0) { Zero = false; break; }
            if (Zero)
                return DateTime.MinValue;
            char D1 = (char)Block[DateOffset];
            char D2 = (char)Block[DateOffset + 1];
            string Mon = Encoding.ASCII.GetString(Block, DateOffset + 2, 3);
            int Month = Array.IndexOf(MonthNames, Mon.ToUpperInvariant()) + 1;
            int Day = -1;
            if ((D1 >= '0') && (D1 <= '9') && (D2 >= '0') && (D2 <= '9'))
                Day = (D1 - '0') * 10 + (D2 - '0');
            int Offset = (Block[DateOffset + 5] - '0') * 10 +
                (Block[DateOffset + 6] - '0');
            int Year = 1900 + Offset;
            int H1 = Block[TimeOffset] - '0';
            int H2 = Block[TimeOffset + 1] - '0';
            int M1 = Block[TimeOffset + 2] - '0';
            int M2 = Block[TimeOffset + 3] - '0';
            int S1 = Block[TimeOffset + 4] - '0';
            int S2 = Block[TimeOffset + 5] - '0';
            if ((Month < 1) || (Day < 1) || (Day > 31) ||
                (Offset < 0) || (Offset > 255) ||
                (H1 < 0) || (H1 > 9) || (H2 < 0) || (H2 > 9) ||
                (M1 < 0) || (M1 > 9) || (M2 < 0) || (M2 > 9) ||
                (S1 < 0) || (S1 > 9) || (S2 < 0) || (S2 > 9))
                return DateTime.MinValue;
            int Hour = H1 * 10 + H2, Min = M1 * 10 + M2, Sec = S1 * 10 + S2;
            if ((Hour > 23) || (Min > 59) || (Sec > 60))
                return DateTime.MinValue;
            try
            {
                return new DateTime(Year, Month, Day, Hour, Min,
                    Math.Min(Sec, 59), DateTimeKind.Utc);
            }
            catch
            {
                return DateTime.MinValue;
            }
        }

        public static uint DecodeProtection(ushort Protection, bool IsDir) =>
            (Protection == DefaultProtection) ? (IsDir ? 0x1EDu : 0x1A4u) :
            (IsDir ? 0x1EDu : 0x1A4u);

        public static ushort EncodeProtection(uint Mode) => DefaultProtection;

        public static string FormatUic(ushort Uic) =>
            String.Format(CultureInfo.InvariantCulture, "[{0:D3},{1:D3}]",
                (Uic >> 8) & 0xFF, Uic & 0xFF);
    }

    public sealed class Ods1Home
    {
        public ushort Ibsz;
        public uint Iblb;
        public ushort Fmax;
        public ushort Sbcl;
        public ushort Dvty;
        public ushort Vlev;
        public string VolumeName = "";
        public ushort Vown;
        public ushort Vpro;
        public ushort Vcha;
        public ushort Fpro;
        public string IndName = "";
        public string IndOwner = "";
        public string Format = "";
        public string DateText = "";
        public bool IsPrimary;

        public static bool TryParse(byte[] Block, out Ods1Home H)
        {
            H = null;
            if ((Block == null) || (Block.Length < 512) ||
                !Ods1Format.CheckChecksum(Block))
                return false;
            ushort Chk1 = Ods1Format.ReadU16(Block, 58);
            if (Chk1 != Ods1Format.Checksum(Block, 29))
                return false;
            var O = new Ods1Home
            {
                Ibsz = Ods1Format.ReadU16(Block, 0),
                Iblb = ((uint)Ods1Format.ReadU16(Block, 2) << 16) |
                    Ods1Format.ReadU16(Block, 4),
                Fmax = Ods1Format.ReadU16(Block, 6),
                Sbcl = Ods1Format.ReadU16(Block, 8),
                Dvty = Ods1Format.ReadU16(Block, 10),
                Vlev = Ods1Format.ReadU16(Block, 12),
                VolumeName = Ods1Format.ReadTrimmed(Block, 14, 12),
                Vown = Ods1Format.ReadU16(Block, 30),
                Vpro = Ods1Format.ReadU16(Block, 32),
                Vcha = Ods1Format.ReadU16(Block, 34),
                Fpro = Ods1Format.ReadU16(Block, 36),
                IndName = Ods1Format.ReadTrimmed(Block, 472, 12),
                IndOwner = Ods1Format.ReadTrimmed(Block, 484, 12),
                Format = Ods1Format.ReadTrimmed(Block, 496, 12),
                DateText = Ods1Format.ReadTrimmed(Block, 60, 14)
            };
            if ((O.Ibsz == 0) || (O.Iblb == 0) || (O.Fmax <= Ods1Format.ReservedFiles) ||
                (O.Sbcl == 0) || ((O.Vlev >> 8) != 1) ||
                ((O.Vlev & 0xFF) == 0) ||
                (O.Format != Ods1Format.FormatName))
                return false;
            H = O;
            return true;
        }

        public byte[] Build()
        {
            byte[] B = new byte[512];
            Ods1Format.WriteU16(B, 0, Ibsz);
            Ods1Format.WriteU16(B, 2, (ushort)(Iblb >> 16));
            Ods1Format.WriteU16(B, 4, (ushort)Iblb);
            Ods1Format.WriteU16(B, 6, Fmax);
            Ods1Format.WriteU16(B, 8, Sbcl);
            Ods1Format.WriteU16(B, 10, Dvty);
            Ods1Format.WriteU16(B, 12, Vlev);
            Ods1Format.PadFields(B, 14, 12, VolumeName, 0);
            Ods1Format.WriteU16(B, 30, Vown);
            Ods1Format.WriteU16(B, 32, Vpro);
            Ods1Format.WriteU16(B, 34, Vcha);
            Ods1Format.WriteU16(B, 36, Fpro);
            B[44] = 7;
            B[45] = 5;
            B[46] = 3;
            Ods1Format.WriteU16(B, 58, Ods1Format.Checksum(B, 29));
            string Dt = (DateText ?? "");
            for (int I = 0; I < 14; I++)
                B[60 + I] = 0;
            int CopyLen = Math.Min(14, Dt.Length);
            for (int I = 0; I < CopyLen; I++)
                B[60 + I] = (byte)Dt[I];
            Ods1Format.PadFields(B, 472, 12, IndName);
            Ods1Format.PadFields(B, 484, 12, IndOwner);
            Ods1Format.PadFields(B, 496, 12, Ods1Format.FormatName);
            Ods1Format.UpdateChecksum(B);
            return B;
        }
    }

    public sealed class Ods1Extent
    {
        public uint StartLbn;
        public uint BlockCount;
    }

    public sealed class Ods1DirEntry
    {
        public ushort FileNum;
        public ushort Seq;
        public ushort Rvn;
        public string Name = "";
        public string Type = "";
        public ushort Version;

        public bool IsDirectory =>
            String.Equals(Type, "DIR", StringComparison.OrdinalIgnoreCase);

        public string FullName =>
            (Type.Length == 0) ? Name : Name + "." + Type;

        public static bool TryParse(byte[] Data, int Offset, out Ods1DirEntry E)
        {
            E = null;
            if ((Data == null) || (Offset < 0) || (Offset + 16 > Data.Length))
                return false;
            ushort Num = Ods1Format.ReadU16(Data, Offset);
            ushort Seq = Ods1Format.ReadU16(Data, Offset + 2);
            ushort Rvn = Ods1Format.ReadU16(Data, Offset + 4);
            var Words = new[]
            {
                Ods1Format.ReadU16(Data, Offset + 6),
                Ods1Format.ReadU16(Data, Offset + 8),
                Ods1Format.ReadU16(Data, Offset + 10)
            };
            string Base = Ods1Format.DecodeRad50(Words, 3);
            string Type = Ods1Format.DecodeRad50(
                new[] { Ods1Format.ReadU16(Data, Offset + 12) }, 1);
            ushort Ver = Ods1Format.ReadU16(Data, Offset + 14);
            E = new Ods1DirEntry
            {
                FileNum = Num, Seq = Seq, Rvn = Rvn,
                Name = Base, Type = Type, Version = Ver
            };
            return Num != 0;
        }

        public void Write(byte[] Data, int Offset)
        {
            Ods1Format.WriteU16(Data, Offset, FileNum);
            Ods1Format.WriteU16(Data, Offset + 2, Seq);
            Ods1Format.WriteU16(Data, Offset + 4, Rvn);
            if (!Ods1Format.TryEncodeRad50(Name, 3, out ushort[] N))
                throw new InvalidOperationException("Invalid RAD50 file name");
            for (int I = 0; I < 3; I++)
                Ods1Format.WriteU16(Data, Offset + 6 + I * 2, N[I]);
            if (!Ods1Format.TryEncodeRad50(Type, 1, out ushort[] T))
                throw new InvalidOperationException("Invalid RAD50 file type");
            Ods1Format.WriteU16(Data, Offset + 12, T[0]);
            Ods1Format.WriteU16(Data, Offset + 14, Version);
        }
    }

    public sealed class Ods1FileHeader
    {
        public int IdOffset = 23;
        public int MpOffset = 46;
        public ushort FileNum;
        public ushort Seq;
        public ushort Flev = Ods1Format.StructureLevel;
        public ushort OwnerUic;
        public ushort Protection = Ods1Format.DefaultProtection;
        public byte Ucha;
        public byte Scha;
        public byte RecordType;
        public byte RecordAttrib;
        public ushort RecordSize;
        public ushort EndBlock;
        public ushort HiBlock;
        public ushort FirstFree;
        public string Name = "";
        public string Type = "";
        public ushort Version = 1;
        public ushort Revision;
        public DateTime Created;
        public DateTime Modified;
        public ushort ExtFileNum;
        public ushort ExtFileSeq;
        public byte Ctsz = 1;
        public byte Lbsz = 3;
        public byte MapUseBytes;
        public readonly List<Ods1Extent> Extents = new List<Ods1Extent>();

        public bool IsDirectory => (Ucha & 0x80) != 0;
        public string IdentFileName =>
            String.IsNullOrEmpty(Type) ? Name : Name + "." + Type;

        public long FileSize
        {
            get
            {
                if (EndBlock == 0)
                    return 0;
                if (FirstFree == 0)
                    return (long)EndBlock * 512L;
                return ((long)EndBlock - 1L) * 512L + FirstFree;
            }
        }

        public static bool TryParse(byte[] Block, out Ods1FileHeader H,
            bool ParseMap = true)
        {
            H = null;
            if ((Block == null) || (Block.Length < 512) ||
                !Ods1Format.CheckChecksum(Block))
                return false;
            int Id = Block[0];
            int Mp = Block[1];
            if ((Id < 20) || (Mp <= Id) || (Mp >= 255) ||
                (Id * 2 + 38 > Mp * 2))
                return false;
            ushort Fnum = Ods1Format.ReadU16(Block, 2);
            ushort Flev = Ods1Format.ReadU16(Block, 6);
            if ((Fnum == 0) || ((Flev >> 8) != 1) ||
                ((Flev & 0xFF) == 0))
                return false;
            var F = new Ods1FileHeader
            {
                IdOffset = Id, MpOffset = Mp,
                FileNum = Fnum,
                Seq = Ods1Format.ReadU16(Block, 4),
                Flev = Flev,
                OwnerUic = Ods1Format.ReadU16(Block, 8),
                Protection = Ods1Format.ReadU16(Block, 10),
                Ucha = Block[12],
                Scha = Block[13],
                RecordType = Block[14],
                RecordAttrib = Block[15],
                RecordSize = Ods1Format.ReadU16(Block, 16),
                EndBlock = Ods1Format.ReadU16(Block, 20),
                HiBlock = Ods1Format.ReadU16(Block, 24),
                FirstFree = Ods1Format.ReadU16(Block, 26)
            };
            int Ident = Id * 2;
            if (Ident + 10 <= Block.Length)
            {
                string Base = Ods1Format.DecodeRad50(new[]
                {
                    Ods1Format.ReadU16(Block, Ident),
                    Ods1Format.ReadU16(Block, Ident + 2),
                    Ods1Format.ReadU16(Block, Ident + 4)
                }, 3);
                string Type = Ods1Format.DecodeRad50(new[]
                {
                    Ods1Format.ReadU16(Block, Ident + 6)
                }, 1);
                if ((Base.Length == 0) &&
                    (Ods1Format.ReadU16(Block, Ident) == 0))
                    return false;
                F.Name = Base;
                F.Type = Type;
                F.Version = Ods1Format.ReadU16(Block, Ident + 8);
                F.Revision = Ods1Format.ReadU16(Block, Ident + 10);
            }
            if (Ident + 38 <= Block.Length)
            {
                F.Modified = Ods1Format.ReadDateTime(Block, Ident + 12, Ident + 19);
                F.Created = Ods1Format.ReadDateTime(Block, Ident + 25, Ident + 32);
            }
            if ((ParseMap) && !TryParseMap(Block, F))
                return false;
            H = F;
            return true;
        }

        private static bool TryParseMap(byte[] Block, Ods1FileHeader F)
        {
            int Mp = F.MpOffset * 2;
            if ((Mp < 0) || (Mp + 10 > 512))
                return false;
            F.ExtFileNum = Ods1Format.ReadU16(Block, Mp + 2);
            F.ExtFileSeq = Ods1Format.ReadU16(Block, Mp + 4);
            F.Ctsz = Block[Mp + 6];
            F.Lbsz = Block[Mp + 7];
            F.MapUseBytes = Block[Mp + 8];
            int PtrSize = F.Ctsz + F.Lbsz;
            if ((F.Ctsz != 1) || (F.Lbsz != 3))
                return false;
            int Count = F.MapUseBytes / 2;
            if ((F.MapUseBytes % 2) != 0)
                return false;
            int Off = Mp + 10;
            for (int I = 0; I < Count; I++)
            {
                if (Off + 4 > 512)
                    return false;
                byte B0 = Block[Off];
                byte B1 = Block[Off + 1];
                byte B2 = Block[Off + 2];
                byte B3 = Block[Off + 3];
                Off += 4;
                uint Blocks = (uint)B1 + 1u;
                uint Lbn = ((uint)B0 << 16) | ((uint)B3 << 8) | B2;
                F.Extents.Add(new Ods1Extent { StartLbn = Lbn, BlockCount = Blocks });
            }
            return true;
        }

        public byte[] Build()
        {
            byte[] B = new byte[512];
            if (MpOffset != 46 || IdOffset != 23)
            {
                IdOffset = 23;
                MpOffset = 46;
            }
            B[0] = (byte)IdOffset;
            B[1] = (byte)MpOffset;
            Ods1Format.WriteU16(B, 2, FileNum);
            Ods1Format.WriteU16(B, 4, Seq);
            Ods1Format.WriteU16(B, 6, Flev);
            Ods1Format.WriteU16(B, 8, OwnerUic);
            Ods1Format.WriteU16(B, 10, Protection);
            B[12] = Ucha;
            B[13] = Scha;
            B[14] = RecordType;
            B[15] = RecordAttrib;
            Ods1Format.WriteU16(B, 16, RecordSize);
            Ods1Format.WriteU16(B, 20, EndBlock);
            Ods1Format.WriteU16(B, 24, HiBlock);
            Ods1Format.WriteU16(B, 26, FirstFree);

            int Ident = IdOffset * 2;
            if (!Ods1Format.TryEncodeRad50(Name, 3, out ushort[] N) ||
                !Ods1Format.TryEncodeRad50(Type, 1, out ushort[] T))
                throw new InvalidOperationException("Invalid RAD50 header name");
            for (int I = 0; I < 3; I++)
                Ods1Format.WriteU16(B, Ident + I * 2, N[I]);
            Ods1Format.WriteU16(B, Ident + 6, T[0]);
            Ods1Format.WriteU16(B, Ident + 8, Version);
            Ods1Format.WriteU16(B, Ident + 10, Revision);
            Ods1Format.TryWriteDateTime(B, Ident + 12, Ident + 19, Modified);
            Ods1Format.TryWriteDateTime(B, Ident + 25, Ident + 32, Created);

            if ((Ctsz != 1) || (Lbsz != 3))
                throw new InvalidOperationException("Unsupported ODS-1 map format");
            var Pointers = new List<(uint Lbn, uint Count)>();
            foreach (Ods1Extent E in Extents)
            {
                if ((E.BlockCount == 0) || (E.BlockCount > 256))
                    throw new InvalidOperationException("Invalid ODS-1 extent size");
                Pointers.Add((E.StartLbn, E.BlockCount));
            }
            if (Pointers.Count > 102)
                throw new InvalidOperationException("ODS-1 map area overflow");
            int Mp = MpOffset * 2;
            Ods1Format.WriteU16(B, Mp + 2, ExtFileNum);
            Ods1Format.WriteU16(B, Mp + 4, ExtFileSeq);
            B[Mp + 6] = 1;
            B[Mp + 7] = 3;
            B[Mp + 8] = (byte)(Pointers.Count * 2);
            B[Mp + 9] = 0xCC;
            int Off = Mp + 10;
            foreach (var P in Pointers)
            {
                B[Off++] = (byte)((P.Lbn >> 16) & 0xFF);
                B[Off++] = (byte)(P.Count - 1);
                B[Off++] = (byte)(P.Lbn & 0xFF);
                B[Off++] = (byte)((P.Lbn >> 8) & 0xFF);
            }
            Ods1Format.UpdateChecksum(B);
            return B;
        }

        public void SetExtents(uint StartLbn, uint Blocks)
        {
            Extents.Clear();
            uint Left = Blocks;
            uint Cur = StartLbn;
            while (Left > 0)
            {
                uint Take = Math.Min(Left, 256u);
                Extents.Add(new Ods1Extent { StartLbn = Cur, BlockCount = Take });
                Cur += Take;
                Left -= Take;
            }
        }
    }
}
