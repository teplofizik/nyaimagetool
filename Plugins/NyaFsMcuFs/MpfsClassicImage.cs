using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsMcuFs
{
    /// <summary>
    /// Microchip MPFS Classic (version 1) flat web-content filesystem.
    ///
    /// Image layout (little-endian):
    ///   [optional reserved flash prefix]
    ///   FAT: N x 17-byte entries
    ///        u8 flag (0 = active file, 1 = deleted, 3 = DLE, 4 = ETX)
    ///        u32 data address (absolute offset in the storage image)
    ///        char name[12] (uppercase ASCII, space padded)
    ///   final ETX entry: flag=0x04, address=0xFFFFFFFF, name="END OF FAT  "
    ///   file data at entry addresses: every 0x03 or 0x04 byte is prefixed
    ///   with 0x03 (DLE); each file ends with 0x04 (ETX) + four 0xFF padding
    ///   bytes.
    ///
    /// Reference: Microchip TCP/IP Stack MPFS.c / MPFS.h (AN833) and the
    /// MPFS Classic builder in the MLA/Harmony MPFS2 Utility (MPFS2Lib.java).
    /// </summary>
    public sealed class MpfsClassicImage
    {
        public const int EntrySize = 17;
        public const int MaxNameLength = 12;
        public const int MaxSize = 64 * 1024 * 1024;
        public const byte FlagData = 0x00;
        public const byte FlagDeleted = 0x01;
        public const byte FlagDle = 0x03;
        public const byte FlagEtx = 0x04;
        public const uint InvalidAddress = 0xFFFFFFFFu;
        public const string EndOfFatName = "END OF FAT  ";
        private static readonly byte[] EndMarker = {
            FlagEtx, 0xFF, 0xFF, 0xFF, 0xFF,
            (byte)'E', (byte)'N', (byte)'D', (byte)' ', (byte)'O', (byte)'F',
            (byte)' ', (byte)'F', (byte)'A', (byte)'T', (byte)' ', (byte)' '
        };

        public sealed class Entry
        {
            public string Name;
            public byte[] Content;
            public uint Address;
        }

        public readonly byte[] Data;
        public readonly int ReserveOffset;
        public readonly bool Complete;
        public readonly Entry[] Entries;
        public readonly int FatEntries;

        public long TotalSize => Data.Length;

        private MpfsClassicImage(byte[] Data, int ReserveOffset, bool Complete,
            Entry[] Entries, int FatEntries)
        {
            this.Data = Data;
            this.ReserveOffset = ReserveOffset;
            this.Complete = Complete;
            this.Entries = Entries;
            this.FatEntries = FatEntries;
        }

        public static ushort ReadU16(byte[] B, int O) =>
            (ushort)(B[O] | (B[O + 1] << 8));

        public static uint ReadU32(byte[] B, int O) =>
            (uint)(B[O] | (B[O + 1] << 8) | (B[O + 2] << 16) | (B[O + 3] << 24));

        public static void WriteU32(byte[] B, int O, uint V)
        {
            B[O] = (byte)V;
            B[O + 1] = (byte)(V >> 8);
            B[O + 2] = (byte)(V >> 16);
            B[O + 3] = (byte)(V >> 24);
        }

        public static string NormalizePath(string Path)
        {
            if (string.IsNullOrEmpty(Path))
                return "";
            Path = Path.Replace('\\', '/');
            while (Path.StartsWith("./"))
                Path = Path.Substring(2);
            while (Path.Contains("//"))
                Path = Path.Replace("//", "/");
            if (Path.StartsWith("/"))
                Path = Path.Substring(1);
            return Path.Trim('/');
        }

        public static string Normalize(string Path) => NormalizePath(Path);

        private static bool BytesEqual(byte[] B, int Offset, byte[] Pattern)
        {
            if ((Offset < 0) || (Offset + Pattern.Length > B.Length))
                return false;
            for (int I = 0; I < Pattern.Length; I++)
                if (B[Offset + I] != Pattern[I])
                    return false;
            return true;
        }

        private static int FindBytes(byte[] B, byte[] Pattern, int Start)
        {
            int Last = B.Length - Pattern.Length;
            for (int I = Math.Max(0, Start); I <= Last; I++)
            {
                if (B[I] != Pattern[0])
                    continue;
                bool Match = true;
                for (int J = 1; J < Pattern.Length; J++)
                    if (B[I + J] != Pattern[J]) { Match = false; break; }
                if (Match)
                    return I;
            }
            return -1;
        }

        private static bool TryDecodeName(byte[] B, int Offset, out string Name)
        {
            Name = null;
            int End = MaxNameLength;
            while ((End > 0) && ((B[Offset + End - 1] == 0x20) || (B[Offset + End - 1] == 0x00)))
                End--;
            if (End == 0)
                return false;
            for (int I = 0; I < End; I++)
            {
                byte C = B[Offset + I];
                if ((C < 0x20) || (C > 0x7E) || (C == '/') || (C == '\\'))
                    return false;
            }
            Name = Encoding.ASCII.GetString(B, Offset, End);
            return true;
        }

        private static bool TryDecodeFile(byte[] Raw, uint Address, out byte[] Content)
        {
            Content = null;
            if (Address >= (uint)Raw.Length)
                return false;
            var Out = new List<byte>();
            int Pos = (int)Address;
            bool Ended = false;
            while (Pos < Raw.Length)
            {
                byte B = Raw[Pos++];
                if (B == FlagDle)
                {
                    if (Pos >= Raw.Length)
                        return false;
                    Out.Add(Raw[Pos++]);
                }
                else if (B == FlagEtx)
                {
                    Ended = true;
                    break;
                }
                else
                {
                    Out.Add(B);
                }
            }
            if (!Ended)
                return false;
            Content = Out.ToArray();
            return true;
        }

        private static bool IsEndMarker(byte[] B, int Offset) =>
            BytesEqual(B, Offset, EndMarker);

        private static bool TryParseAtReserve(byte[] Raw, int Reserve, bool Forced,
            out MpfsClassicImage Image, out int FinalEtxOffset)
        {
            Image = null;
            FinalEtxOffset = -1;
            if ((Reserve < 0) || (Reserve + EntrySize > Raw.Length))
                return false;
            var Fat = new List<KeyValuePair<string, uint>>();
            var SeenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var VisitedPages = new HashSet<int>();
            int Cur = Reserve;
            bool Complete = true;
            bool Done = false;
            int Entries = 0;
            int Final = -1;

            while (!Done)
            {
                if ((Cur < 0) || (Cur + EntrySize > Raw.Length) || !VisitedPages.Add(Cur))
                    return false;
                while (true)
                {
                    if (Cur + EntrySize > Raw.Length)
                        return false;
                    byte Flag = Raw[Cur];
                    uint Address = ReadU32(Raw, Cur + 1);
                    if (Flag == FlagData)
                    {
                        if (!TryDecodeName(Raw, Cur + 5, out string Name))
                            return false;
                        if (!SeenNames.Add(Name))
                            return false;
                        Fat.Add(new KeyValuePair<string, uint>(Name, Address));
                        Entries++;
                        if (Entries > 4096)
                            return false;
                        Cur += EntrySize;
                    }
                    else if (Flag == FlagDeleted)
                    {
                        Complete = false;
                        Cur += EntrySize;
                    }
                    else if (Flag == FlagEtx)
                    {
                        if (Address == InvalidAddress)
                        {
                            if (!IsEndMarker(Raw, Cur) && !Forced)
                                return false;
                            Final = Cur;
                            Done = true;
                            break;
                        }
                        if (Address >= (uint)Raw.Length)
                            return false;
                        Cur = (int)Address;
                        break;
                    }
                    else
                    {
                        return false;
                    }
                }
            }
            if (Final < 0)
                return false;

            var Result = new List<Entry>();
            foreach (var Pair in Fat)
            {
                if (!TryDecodeFile(Raw, Pair.Value, out byte[] Content))
                {
                    if (!Forced)
                        return false;
                    Complete = false;
                    Content = Array.Empty<byte>();
                }
                Result.Add(new Entry { Name = Pair.Key, Content = Content, Address = Pair.Value });
            }

            Image = new MpfsClassicImage(Raw, Reserve, Complete, Result.ToArray(), Fat.Count);
            FinalEtxOffset = Final;
            return true;
        }

        public static MpfsClassicImage TryParse(byte[] Raw, int ForcedReserve = 0)
        {
            if ((Raw == null) || (Raw.Length < EntrySize) || (Raw.Length > MaxSize))
                return null;

            if (ForcedReserve > 0)
            {
                if (TryParseAtReserve(Raw, ForcedReserve, true, out MpfsClassicImage ForcedImage, out _))
                    return ForcedImage;
                return null;
            }

            if (TryParseAtReserve(Raw, 0, false, out MpfsClassicImage Direct, out _))
                return Direct;

            // Raw flash dumps place the image at a reserved offset (commonly
            // MPFS_RESERVE_BLOCK = 32768). Locate the final FAT marker and
            // derive the FAT start from the first file's data address or from
            // an empty FAT at the marker position.
            int Marker = 0;
            int TriedMarkers = 0;
            while (TriedMarkers < 8)
            {
                int Pos = FindBytes(Raw, EndMarker, Marker);
                if (Pos < 0)
                    break;
                TriedMarkers++;
                Marker = Pos + 1;

                uint FirstDataAddress = (uint)Pos + (uint)EntrySize;
                byte[] Pattern = {
                    FlagData,
                    (byte)(FirstDataAddress),
                    (byte)(FirstDataAddress >> 8),
                    (byte)(FirstDataAddress >> 16),
                    (byte)(FirstDataAddress >> 24)
                };
                int Search = 0;
                while (Search < Pos)
                {
                    int S = FindBytes(Raw, Pattern, Search);
                    if ((S < 0) || (S >= Pos))
                        break;
                    Search = S + 1;
                    if (((Pos - S) % EntrySize) != 0)
                        continue;
                    if (TryParseAtReserve(Raw, S, false, out MpfsClassicImage Found, out int End) &&
                        End == Pos)
                        return Found;
                }

                // Empty FAT: the ETX marker itself is the first (only) entry.
                // Require an erased (0xFF) prefix so a corrupted non-empty
                // FAT is not mistaken for an empty image at a later offset.
                bool ErasedPrefix = true;
                for (int I = 0; I < Pos; I++)
                    if (Raw[I] != 0xFF) { ErasedPrefix = false; break; }
                if (ErasedPrefix &&
                    TryParseAtReserve(Raw, Pos, false, out MpfsClassicImage Empty, out int EndPos) &&
                    EndPos == Pos)
                    return Empty;
            }

            // Also allow chained FAT pages at common reserved offsets.
            int[] CommonOffsets = { 32768, 4096, 8192, 16384, 65536, 131072 };
            foreach (int Off in CommonOffsets)
            {
                if ((Off > 0) && (Off + EntrySize <= Raw.Length) &&
                    TryParseAtReserve(Raw, Off, false, out MpfsClassicImage Found, out _))
                    return Found;
            }
            return null;
        }

        public static bool Detect(byte[] Raw) => TryParse(Raw) != null;

        public Entry Find(string Name)
        {
            string P = NormalizePath(Name);
            if (P.IndexOf('/') >= 0)
                return null;
            foreach (var E in Entries)
                if (string.Equals(E.Name, P, StringComparison.OrdinalIgnoreCase))
                    return E;
            return null;
        }
    }
}
