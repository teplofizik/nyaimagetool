using NyaFs.ImageFormat;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace NyaFsMStar
{
    /// <summary>
    /// 70mai/MStar "PackTime" dashcam firmware image (e.g. 70mai A800S
    /// `FW_DR2800.bin`). The file starts with a plain U-Boot upgrade script
    /// (`#PackTime ...` and `# File Partition: ...` blocks), padded with 0xFF,
    /// followed by raw partitions whose layout is described by the script's
    /// `fatload ... $(SdUpgradeImage) &lt;size&gt; &lt;offset&gt;` lines. The
    /// payload contains MStar CIS records (`MSTARSEMIUSFDCIS`), IPL binaries,
    /// uImage U-Boot/kernel, gzip initramfs, SquashFS `customer` and raw UBIFS
    /// volumes (`edog`, `miservice`).
    /// </summary>
    public sealed class MStarPackImage
    {
        public sealed class Partition
        {
            public int Index;
            public string Name;
            public string RawName;
            public long Offset;
            public long Size;
            public string Kind;
        }

        private const string ScriptMarker = "% <- this is end of script symbol";

        public bool Correct { get; private set; }
        public string PackTime { get; private set; }
        public string Storage { get; private set; }
        public long ScriptSize { get; private set; }
        public Partition[] Partitions { get; private set; }
        public string FooterMd5 { get; private set; }
        public long FooterFileSize { get; private set; }
        public bool HasFooter { get; private set; }

        private MStarPackImage()
        {
            Correct = true;
            PackTime = "";
            Storage = "";
            FooterMd5 = "";
            FooterFileSize = -1;
            Partitions = Array.Empty<Partition>();
        }

        public static bool Detect(ImageData Image) => TryParse(Image) != null;

        public static MStarPackImage TryParse(byte[] Data) =>
            (Data == null) ? null : TryParse(new ImageData(Data));

        public static MStarPackImage TryParse(ImageData Image)
        {
            if (Image == null || Image.Length < 0x400)
                return null;

            try
            {
                int HeadLen = (int)Math.Min(0x10000, Image.Length);
                var Head = Image.ReadArray(0, HeadLen);
                string Text = Encoding.ASCII.GetString(Head);
                if (!Text.StartsWith("#PackTime ", StringComparison.Ordinal))
                    return null;

                int MarkerPos = Text.IndexOf(ScriptMarker, StringComparison.Ordinal);
                if (MarkerPos < 0)
                    return null;
                long ScriptSize = MarkerPos + ScriptMarker.Length;
                // Include the rest of the marker line.
                while (ScriptSize < Image.Length && Head[ScriptSize] != (byte)'\n' && Head[ScriptSize] != (byte)'\r')
                    ScriptSize++;

                string FirstLine = Text.Substring(0, Text.IndexOf('\n') >= 0 ? Text.IndexOf('\n') : Text.Length).Trim();
                string PackTime = "";
                string Storage = "";
                string[] PackParts = FirstLine.Substring("#PackTime ".Length).Trim().Split(',');
                if (PackParts.Length >= 1)
                    PackTime = PackParts[0].Trim();
                if (PackParts.Length >= 2)
                    Storage = PackParts[1].Trim();
                if (PackTime.Length == 0)
                    return null;

                var Sections = new List<KeyValuePair<string, List<Tuple<long, long>>>>();
                string CurrentName = null;
                var CurrentRanges = new List<Tuple<long, long>>();

                void Flush()
                {
                    if (!String.IsNullOrEmpty(CurrentName) && CurrentRanges.Count > 0)
                    {
                        var Copy = new List<Tuple<long, long>>(CurrentRanges);
                        Sections.Add(new KeyValuePair<string, List<Tuple<long, long>>>(CurrentName, Copy));
                    }
                    CurrentName = null;
                    CurrentRanges.Clear();
                }

                string ScriptText = Text.Substring(0, (int)Math.Min(ScriptSize, Text.Length));
                foreach (var RawLine in ScriptText.Split('\n'))
                {
                    string Line = RawLine.Trim();
                    if (Line.StartsWith("# File Partition:", StringComparison.Ordinal))
                    {
                        Flush();
                        CurrentName = Line.Substring("# File Partition:".Length).Trim();
                        continue;
                    }

                    if (String.IsNullOrEmpty(CurrentName) || !Line.StartsWith("fatload ", StringComparison.Ordinal))
                        continue;

                    int Marker = Line.IndexOf("$(SdUpgradeImage)", StringComparison.Ordinal);
                    if (Marker < 0)
                        continue;
                    string[] Tokens = Line.Substring(Marker + "$(SdUpgradeImage)".Length)
                        .Split(new[] { ' ', '\t', '\r' }, StringSplitOptions.RemoveEmptyEntries);
                    if (Tokens.Length < 2)
                        continue;

                    if (!TryParseHex(Tokens[0], out long A) || !TryParseHex(Tokens[1], out long B))
                        continue;

                    // 70mai's generator writes <size> <offset> in the script.
                    long Offset = B;
                    long Size = A;
                    if (Offset < ScriptSize || Size <= 0 || Offset + Size > Image.Length)
                    {
                        // Tolerate the standard U-Boot <offset> <size> order if only that fits.
                        long Offset2 = A;
                        long Size2 = B;
                        if (Offset2 >= ScriptSize && Size2 > 0 && Offset2 + Size2 <= Image.Length)
                        {
                            Offset = Offset2;
                            Size = Size2;
                        }
                        else
                            continue;
                    }
                    CurrentRanges.Add(Tuple.Create(Offset, Size));
                }
                Flush();

                if (Sections.Count == 0)
                    return null;

                var Partitions = new List<Partition>();
                var UsedNames = new HashSet<string>(StringComparer.Ordinal);
                foreach (var Sec in Sections)
                {
                    var Ranges = new List<Tuple<long, long>>(Sec.Value);
                    Ranges.Sort((X, Y) => X.Item1.CompareTo(Y.Item1));
                    var Merged = new List<Tuple<long, long>>();
                    foreach (var Range in Ranges)
                    {
                        if (Range.Item1 < ScriptSize || Range.Item2 <= 0 || Range.Item1 + Range.Item2 > Image.Length)
                            return null;
                        if (Merged.Count > 0 && Merged[Merged.Count - 1].Item1 + Merged[Merged.Count - 1].Item2 == Range.Item1)
                        {
                            var Last = Merged[Merged.Count - 1];
                            Merged[Merged.Count - 1] = Tuple.Create(Last.Item1, Last.Item2 + Range.Item2);
                        }
                        else
                            Merged.Add(Range);
                    }

                    string BaseName = SanitizeName(Sec.Key);
                    for (int I = 0; I < Merged.Count; I++)
                    {
                        string Name = (I == 0) ? BaseName : BaseName + "_" + (I + 1);
                        string Unique = Name;
                        int Suffix = 2;
                        while (!UsedNames.Add(Unique))
                            Unique = Name + "_" + Suffix++;
                        var Range = Merged[I];
                        Partitions.Add(new Partition
                        {
                            Index = Partitions.Count,
                            Name = Unique,
                            RawName = Sec.Key,
                            Offset = Range.Item1,
                            Size = Range.Item2,
                            Kind = DetectKind(Image, Range.Item1, Range.Item2)
                        });
                    }
                }

                if (Partitions.Count == 0)
                    return null;

                string FooterMd5 = "";
                long FooterFileSize = -1;
                bool HasFooter = false;
                int TailLen = (int)Math.Min(512, Image.Length);
                var Tail = Image.ReadArray(Image.Length - TailLen, TailLen);
                string TailText = Encoding.ASCII.GetString(Tail);
                int FootPos = TailText.LastIndexOf("12345678#PackTime", StringComparison.Ordinal);
                if (FootPos >= 0)
                {
                    HasFooter = true;
                    string Foot = TailText.Substring(FootPos);
                    var Md5Match = Regex.Match(Foot, @"MYMD5=([0-9A-Fa-f]{32})");
                    if (Md5Match.Success)
                        FooterMd5 = Md5Match.Groups[1].Value.ToLowerInvariant();
                    var SizeMatch = Regex.Match(Foot, @"FILE_SIZE=(\d+)");
                    if (SizeMatch.Success && Int64.TryParse(SizeMatch.Groups[1].Value, out long Fs))
                        FooterFileSize = Fs;
                }

                return new MStarPackImage
                {
                    PackTime = PackTime,
                    Storage = Storage,
                    ScriptSize = ScriptSize,
                    Partitions = Partitions.ToArray(),
                    FooterMd5 = FooterMd5,
                    FooterFileSize = FooterFileSize,
                    HasFooter = HasFooter
                };
            }
            catch
            {
                return null;
            }
        }

        private static bool TryParseHex(string Token, out long Value)
        {
            Value = 0;
            if (String.IsNullOrEmpty(Token))
                return false;
            if (Token.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                Token = Token.Substring(2);
            return Int64.TryParse(Token, System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out Value);
        }

        private static string SanitizeName(string Name)
        {
            string Result = Name;
            if (Result.EndsWith(".es", StringComparison.OrdinalIgnoreCase))
                Result = Result.Substring(0, Result.Length - 3);
            var Sb = new StringBuilder();
            foreach (var C in Result)
                Sb.Append(Char.IsLetterOrDigit(C) || C == '_' || C == '-' ? C : '_');
            return Sb.Length > 0 ? Sb.ToString() : "part";
        }

        private static string DetectKind(ImageData Image, long Offset, long Size)
        {
            if (Size < 4)
                return "data";
            var M = Image.ReadArray(Offset, (int)Math.Min(16, Size));
            if (M[0] == 0x27 && M[1] == 0x05 && M[2] == 0x19 && M[3] == 0x56)
                return "uImage";
            if (M[0] == 0x1F && M[1] == 0x8B && M[2] == 0x08)
                return "gzip";
            if (M[0] == (byte)'h' && M[1] == (byte)'s' && M[2] == (byte)'q' && M[3] == (byte)'s')
                return "SquashFS";
            if (M[0] == (byte)'s' && M[1] == (byte)'q' && M[2] == (byte)'s' && M[3] == (byte)'h')
                return "SquashFS";
            if (M[0] == 0x31 && M[1] == 0x18 && M[2] == 0x10 && M[3] == 0x06)
                return "UBIFS";
            if (M.Length >= 16 && Encoding.ASCII.GetString(M, 0, 16) == "MSTARSEMIUSFDCIS")
                return "MStar CIS";
            return "data";
        }
    }
}
