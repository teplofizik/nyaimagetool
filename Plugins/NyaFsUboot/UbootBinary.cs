using NyaFs.ImageFormat;
using System;
using System.Text;

namespace NyaFsUboot
{
    /// <summary>Facts recovered from a raw U-Boot bootloader binary.</summary>
    public class UbootBinaryInfo
    {
        /// <summary>"U-Boot", "U-Boot SPL" or "U-Boot TPL".</summary>
        public string Kind = "U-Boot";

        /// <summary>Release token, e.g. "2024.01", "2016.07-g4c04e6f-dirty" or "1.1.3".</summary>
        public string Version;

        /// <summary>Build timestamp from the banner parentheses, when present.</summary>
        public string Build;

        /// <summary>Vendor/board suffix after the build timestamp (e.g. "Allwinner Technology").</summary>
        public string Extra;

        /// <summary>Full banner string as found in the binary.</summary>
        public string Banner;

        /// <summary>Offset of the banner inside the binary.</summary>
        public long Offset = -1;
    }

    /// <summary>
    /// Heuristic reader for raw U-Boot bootloader binaries. There is no container magic,
    /// so detection relies on the NUL-terminated compiler banner, which is present in
    /// regular U-Boot, SPL and TPL builds.
    /// </summary>
    public static class UbootBinary
    {
        private const int SearchLimit = 4 * 1024 * 1024;
        private const int MaxBinarySize = 64 * 1024 * 1024;

        private static readonly byte[] Marker = Encoding.ASCII.GetBytes("U-Boot ");

        public static bool TryParse(ImageData Image, out UbootBinaryInfo Info)
        {
            Info = null;
            if ((Image == null) || !Image.CanMaterialize || (Image.Length < 0x1000) || (Image.Length > MaxBinarySize))
                return false;

            return TryParse(Image.ReadArray(0, (int)Image.Length), out Info);
        }

        public static bool TryParse(byte[] Data, out UbootBinaryInfo Info)
        {
            Info = null;
            if ((Data == null) || (Data.Length < 0x1000))
                return false;

            var Limit = Math.Min(Data.Length, SearchLimit);
            var Position = 0;

            while ((Position = IndexOf(Data, Marker, Position, Limit)) >= 0)
            {
                var Start = Position;
                var End = Start;
                while ((End < Data.Length) && (End < Start + 256) && (Data[End] != 0))
                    End++;

                // A real banner is a C string. Text files/scripts mention "U-Boot" too,
                // but they are newline-terminated and usually much longer.
                if ((End >= Data.Length) || (Data[End] != 0))
                {
                    Position++;
                    continue;
                }

                var Text = Encoding.ASCII.GetString(Data, Start, End - Start).Trim();
                if ((Text.IndexOf('\n') >= 0) || (Text.IndexOf('\r') >= 0))
                {
                    Position++;
                    continue;
                }

                string Kind;
                string Rest;
                if (Text.StartsWith("U-Boot SPL ", StringComparison.Ordinal))
                {
                    Kind = "U-Boot SPL";
                    Rest = Text.Substring("U-Boot SPL ".Length);
                }
                else if (Text.StartsWith("U-Boot TPL ", StringComparison.Ordinal))
                {
                    Kind = "U-Boot TPL";
                    Rest = Text.Substring("U-Boot TPL ".Length);
                }
                else if (Text.StartsWith("U-Boot ", StringComparison.Ordinal))
                {
                    Kind = "U-Boot";
                    Rest = Text.Substring("U-Boot ".Length);
                }
                else
                {
                    Position++;
                    continue;
                }

                var Split = Rest.IndexOf(' ');
                var Version = (Split > 0) ? Rest.Substring(0, Split) : Rest;
                if (!IsVersion(Version))
                {
                    Position++;
                    continue;
                }

                var Tail = (Split > 0) ? Rest.Substring(Split + 1).Trim() : "";
                string Build = null;
                string Extra = null;

                if (Tail.StartsWith("(", StringComparison.Ordinal))
                {
                    var Close = Tail.IndexOf(')');
                    if (Close > 1)
                    {
                        Build = Tail.Substring(1, Close - 1).Trim();
                        Extra = Tail.Substring(Close + 1).Trim();
                    }
                    else
                    {
                        Build = Tail.Trim('(', ')', ' ').Trim();
                    }
                }
                else if (Tail.Length > 0)
                {
                    Extra = Tail;
                }

                Info = new UbootBinaryInfo
                {
                    Kind = Kind,
                    Version = Version,
                    Build = (Build != null && Build.Length > 0) ? Build : null,
                    Extra = (Extra != null && Extra.Length > 0) ? Extra : null,
                    Banner = Text,
                    Offset = Start
                };
                return true;
            }

            return false;
        }

        private static bool IsVersion(string Text)
        {
            if ((Text.Length < 3) || !Char.IsDigit(Text[0]) || (Text.IndexOf('.') < 0))
                return false;

            foreach (var C in Text)
            {
                if (!Char.IsLetterOrDigit(C) && (C != '.') && (C != '-') && (C != '_') && (C != '+'))
                    return false;
            }

            return true;
        }

        private static int IndexOf(byte[] Data, byte[] Pattern, int Start, int Limit)
        {
            var Last = Math.Min(Limit, Data.Length) - Pattern.Length;
            for (var I = Start; I <= Last; I++)
            {
                var J = 0;
                while ((J < Pattern.Length) && (Data[I + J] == Pattern[J]))
                    J++;

                if (J == Pattern.Length)
                    return I;
            }

            return -1;
        }
    }
}
