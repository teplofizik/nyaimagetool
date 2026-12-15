using System;
using System.Collections.Generic;
using System.Text;
using NyaFs.ImageFormat;

namespace NyaFsWhatsMiner
{
    /// <summary>
    /// MicroBT WhatsMiner all-in-one firmware package (`Whatsminer-M*x-all-*.bin`).
    ///
    /// Layout (little-endian):
    ///   0x00  magic 0xAE640A3F
    ///   0x08  build timestamp (u32)
    ///   0x10  total payload size / trailer hint
    ///   0x14  table record count
    ///   0x18  record size hint (0x30)
    ///   0x28/0x38  constant metadata sizes
    ///   0x80  variable records: printable name(s) followed by (offset, size)
    ///   ...   payloads, contiguous up to EOF
    ///
    /// Payload records are not a fixed struct: single names ("h6os", "h616")
    /// and two-part names ("1920" + "h3"/"h6os"/"h616") share the same
    /// (offset,size) pair.  We scan the small header table and group names by
    /// their pair, which is stable across M2x/M3x/M5x packages.
    /// </summary>
    public sealed class WhatsMinerImage
    {
        public const uint Magic = 0xAE640A3F;
        private const int HeaderLimit = 0x800;
        private const int MinPayload = 0x1000;
        private const long MinPayloadOffset = 0x10000;

        public sealed class Payload
        {
            public string Name;
            public long Offset;
            public long Size;
        }

        public readonly uint Timestamp;
        public readonly uint RecordCount;
        public readonly Payload[] Payloads;

        private WhatsMinerImage(uint Timestamp, uint RecordCount, Payload[] Payloads)
        {
            this.Timestamp = Timestamp;
            this.RecordCount = RecordCount;
            this.Payloads = Payloads;
        }

        public static bool Detect(ImageData Image) =>
            (Image != null) && (Image.Length >= 0x100) && (Image.ReadUInt32(0) == Magic);

        public static WhatsMinerImage TryParse(ImageData Image)
        {
            if (!Detect(Image))
                return null;

            var HeaderSize = (int)Math.Min(Image.Length, HeaderLimit);
            var Header = Image.ReadArray(0, HeaderSize);
            var Timestamp = ReadU32(Header, 0x08);
            var RecordCount = ReadU32(Header, 0x14);

            var Tokens = ReadTokens(Header);
            var Groups = new Dictionary<string, List<string>>();
            var Offsets = new Dictionary<string, (long Offset, long Size)>();

            foreach (var Token in Tokens)
            {
                if (!TryFindPair(Header, Token.End, Image.Length, out var Offset, out var Size))
                    continue;

                var Key = Offset.ToString() + ":" + Size.ToString();
                if (!Groups.TryGetValue(Key, out var Names))
                {
                    Names = new List<string>();
                    Groups[Key] = Names;
                    Offsets[Key] = (Offset, Size);
                }

                if (!Names.Contains(Token.Name))
                    Names.Add(Token.Name);
            }

            var Payloads = new List<Payload>();
            foreach (var Pair in Groups)
            {
                var Range = Offsets[Pair.Key];
                var Name = String.Join("-", Pair.Value);

                Payloads.Add(new Payload
                {
                    Name = String.IsNullOrEmpty(Name) ? "payload" + (Payloads.Count + 1) : Name,
                    Offset = Range.Offset,
                    Size = Range.Size
                });
            }

            if (Payloads.Count == 0)
                return null;

            Payloads.Sort((A, B) => A.Offset.CompareTo(B.Offset));

            // Real packages lay payloads out contiguously; overlapping ranges
            // mean the table heuristic matched unrelated bytes.
            for (int I = 1; I < Payloads.Count; I++)
            {
                if (Payloads[I].Offset < Payloads[I - 1].Offset + Payloads[I - 1].Size)
                    return null;
            }

            return new WhatsMinerImage(Timestamp, RecordCount, Payloads.ToArray());
        }

        private sealed class Token
        {
            public string Name;
            public int End;
        }

        private static List<Token> ReadTokens(byte[] Header)
        {
            var Result = new List<Token>();
            var Index = 0x80;

            while (Index < Header.Length)
            {
                if (!IsPrintable(Header[Index]))
                {
                    Index++;
                    continue;
                }

                var Start = Index;
                while ((Index < Header.Length) && IsPrintable(Header[Index]) && (Index - Start < 32))
                    Index++;

                if (Index - Start >= 2)
                {
                    Result.Add(new Token
                    {
                        Name = Encoding.ASCII.GetString(Header, Start, Index - Start),
                        End = Index
                    });
                }
                else
                {
                    Index = Start + 1;
                }
            }

            return Result;
        }

        private static bool TryFindPair(byte[] Header, int Start, long FileLength,
            out long Offset, out long Size)
        {
            Offset = 0;
            Size = 0;

            var P = Start;
            while ((P % 4) != 0)
                P++;

            for (; (P + 8 <= Header.Length) && (P < Start + 0x40); P += 4)
            {
                var Off = ReadU32(Header, P);
                var Len = ReadU32(Header, P + 4);

                if ((Len >= MinPayload) && (Off >= MinPayloadOffset) &&
                    ((Off % 4) == 0) && (Off + (long)Len <= FileLength))
                {
                    Offset = Off;
                    Size = Len;
                    return true;
                }
            }

            return false;
        }

        private static bool IsPrintable(byte Value) => (Value >= 32) && (Value <= 126);

        private static uint ReadU32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) |
                (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));
    }
}
