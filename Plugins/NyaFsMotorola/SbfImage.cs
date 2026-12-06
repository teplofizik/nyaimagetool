using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsMotorola
{
    /// <summary>
    /// Motorola P2K "Superfile" (.sbf). The file is a small text header followed
    /// by code groups. Every group has a 16-byte header:
    ///
    ///   0x00  5 bytes (padding / descriptor prefix)
    ///   0x05  "03 02 01 00"
    ///   0x09  u24 BE - payload size
    ///   0x0C  u32 BE - load address
    ///   0x10  payload
    ///
    /// Groups are stored back-to-back with a small (13-byte) gap between the
    /// payload end and the next group header. This matches the P2K E398 sample
    /// and the output of SBF-Recalc / Flash &amp; Backup. Read-only.
    /// </summary>
    public sealed class SbfImage
    {
        public const string Magic = "P2K Superfile";
        public const long MaxSize = 512L * 1024 * 1024;
        private static readonly byte[] GroupMagic = { 0x03, 0x02, 0x01, 0x00 };

        public sealed class Section
        {
            public int Index;
            public long HeaderOffset;
            public long DataOffset;
            public int Size;
            public uint Address;
        }

        public readonly byte[] Raw;
        public readonly string Version;
        public readonly string BuildDate;
        public readonly Section[] Sections;

        private SbfImage(byte[] Raw, string Version, string BuildDate, Section[] Sections)
        {
            this.Raw = Raw;
            this.Version = Version;
            this.BuildDate = BuildDate;
            this.Sections = Sections;
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static SbfImage TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < 0x300) || (Data.Length > MaxSize))
                return null;

            if (Encoding.ASCII.GetString(Data, 0, Magic.Length) != Magic)
                return null;

            var Version = ReadAscii(Data, 0x100, 16);
            var BuildDate = ReadAscii(Data, 0x140, 64);

            var Candidates = ScanGroups(Data, 5, Data.Length);
            if (Candidates.Length == 0)
                return null;

            // Pick the longest chain that reaches EOF (allowing a small trailer).
            // Random "03 02 01 00" bytes inside the payload do not chain.
            List<Section> Best = null;
            foreach (var Start in Candidates)
            {
                var Chain = new List<Section> { Start };
                var Current = Start;

                while (true)
                {
                    var Expected = Current.DataOffset + Current.Size;
                    if (Data.Length - Expected <= 0x100)
                        break;

                    Section Next = null;
                    foreach (var Candidate in Candidates)
                    {
                        if ((Candidate.HeaderOffset >= Expected) &&
                            (Candidate.HeaderOffset - Expected <= 0x200))
                        {
                            Next = Candidate;
                            break;
                        }
                    }

                    if (Next == null)
                        break;

                    Chain.Add(Next);
                    Current = Next;
                }

                var End = Current.DataOffset + Current.Size;
                if ((Data.Length - End <= 0x100) && ((Best == null) || (Chain.Count > Best.Count)))
                    Best = Chain;
            }

            if ((Best == null) || (Best.Count == 0))
                return null;

            Best.Sort((A, B) => A.HeaderOffset.CompareTo(B.HeaderOffset));
            for (var I = 0; I < Best.Count; I++)
                Best[I].Index = I;

            return new SbfImage(Data, Version, BuildDate, Best.ToArray());
        }

        /// <summary>
        /// Scan a byte range for P2K code-group headers (without requiring the
        /// "P2K Superfile" magic). Used by both the P2K and Multi-Interface SBF
        /// readers; the caller decides how to chain/filter the candidates.
        /// </summary>
        public static Section[] ScanGroups(byte[] Data, int Start, int End)
        {
            if ((Data == null) || (Data.Length < 11))
                return Array.Empty<Section>();

            var From = Math.Max(0, Start);
            var To = Math.Min(End, Data.Length);
            var Result = new List<Section>();

            for (var I = From; I + 11 <= To; I++)
            {
                if ((Data[I] != GroupMagic[0]) || (Data[I + 1] != GroupMagic[1]) ||
                    (Data[I + 2] != GroupMagic[2]) || (Data[I + 3] != GroupMagic[3]))
                    continue;

                var Size = (Data[I + 4] << 16) | (Data[I + 5] << 8) | Data[I + 6];
                var Address = ReadU32Be(Data, I + 7);
                var DataOffset = I + 11;

                if ((Size <= 0) || (DataOffset + (long)Size > To))
                    continue;

                Result.Add(new Section
                {
                    HeaderOffset = I - 5,
                    DataOffset = DataOffset,
                    Size = Size,
                    Address = Address
                });
            }

            return Result.ToArray();
        }

        private static string ReadAscii(byte[] Data, int Offset, int Length)
        {
            var End = Offset;
            var Max = Math.Min(Offset + Length, Data.Length);
            while ((End < Max) && (Data[End] != 0))
                End++;

            return Encoding.ASCII.GetString(Data, Offset, End - Offset).Trim();
        }

        private static uint ReadU32Be(byte[] Data, int Offset) =>
            ((uint)Data[Offset] << 24) | ((uint)Data[Offset + 1] << 16) |
            ((uint)Data[Offset + 2] << 8) | Data[Offset + 3];
    }
}
