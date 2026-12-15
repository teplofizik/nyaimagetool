using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsFlashLayout.Types
{
    public enum FlashLayoutSource
    {
        MtdParts,
        Heuristic
    }

    public sealed class FlashRegion
    {
        public readonly string Name;
        public readonly long Offset;
        public readonly long Size;

        public FlashRegion(string Name, long Offset, long Size)
        {
            this.Name = Name;
            this.Offset = Offset;
            this.Size = Size;
        }

        public long End => Offset + Size;

        public override string ToString() => $"{Name} @{Offset:x}+{Size:x}";
    }

    /// <summary>
    /// Raw SPI-NOR flash dump layout used by IP cameras (Ingenic T20/T23/T31/T32/T41,
    /// Anyka, Goke, Rockchip RV1103, Allwinner V837S and similar).
    ///
    /// There is no single container header: the partition map comes either from an
    /// <c>mtdparts=</c> string stored in the U-Boot environment / kernel command line,
    /// or, when that is unavailable, from the bootloader signature plus a heuristic
    /// scan for uImage / FDT / SquashFS / ROMFS / Android boot anchors.
    /// </summary>
    public sealed class FlashLayout
    {
        public const int MinSize = 1024 * 1024;

        private const int MaxMtdPartsLength = 1024;
        private const long MaxMtdPartsSearch = 16L * 1024 * 1024;

        public readonly bool Valid;
        public readonly FlashLayoutSource Source;
        public readonly string Device;
        public readonly string MtdParts;
        public readonly FlashRegion[] Regions;

        private FlashLayout(bool Valid, FlashLayoutSource Source, string Device, string MtdParts, FlashRegion[] Regions)
        {
            this.Valid = Valid;
            this.Source = Source;
            this.Device = Device;
            this.MtdParts = MtdParts;
            this.Regions = Regions ?? Array.Empty<FlashRegion>();
        }

        public long Covered
        {
            get
            {
                long Result = 0;
                foreach (var Region in Regions)
                    Result += Region.Size;
                return Result;
            }
        }

        public static bool TryParse(byte[] Data, out FlashLayout Layout) =>
            TryParse(Data, 0, (Data != null) ? Data.Length : 0, out Layout);

        /// <summary>Parse a view over <paramref name="Data"/>; region offsets are relative to the view.</summary>
        public static bool TryParse(byte[] Data, int Offset, int Length, out FlashLayout Layout)
        {
            Layout = null;
            if ((Data == null) || (Offset < 0) || (Length < MinSize) || ((long)Offset + Length > Data.Length))
                return false;

            var Best = (FlashLayout)null;
            var BestScore = int.MinValue;

            foreach (var Candidate in CollectMtdParts(Data, Offset, Length))
            {
                if (!TryParseMtdParts(Candidate.Text, Length, out var Device, out var Regions, out var FixedEnd, out var HasFill))
                    continue;
                if (!CandidateFits(Length, FixedEnd, HasFill))
                    continue;

                var Score = ScoreRegions(Data, Offset, Regions);
                if (HasFill)
                    Score += 1;
                else if (Math.Abs(FixedEnd - Length) <= 65536)
                    Score += 4;

                if (Score > BestScore)
                {
                    BestScore = Score;
                    Best = new FlashLayout(true, FlashLayoutSource.MtdParts, Device, Candidate.Text,
                        Normalize(Regions));
                }
            }

            if (Best != null)
            {
                Layout = Best;
                return true;
            }

            if (!LooksLikeRawFlashBoot(Data, Offset, Length))
                return false;

            var Anchors = FindHeuristicAnchors(Data, Offset, Length);
            var Regions2 = BuildHeuristicRegions(Anchors, Length);
            if ((Regions2 == null) || (Regions2.Count < 2))
                return false;

            Layout = new FlashLayout(true, FlashLayoutSource.Heuristic, null, null, Normalize(Regions2));
            return true;
        }

        // ---------------------------------------------------------------- mtdparts

        private sealed class MtdCandidate
        {
            public readonly int Offset;
            public readonly string Text;

            public MtdCandidate(int Offset, string Text)
            {
                this.Offset = Offset;
                this.Text = Text;
            }
        }

        private static bool IsMtdChar(byte Value) =>
            ((Value >= (byte)'0') && (Value <= (byte)'9')) ||
            ((Value >= (byte)'A') && (Value <= (byte)'Z')) ||
            ((Value >= (byte)'a') && (Value <= (byte)'z')) ||
            (Value == (byte)':') || (Value == (byte)',') || (Value == (byte)'(') ||
            (Value == (byte)')') || (Value == (byte)'@') || (Value == (byte)'-') ||
            (Value == (byte)'.') || (Value == (byte)'_') || (Value == (byte)';');

        private static List<MtdCandidate> CollectMtdParts(byte[] Data, int Offset, int Length)
        {
            var Result = new List<MtdCandidate>();
            var Marker = Encoding.ASCII.GetBytes("mtdparts=");
            var End = Offset + Length;
            var Limit = Offset + (int)Math.Min(Length / 2, MaxMtdPartsSearch);
            var Position = Offset;

            while (Position < Limit)
            {
                var Relative = Data.AsSpan(Position, End - Position).IndexOf(Marker);
                if (Relative < 0)
                    break;

                var Hit = Position + Relative;
                var Start = Hit + Marker.Length;
                while (((Start + Marker.Length) <= End) && MatchAt(Data, Start, "mtdparts="))
                    Start += Marker.Length;

                var Stop = Start;
                while ((Stop < End) && ((Stop - Start) < MaxMtdPartsLength) && IsMtdChar(Data[Stop]))
                    Stop++;

                if (Stop > Start)
                    Result.Add(new MtdCandidate(Hit, Encoding.ASCII.GetString(Data, Start, Stop - Start)));

                Position = (Stop > Start) ? Stop : Start;
            }

            return Result;
        }

        private static bool CandidateFits(int Length, long FixedEnd, bool HasFill)
        {
            if (Length < MinSize)
                return false;
            if (FixedEnd > Length)
                return false;
            if (HasFill)
                return true;

            var Slack = Length - FixedEnd;
            return Slack <= Math.Max(65536, Length / 100);
        }

        private static bool TryParseMtdParts(string Text, int Length,
            out string Device, out List<FlashRegion> Regions, out long FixedEnd, out bool HasFill)
        {
            Device = null;
            Regions = null;
            FixedEnd = 0;
            HasFill = false;

            var Colon = Text.IndexOf(':');
            if (Colon <= 0)
                return false;

            Device = Text.Substring(0, Colon).Trim();
            if ((Device.Length == 0) || (Device.IndexOf('<') >= 0))
                return false;

            var Body = Text.Substring(Colon + 1);
            var Semicolon = Body.IndexOf(';');
            if (Semicolon >= 0)
                Body = Body.Substring(0, Semicolon);

            var List = new List<FlashRegion>();
            long Cursor = 0;
            long Fixed = 0;
            var Fill = false;
            var Index = 0;

            while (Index < Body.Length)
            {
                if (Body[Index] == ',')
                {
                    Index++;
                    continue;
                }

                var IsFill = false;
                long Size;

                if (Body[Index] == '-')
                {
                    IsFill = true;
                    Size = 0;
                    Index++;
                }
                else if (!TryReadSize(Body, ref Index, out Size))
                {
                    return false;
                }

                long Position = Cursor;
                if ((Index < Body.Length) && (Body[Index] == '@'))
                {
                    Index++;
                    if (!TryReadSize(Body, ref Index, out Position))
                        return false;
                }

                if ((Index >= Body.Length) || (Body[Index] != '('))
                    return false;

                var Close = Body.IndexOf(')', Index + 1);
                if (Close < 0)
                    return false;

                var Name = SanitizeName(Body.Substring(Index + 1, Close - Index - 1));
                Index = Close + 1;

                if (IsFill)
                {
                    Fill = true;
                    if (Position >= Length)
                        break;
                    Size = Length - Position;
                }

                if ((Size <= 0) || (Position < 0) || (Position >= Length))
                {
                    if (!IsFill)
                        Cursor = Position + Math.Max(Size, 0);
                    continue;
                }

                var RegionStart = Position;
                var RegionEnd = Math.Min(Position + Size, (long)Length);
                if (RegionEnd <= RegionStart)
                    continue;

                // Some vendor maps append a pseudo-partition covering the whole device
                // (e.g. Sonoff "ALL"); exposing it would recursively re-detect the dump.
                if ((RegionStart == 0) && (RegionEnd >= Length))
                {
                    Cursor = Position + Size;
                    continue;
                }

                List.Add(new FlashRegion(Name, RegionStart, RegionEnd - RegionStart));

                if ((Position + Size) > Fixed)
                    Fixed = Position + Size;
                Cursor = Position + Size;
            }

            if (List.Count < 2)
                return false;

            Regions = List;
            FixedEnd = Fixed;
            HasFill = Fill;
            return true;
        }

        private static bool TryReadSize(string Text, ref int Index, out long Value)
        {
            Value = 0;
            var Start = Index;

            long Number;
            if ((Index + 1 < Text.Length) && (Text[Index] == '0') &&
                ((Text[Index + 1] == 'x') || (Text[Index + 1] == 'X')))
            {
                Index += 2;
                var HexStart = Index;
                while ((Index < Text.Length) && Uri.IsHexDigit(Text[Index]))
                    Index++;
                if (Index == HexStart)
                    return false;
                Number = Convert.ToInt64(Text.Substring(HexStart, Index - HexStart), 16);
            }
            else
            {
                var DigitStart = Index;
                while ((Index < Text.Length) && (Text[Index] >= '0') && (Text[Index] <= '9'))
                    Index++;
                if (Index == DigitStart)
                {
                    Index = Start;
                    return false;
                }
                Number = long.Parse(Text.Substring(DigitStart, Index - DigitStart));
            }

            long Multiplier = 1;
            if (Index < Text.Length)
            {
                switch (char.ToLowerInvariant(Text[Index]))
                {
                    case 'k': Multiplier = 1024L; Index++; break;
                    case 'm': Multiplier = 1024L * 1024; Index++; break;
                    case 'g': Multiplier = 1024L * 1024 * 1024; Index++; break;
                }
            }

            Value = Number * Multiplier;
            return true;
        }

        private static string SanitizeName(string Name)
        {
            if (String.IsNullOrEmpty(Name))
                return "part";

            var Builder = new StringBuilder(Name.Length);
            foreach (var C in Name.Trim())
            {
                if (char.IsLetterOrDigit(C) || (C == '.') || (C == '_') || (C == '-'))
                    Builder.Append(C);
                else
                    Builder.Append('_');
                if (Builder.Length >= 40)
                    break;
            }

            return (Builder.Length > 0) ? Builder.ToString() : "part";
        }

        private static FlashRegion[] Normalize(List<FlashRegion> Regions)
        {
            var Used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var Result = new List<FlashRegion>(Regions.Count);

            foreach (var Region in Regions)
            {
                var Name = Region.Name;
                var Candidate = Name;
                var Number = 1;
                while (!Used.Add(Candidate))
                    Candidate = Name + "#" + (Number++);

                Result.Add(new FlashRegion(Candidate, Region.Offset, Region.Size));
            }

            return Result.ToArray();
        }

        // ---------------------------------------------------------------- heuristic

        private enum AnchorKind
        {
            RomFs = 1,
            Fdt = 2,
            Jffs2 = 3,
            SquashFs = 4,
            ZImage = 5,
            Android = 6,
            UImage = 7,
            Jffs = 8,
            Broadcom = 9
        }

        private sealed class Anchor
        {
            public readonly AnchorKind Kind;
            public readonly long Offset;
            public readonly long Extent;

            public Anchor(AnchorKind Kind, long Offset, long Extent)
            {
                this.Kind = Kind;
                this.Offset = Offset;
                this.Extent = Extent;
            }
        }

        private static bool LooksLikeRawFlashBoot(byte[] Data, int Base, int Length)
        {
            if (Length < MinSize)
                return false;

            if ((Data[Base] == 0x06) && (Data[Base + 1] == 0x05) &&
                (Data[Base + 2] == 0x04) && (Data[Base + 3] == 0x03))
                return true;

            if ((Data[Base] == 0xF0) && (Data[Base + 1] == 0x00) &&
                (Data[Base + 2] == 0x00) && (Data[Base + 3] == 0xEA) &&
                (Data[Base + 4] == (byte)'e') && (Data[Base + 5] == (byte)'G') &&
                (Data[Base + 6] == (byte)'O') && (Data[Base + 7] == (byte)'N'))
                return true;

            if ((Length > 0x10008) && MatchAt(Data, Base + 0x10000, "RKNS"))
                return true;

            // Fullhan FH885x boot ("2BL*") and Goke/HiSilicon-style boot ("17KG").
            if ((Data[Base] == 0x32) && (Data[Base + 1] == 0x42) &&
                (Data[Base + 2] == 0x4C) && (Data[Base + 3] == 0x2A))
                return true;
            if ((Data[Base] == 0x31) && (Data[Base + 1] == 0x37) &&
                (Data[Base + 2] == 0x4B) && (Data[Base + 3] == 0x47))
                return true;

            // Realtek/ZTE GPON boot header (version string "6578" at 0x0C).
            if ((Data[Base] == 0x0B) && (Data[Base + 1] == 0xF0) &&
                (Data[Base + 2] == 0x00) && (Data[Base + 3] == 0x18))
                return true;

            // Broadcom router dumps: ARM branch vector plus a "BRCM" tag in the
            // boot area (TP-Link AX10 and similar BCM675x devices).
            if (Data[Base + 3] == 0xEA)
            {
                var TagEnd = Base + Math.Min(Length, 0x40000);
                if (ContainsAscii(Data, Base, TagEnd, "BRCM"))
                    return true;
            }

            return false;
        }

        private static bool ContainsAscii(byte[] Data, int Start, int End, string Text)
        {
            var Pattern = Encoding.ASCII.GetBytes(Text);
            var Limit = Math.Min(End, Data.Length);
            if ((Start < 0) || (Start + Pattern.Length > Limit))
                return false;

            return Data.AsSpan(Start, Limit - Start).IndexOf(Pattern) >= 0;
        }

        private static bool MatchAt(byte[] Data, int Offset, string Text)
        {
            if ((Offset < 0) || (Offset + Text.Length > Data.Length))
                return false;
            for (var I = 0; I < Text.Length; I++)
                if (Data[Offset + I] != (byte)Text[I])
                    return false;
            return true;
        }

        private static List<Anchor> FindHeuristicAnchors(byte[] Data, int Base, int Length)
        {
            var Result = new List<Anchor>();
            var End = Base + Length;

            ScanMagic(Data, Base, End, new byte[] { 0x27, 0x05, 0x19, 0x56 }, (Absolute) =>
            {
                if (TryUImage(Data, Absolute, End, out var Size))
                    Result.Add(new Anchor(AnchorKind.UImage, Absolute - Base, 64 + Size));
            });

            ScanMagic(Data, Base, End, Encoding.ASCII.GetBytes("ANDROID!"), (Absolute) =>
            {
                if (TryAndroid(Data, Absolute, End, out var Size))
                    Result.Add(new Anchor(AnchorKind.Android, Absolute - Base, Size));
            });

            ScanMagic(Data, Base, End, Encoding.ASCII.GetBytes("hsqs"), (Absolute) =>
            {
                if (TrySquashFs(Data, Absolute, End))
                    Result.Add(new Anchor(AnchorKind.SquashFs, Absolute - Base, 0));
            });

            // Broadcom "BRCM" tag: the header starts 0x0C bytes before the string.
            ScanMagic(Data, Base, End, Encoding.ASCII.GetBytes("BRCM"), (Absolute) =>
            {
                var Start = Absolute - 0x0C;
                if ((Start > Base) && (((Start - Base) % 0x1000) == 0))
                    Result.Add(new Anchor(AnchorKind.Broadcom, Start - Base, 0));
            });

            ScanMagic(Data, Base, End, new byte[] { 0xD0, 0x0D, 0xFE, 0xED }, (Absolute) =>
            {
                if (TryFdt(Data, Absolute, End, out var Total))
                    Result.Add(new Anchor(AnchorKind.Fdt, Absolute - Base, Total));
            });

            ScanMagic(Data, Base, End, Encoding.ASCII.GetBytes("-rom1fs-"), (Absolute) =>
            {
                if (TryRomFs(Data, Absolute, End))
                    Result.Add(new Anchor(AnchorKind.RomFs, Absolute - Base, 0));
            });

            ScanMagic(Data, Base, End, new byte[] { 0x18, 0x28, 0x6F, 0x01 }, (Absolute) =>
            {
                var Start = Absolute - 0x24;
                if ((Start >= Base) && (((Start - Base) % 0x10000) == 0) && TryZImage(Data, Start, End))
                    Result.Add(new Anchor(AnchorKind.ZImage, Start - Base, 0));
            });

            var Jffs = FindJffs(Data, Base, End);
            if (Jffs >= 0)
                Result.Add(new Anchor(AnchorKind.Jffs, Jffs, 0));

            // JFFS2 has no partition header. Internal erase blocks also start with a
            // cleanmarker node, so only the first block after the last known anchor is
            // treated as a separate (trailing) partition.
            if (Result.Count > 0)
            {
                var Last = 0L;
                foreach (var Anchor in Result)
                    if (Anchor.Offset > Last)
                        Last = Anchor.Offset;

                var Jffs2 = FindTrailingJffs2(Data, Base, End, Last);
                if (Jffs2 >= 0)
                    Result.Add(new Anchor(AnchorKind.Jffs2, Jffs2, 0));
            }

            Result.Sort((A, B) =>
            {
                var ByOffset = A.Offset.CompareTo(B.Offset);
                return (ByOffset != 0) ? ByOffset : ((int)B.Kind).CompareTo((int)A.Kind);
            });

            var Kept = new List<Anchor>();
            foreach (var Anchor in Result)
            {
                if (Anchor.Offset < 0)
                    continue;

                var Covered = false;
                foreach (var Existing in Kept)
                {
                    if (Math.Abs(Existing.Offset - Anchor.Offset) < 4)
                    {
                        Covered = true;
                        break;
                    }

                    if ((Existing.Extent > 0) && (Anchor.Offset < Existing.Offset + Existing.Extent))
                    {
                        Covered = true;
                        break;
                    }
                }

                if (!Covered)
                    Kept.Add(Anchor);
            }

            return Kept;
        }

        private static void ScanMagic(byte[] Data, int Start, int End, byte[] Pattern, Action<int> OnFound)
        {
            var Position = Start;
            while (Position < End)
            {
                var Relative = Data.AsSpan(Position, End - Position).IndexOf(Pattern);
                if (Relative < 0)
                    break;

                var Absolute = Position + Relative;
                OnFound(Absolute);
                Position = Absolute + 1;
            }
        }

        private static bool TryUImage(byte[] Data, int Offset, int End, out uint Size)
        {
            Size = 0;
            if (Offset + 64 > End)
                return false;

            var HeaderCrc = ReadBe32(Data, Offset + 4);
            var StoredSize = ReadBe32(Data, Offset + 12);
            if ((StoredSize == 0) || ((long)Offset + 64 + StoredSize > End))
                return false;

            var Copy = new byte[64];
            Buffer.BlockCopy(Data, Offset, Copy, 0, 64);
            Copy[4] = Copy[5] = Copy[6] = Copy[7] = 0;
            if (Crc32(Copy, 0, 64) != HeaderCrc)
                return false;

            Size = StoredSize;
            return true;
        }

        private static bool TryAndroid(byte[] Data, int Offset, int End, out uint Size)
        {
            Size = 0;
            if (Offset + 64 > End)
                return false;

            var KernelSize = ReadLe32(Data, Offset + 8);
            var RamdiskSize = ReadLe32(Data, Offset + 16);
            var PageSize = ReadLe32(Data, Offset + 36);

            if ((PageSize < 512) || (PageSize > 65536) || ((PageSize & (PageSize - 1)) != 0))
                return false;

            long Total = 0x800 + KernelSize;
            Total = Align(Total, PageSize) + RamdiskSize;
            Total = Align(Total, PageSize);
            if ((KernelSize == 0) || ((long)Offset + Total > End))
                return false;

            Size = (uint)Total;
            return true;
        }

        private static long Align(long Value, uint Alignment) =>
            (Value + Alignment - 1) / Alignment * Alignment;

        private static bool TryFdt(byte[] Data, int Offset, int End, out uint TotalSize)
        {
            TotalSize = 0;
            if (Offset + 40 > End)
                return false;

            var Total = ReadBe32(Data, Offset + 4);
            var StructOffset = ReadBe32(Data, Offset + 8);
            var StringsOffset = ReadBe32(Data, Offset + 12);
            var Version = ReadBe32(Data, Offset + 20);
            var LastVersion = ReadBe32(Data, Offset + 24);
            var StructSize = ReadBe32(Data, Offset + 36);

            var Valid = (Total >= 0x38) && ((long)Offset + Total <= End) &&
                (StructOffset < Total) && (StringsOffset < Total) && (StructSize > 0) &&
                (Version >= 16) && (Version <= 21) && (LastVersion <= Version);

            if (Valid)
                TotalSize = Total;
            return Valid;
        }

        private static bool TrySquashFs(byte[] Data, int Offset, int End)
        {
            if (Offset + 96 > End)
                return false;

            var BlockSize = ReadLe32(Data, Offset + 12);
            var Compression = ReadLe16(Data, Offset + 20);
            var BlockLog = ReadLe16(Data, Offset + 22);
            var Major = ReadLe16(Data, Offset + 28);
            var BytesUsed = ReadLe32(Data, Offset + 40);

            if ((Major < 1) || (Major > 4))
                return false;
            if ((BlockSize < 4096) || (BlockSize > 1048576) || ((BlockSize & (BlockSize - 1)) != 0))
                return false;
            if ((1L << BlockLog) != BlockSize)
                return false;
            return (BytesUsed != 0) && (Compression != 0);
        }

        private static bool TryZImage(byte[] Data, int Offset, int End)
        {
            if (Offset + 0x28 > End)
                return false;
            if (ReadLe32(Data, Offset + 0x24) != 0x016F2818u)
                return false;

            var First = ReadLe32(Data, Offset);
            return ((First & 0xFF000000u) == 0xE1000000u) || ((First & 0x0F000000u) == 0x0A000000u);
        }

        private static int FindJffs(byte[] Data, int Base, int End)
        {
            for (int Position = Base; Position + 60 <= End; Position += 4)
            {
                bool Le = (Data[Position] == 0x31) && (Data[Position + 1] == 0x39) &&
                    (Data[Position + 2] == 0x38) && (Data[Position + 3] == 0x34);
                bool Be = (Data[Position] == 0x34) && (Data[Position + 1] == 0x38) &&
                    (Data[Position + 2] == 0x39) && (Data[Position + 3] == 0x31);

                if ((Le || Be) && NyaFs.Filesystem.Jffs.JffsReader.IsJffsAt(Data, Position))
                    return Position - Base;
            }

            return -1;
        }

        private static int FindTrailingJffs2(byte[] Data, int Base, int End, long After)
        {
            var Position = Base + (int)(((After + 0x10000) / 0x10000) * 0x10000);
            while (Position + 12 <= End)
            {
                if (TryJffs2(Data, Position, End))
                    return Position - Base;

                Position += 0x10000;
            }

            return -1;
        }

        private static bool TryJffs2(byte[] Data, int Offset, int End)
        {
            if ((Data[Offset] != 0x85) || (Data[Offset + 1] != 0x19))
                return false;

            var NodeType = (ushort)(Data[Offset + 2] | (Data[Offset + 3] << 8));
            if ((NodeType != 0x2003) && (NodeType != 0xE001) && (NodeType != 0xE002))
                return false;

            var TotalLength = ReadLe32(Data, Offset + 4);
            return (TotalLength >= 12) && ((long)Offset + TotalLength <= End);
        }

        private static bool TryRomFs(byte[] Data, int Offset, int End)
        {
            if (Offset + 32 > End)
                return false;

            var Size = ReadBe32(Data, Offset + 8);
            return (Size >= 32) && ((long)Offset + Size <= End);
        }

        private static List<FlashRegion> BuildHeuristicRegions(List<Anchor> Anchors, int Length)
        {
            if (Anchors.Count < 2)
                return null;

            var Result = new List<FlashRegion>();
            if (Anchors[0].Offset > 0)
                Result.Add(new FlashRegion("boot", 0, Anchors[0].Offset));

            var Kernel = 0;
            var Root = 0;
            var Dtb = 0;
            var Jffs = 0;
            var Jffs1 = 0;
            var Bcm = 0;
            var Boot = (Result.Count > 0) ? 1 : 0;

            for (var I = 0; I < Anchors.Count; I++)
            {
                var Start = Anchors[I].Offset;
                var Stop = (I + 1 < Anchors.Count) ? Anchors[I + 1].Offset : Length;
                if (Stop <= Start)
                    continue;

                string Name;
                switch (Anchors[I].Kind)
                {
                    case AnchorKind.UImage:
                    case AnchorKind.ZImage:
                        Name = Numbered("kernel", ref Kernel);
                        break;
                    case AnchorKind.Jffs2:
                        Name = Numbered("jffs2", ref Jffs);
                        break;
                    case AnchorKind.Jffs:
                        Name = Numbered("jffs", ref Jffs1);
                        break;
                    case AnchorKind.Android:
                        Name = Numbered("boot", ref Boot);
                        break;
                    case AnchorKind.SquashFs:
                    case AnchorKind.RomFs:
                        Name = Numbered("rootfs", ref Root);
                        break;
                    case AnchorKind.Fdt:
                        Name = Numbered("dtb", ref Dtb);
                        break;
                    case AnchorKind.Broadcom:
                        Name = Numbered("bcm", ref Bcm);
                        break;
                    default:
                        Name = "part";
                        break;
                }

                Result.Add(new FlashRegion(Name, Start, Stop - Start));
            }

            return Result;
        }

        private static string Numbered(string Base, ref int Counter)
        {
            Counter++;
            return (Counter == 1) ? Base : Base + Counter.ToString();
        }

        // ---------------------------------------------------------------- classification

        private enum RegionKind
        {
            Unknown,
            Erased,
            Ingenic,
            Egon,
            UImage,
            Android,
            Fdt,
            SquashFs,
            RomFs,
            Jffs2,
            Jffs,
            Ubifs,
            Ubi,
            CramFs,
            Ext
        }

        private static int ScoreRegions(byte[] Data, int Base, List<FlashRegion> Regions)
        {
            var Score = 0;
            foreach (var Region in Regions)
            {
                var Kind = Classify(Data, Base + (int)Region.Offset, Region.Size);
                var Name = Region.Name.ToLowerInvariant();

                var IsKernel = Name.Contains("kernel") || Name.Contains("zimage") || Name.Contains("kback");
                var IsRoot = Name.Contains("root") || Name.Contains("appfs") || Name.Contains("filesystem");
                var IsDtb = Name.Contains("dtb") || Name.Contains("fdt");
                var IsConfig = Name.Contains("config") || Name.Contains("env") || Name.Contains("para") ||
                    Name.Contains("mtd") || Name.Contains("user") || Name.Contains("vendor") ||
                    Name.Contains("nvr") || Name.Contains("misc") || Name.Contains("backup");

                if (IsKernel)
                    Score += (Kind == RegionKind.UImage) ? 3 : ((Kind == RegionKind.Erased) ? 0 : -1);
                if (IsRoot)
                    Score += IsFilesystem(Kind) ? 3 : ((Kind == RegionKind.Erased) ? 0 : -1);
                if (IsDtb)
                    Score += (Kind == RegionKind.Fdt) ? 3 : ((Kind == RegionKind.Erased) ? 0 : -1);
                if (IsConfig && ((Kind == RegionKind.Jffs2) || (Kind == RegionKind.Jffs)))
                    Score += 1;
                if ((Name.Contains("uboot") || Name.Contains("spl")) && (Kind == RegionKind.UImage))
                    Score += 1;
                if ((Region.Offset == 0) &&
                    ((Kind == RegionKind.Ingenic) || (Kind == RegionKind.Egon) ||
                     (Kind == RegionKind.UImage) || (Kind == RegionKind.Unknown)))
                    Score += 1;
                if ((Kind == RegionKind.UImage) || IsFilesystem(Kind))
                    Score += 1;
            }

            if (Regions.Count >= 4)
                Score += 2;

            return Score;
        }

        private static bool IsFilesystem(RegionKind Kind) =>
            (Kind == RegionKind.SquashFs) || (Kind == RegionKind.RomFs) ||
            (Kind == RegionKind.Jffs2) || (Kind == RegionKind.Jffs) || (Kind == RegionKind.Ubifs) ||
            (Kind == RegionKind.Ubi) || (Kind == RegionKind.CramFs) ||
            (Kind == RegionKind.Ext);

        private static RegionKind Classify(byte[] Data, int Offset, long Size)
        {
            if ((Offset < 0) || (Size < 8) || ((long)Offset + Size > Data.Length))
                return RegionKind.Unknown;

            var Erased = true;
            var Probe = (int)Math.Min(Size, 64);
            for (var I = 0; I < Probe; I++)
            {
                if (Data[Offset + I] != 0xFF)
                {
                    Erased = false;
                    break;
                }
            }
            if (Erased)
                return RegionKind.Erased;

            if ((Data[Offset] == 0x06) && (Data[Offset + 1] == 0x05) &&
                (Data[Offset + 2] == 0x04) && (Data[Offset + 3] == 0x03))
                return RegionKind.Ingenic;

            if ((Size >= 8) && (Data[Offset] == 0xF0) && (Data[Offset + 1] == 0x00) &&
                (Data[Offset + 2] == 0x00) && (Data[Offset + 3] == 0xEA) &&
                (Data[Offset + 4] == (byte)'e') && (Data[Offset + 5] == (byte)'G') &&
                (Data[Offset + 6] == (byte)'O') && (Data[Offset + 7] == (byte)'N'))
                return RegionKind.Egon;

            if (MatchAt(Data, Offset, "\x27\x05\x19\x56"))
                return RegionKind.UImage;
            if (MatchAt(Data, Offset, "ANDROID!"))
                return RegionKind.Android;
            if (MatchAt(Data, Offset, "hsqs"))
                return RegionKind.SquashFs;
            if (MatchAt(Data, Offset, "-rom1fs-"))
                return RegionKind.RomFs;
            if (MatchAt(Data, Offset, "#UBI#") || MatchAt(Data, Offset, "UBI!"))
                return RegionKind.Ubi;
            if (MatchAt(Data, Offset, "\xD0\x0D\xFE\xED"))
                return RegionKind.Fdt;

            if ((Data[Offset] == 0x85) && (Data[Offset + 1] == 0x19))
            {
                var NodeType = (ushort)(Data[Offset + 2] | (Data[Offset + 3] << 8));
                if ((NodeType == 0x2003) || (NodeType == 0xE001) || (NodeType == 0xE002))
                    return RegionKind.Jffs2;
            }

            if (NyaFs.Filesystem.Jffs.JffsReader.IsJffsAt(Data, Offset))
                return RegionKind.Jffs;

            if ((Data[Offset] == 0x28) && (Data[Offset + 1] == 0xCD) &&
                (Data[Offset + 2] == 0x3D) && (Data[Offset + 3] == 0x45))
                return RegionKind.CramFs;

            if ((Size >= 0x438 + 2) && (Data[Offset + 0x438] == 0x53) && (Data[Offset + 0x439] == 0xEF))
                return RegionKind.Ext;

            return RegionKind.Unknown;
        }

        // ---------------------------------------------------------------- primitive readers

        internal static ushort ReadLe16(byte[] Data, int Offset) =>
            (ushort)(Data[Offset] | (Data[Offset + 1] << 8));

        internal static uint ReadLe32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));

        internal static uint ReadBe32(byte[] Data, int Offset) =>
            (uint)((Data[Offset] << 24) | (Data[Offset + 1] << 16) | (Data[Offset + 2] << 8) | Data[Offset + 3]);

        internal static uint Crc32(byte[] Data, int Offset, int Length)
        {
            var Crc = 0xFFFFFFFFu;
            for (var I = 0; I < Length; I++)
            {
                Crc ^= Data[Offset + I];
                for (var Bit = 0; Bit < 8; Bit++)
                    Crc = ((Crc & 1) != 0) ? ((Crc >> 1) ^ 0xEDB88320u) : (Crc >> 1);
            }
            return ~Crc;
        }
    }
}
