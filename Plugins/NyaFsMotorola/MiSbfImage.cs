using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsMotorola
{
    /// <summary>
    /// Motorola "Multi-Interface Super File CSF" SBF (Android-era phones, e.g.
    /// Droid A855 and RIZR Z8). The container starts with a 0x300-byte header
    /// ("Multi-Interface", "Multi-Interface Super File CSF" @0x1C0), followed by
    /// a table of 0x20-byte records:
    ///
    ///   +0x08  u16 start address high word
    ///   +0x0A  u16 end address low word
    ///   +0x0C  u16 end address high word
    ///   +0x0E  u16 flags
    ///   +0x16  u16 type
    ///   +0x18  u16 sub-type
    ///   +0x1E  u16 checksum
    ///
    /// The payload follows the table (0x300 + count * 0x20) and contains P2K
    /// code groups (sometimes separated by raw/compressed ranges). A group is
    /// matched to a record when its 32-bit start/end address (the end is
    /// inclusive) equal the high/low words stored in that record. Read-only.
    /// </summary>
    public sealed class MiSbfImage
    {
        public const string Magic = "Multi-Interface";
        public const string CsfMagic = "Multi-Interface Super File CSF";
        public const int HeaderSize = 0x300;
        public const int RecordSize = 0x20;
        public const long MaxSize = 1024L * 1024 * 1024;

        public sealed class Record
        {
            public int Index;
            public ushort StartHigh;
            public ushort EndLow;
            public ushort EndHigh;
            public ushort Flags;
            public ushort Kind;
            public ushort SubKind;
            public ushort Crc;
            public bool Matched;

            public long StartAddress => (long)StartHigh << 16;
            public long EndAddress => ((long)EndHigh << 16) | EndLow;
            public long SizeEstimate => EndAddress - StartAddress + 1;
        }

        public sealed class Group
        {
            public int RecordIndex;
            public long HeaderOffset;
            public long DataOffset;
            public int Size;
            public uint Address;
        }

        public readonly byte[] Raw;
        public readonly string Version;
        public readonly string BuildDate;
        public readonly int Count;
        public readonly int DataStart;
        public readonly Record[] Records;
        public readonly Group[] Groups;
        public readonly int UnmatchedRecords;

        private MiSbfImage(byte[] Raw, string Version, string BuildDate, int Count, int DataStart,
            Record[] Records, Group[] Groups)
        {
            this.Raw = Raw;
            this.Version = Version;
            this.BuildDate = BuildDate;
            this.Count = Count;
            this.DataStart = DataStart;
            this.Records = Records;
            this.Groups = Groups;
            foreach (var Record in Records)
                if (!Record.Matched)
                    UnmatchedRecords++;
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static MiSbfImage TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < HeaderSize + RecordSize) || (Data.Length > MaxSize))
                return null;

            if (Encoding.ASCII.GetString(Data, 0, Magic.Length) != Magic)
                return null;
            if ((Data.Length < 0x1C0 + CsfMagic.Length) ||
                (Encoding.ASCII.GetString(Data, 0x1C0, CsfMagic.Length) != CsfMagic))
                return null;

            var Count = ReadU16Le(Data, 0x300);
            if ((Count < 1) || (Count > 4096))
                return null;

            var DataStart = HeaderSize + (Count * RecordSize);
            if (DataStart > Data.Length)
                return null;

            // The first record starts with a type word (0x2303) shared by all
            // known Multi-Interface files.
            if (ReadU16Le(Data, 0x304) != 0x2303)
                return null;

            var Records = new Record[Count];
            for (var I = 0; I < Count; I++)
            {
                var Offset = HeaderSize + (I * RecordSize);
                var Record = new Record
                {
                    Index = I,
                    StartHigh = ReadU16Le(Data, Offset + 8),
                    EndLow = ReadU16Le(Data, Offset + 10),
                    EndHigh = ReadU16Le(Data, Offset + 12),
                    Flags = ReadU16Le(Data, Offset + 14),
                    Kind = ReadU16Le(Data, Offset + 0x16),
                    SubKind = ReadU16Le(Data, Offset + 0x18),
                    Crc = ReadU16Le(Data, Offset + 0x1E)
                };

                if (Record.EndAddress < Record.StartAddress)
                    return null;

                Records[I] = Record;
            }

            var Candidates = SbfImage.ScanGroups(Data, DataStart, Data.Length);
            var Groups = new List<Group>();
            var UsedHeaders = new HashSet<long>();

            foreach (var Record in Records)
            {
                Group Best = null;
                foreach (var Candidate in Candidates)
                {
                    if (UsedHeaders.Contains(Candidate.HeaderOffset))
                        continue;

                    var End = (long)Candidate.Address + Candidate.Size - 1;
                    if ((Candidate.Address >> 16) != Record.StartHigh)
                        continue;
                    if ((End >> 16) != Record.EndHigh)
                        continue;
                    if ((End & 0xFFFF) != Record.EndLow)
                        continue;

                    if ((Best == null) || (Candidate.HeaderOffset < Best.HeaderOffset))
                        Best = new Group
                        {
                            RecordIndex = Record.Index,
                            HeaderOffset = Candidate.HeaderOffset,
                            DataOffset = Candidate.DataOffset,
                            Size = Candidate.Size,
                            Address = Candidate.Address
                        };
                }

                if (Best != null)
                {
                    Record.Matched = true;
                    UsedHeaders.Add(Best.HeaderOffset);
                    Groups.Add(Best);
                }
            }

            return new MiSbfImage(Data, ReadAscii(Data, 0x100, 16), ReadAscii(Data, 0x140, 64),
                Count, DataStart, Records, Groups.ToArray());
        }

        private static ushort ReadU16Le(byte[] Data, int Offset) =>
            (ushort)(Data[Offset] | (Data[Offset + 1] << 8));

        private static string ReadAscii(byte[] Data, int Offset, int Length)
        {
            var End = Offset;
            var Max = Math.Min(Offset + Length, Data.Length);
            while ((End < Max) && (Data[End] != 0))
                End++;

            return Encoding.ASCII.GetString(Data, Offset, End - Offset).Trim();
        }
    }
}
