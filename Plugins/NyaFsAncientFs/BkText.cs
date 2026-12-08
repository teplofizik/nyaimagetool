using System.Collections.Generic;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Shared BK (Elektronika BK-0010/0011) text helpers.
    ///
    /// MicroDOS and NORD store file names as KOI8-R bytes padded with spaces.
    /// Subdirectory records are marked with a leading 0x7F byte.
    /// </summary>
    internal static class BkText
    {
        public const byte DirectoryPrefix = 0x7F;

        private const string Koi8RHigh =
            "─│┌┐└┘├┤┬┴┼▀▄█▌▐░▒▓⌠■∙√≈≤≥\u00A0⌡°²·÷═║╒ё╓╔╕╖╗╘╙╚╛╜╝╞╟╠╡Ё╢╣╤╥╦╧╨╩╪╫╬©" +
            "юабцдефгхийклмнопярстужвьызшэщчъЮАБЦДЕФГХИЙКЛМНОПЯРСТУЖВЬЫЗШЭЩЧЪ";

        private static readonly Dictionary<char, byte> Koi8RHighBack = BuildKoi8RBack();

        private static Dictionary<char, byte> BuildKoi8RBack()
        {
            var Result = new Dictionary<char, byte>();
            for (var I = 0; I < Koi8RHigh.Length; I++)
                if (!Result.ContainsKey(Koi8RHigh[I]))
                    Result[Koi8RHigh[I]] = (byte)(0x80 + I);
            return Result;
        }

        /// <summary>
        /// Encode a name to KOI8-R. Returns null for characters that cannot be
        /// represented (control characters, unsupported Unicode, 0x7F).
        /// </summary>
        public static byte[] EncodeName(string Name)
        {
            if (Name == null)
                return null;

            var Result = new List<byte>(Name.Length);
            foreach (char C in Name)
            {
                if ((C >= 0x20) && (C <= 0x7E))
                {
                    Result.Add((byte)C);
                    continue;
                }
                if (Koi8RHighBack.TryGetValue(C, out byte B))
                {
                    Result.Add(B);
                    continue;
                }
                return null;
            }
            return Result.ToArray();
        }

        /// <summary>
        /// Decode a space-padded KOI8-R name. Returns null for control bytes.
        /// Path separators and the DOS drive colon are replaced with '_' so the
        /// result is a safe universal-filesystem path component.
        /// </summary>
        public static string DecodeName(byte[] Data, int Offset, int Length)
        {
            var Sb = new StringBuilder(Length);

            for (var I = 0; I < Length; I++)
            {
                byte B = Data[Offset + I];
                if (B == 0)
                    break;
                if (B < 0x20)
                    return null;
                if (B == DirectoryPrefix)
                {
                    Sb.Append('?');
                    continue;
                }

                Sb.Append(B < 0x80 ? (char)B : Koi8RHigh[B - 0x80]);
            }

            var Name = Sb.ToString().TrimEnd(' ');
            Name = Name.Replace('/', '_').Replace('\\', '_').Replace(':', '_');
            return Name;
        }
    }
}
