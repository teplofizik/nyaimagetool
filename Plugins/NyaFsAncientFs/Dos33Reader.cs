using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Collections.Generic;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Read-only Apple II DOS 3.3 filesystem reader (140K/160K 5.25" disks).
    ///
    /// The image is a sequence of 256-byte sectors, 16 per track.  Sector
    /// numbers in DOS 3.3 metadata are DOS logical sectors.  Images in DOS
    /// order (.dsk/.do) store them directly; images decoded from WOZ/SCP (and
    /// .po files) store the same physical sectors in ProDOS logical order, so
    /// every metadata sector is translated through the fixed DOS-to-ProDOS
    /// interleave table.
    /// </summary>
    public sealed class Dos33Reader : IFilesystemReader
    {
        private const int SectorSize = 256;
        private const int SectorsPerTrack = 16;
        private const int VtocTrack = 17;
        private const int VtocSector = 0;
        private const int CatalogEntryStart = 0x0B;
        private const int CatalogEntrySize = 0x23;
        private const int CatalogEntriesPerSector = 7;
        private const int TsPairsStart = 0x0C;
        private const int TsPairsPerSector = (SectorSize - TsPairsStart) / 2;
        private const byte DeletedTrack = 0xFF;

        // DOS 3.3 logical sector -> ProDOS logical sector on the same track
        // (physical sectors 0..15).  WOZ/SCP decoding uses the ProDOS order.
        private static readonly int[] DosToProDos =
        {
            0, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1, 15
        };

        private sealed class Node
        {
            public string Name;
            public byte Type;
            public uint Mode;
            public byte[] Content;
            public readonly List<Node> Children = new List<Node>();
        }

        private readonly byte[] Data;
        private readonly int Tracks;
        private readonly bool ProDosOrder;
        private readonly Node Root;
        private readonly Dictionary<string, Node> Nodes = new Dictionary<string, Node>(StringComparer.Ordinal);

        public long VolumeBytes => Data.Length;

        public Dos33Reader(byte[] Data, string SourceName = null)
        {
            this.Data = Data ?? throw new ArgumentNullException(nameof(Data));
            if (!IsDos33(Data, SourceName, out Tracks, out ProDosOrder))
                throw new InvalidOperationException("Not an Apple DOS 3.3 filesystem");

            Root = new Node { Name = "" };
            Nodes[""] = Root;
            BuildTree();
        }

        public static bool IsDos33(byte[] Data, string SourceName) =>
            IsDos33(Data, SourceName, out _, out _);

        public static bool IsDos33(byte[] Data, string SourceName, out int Tracks, out bool ProDosOrder)
        {
            Tracks = 0;
            ProDosOrder = false;
            if ((Data == null) || (Data.Length < 35 * SectorsPerTrack * SectorSize))
                return false;

            int Vtoc = (VtocTrack * SectorsPerTrack + VtocSector) * SectorSize;
            if (Vtoc + 0x38 > Data.Length)
                return false;

            int T = Data[Vtoc + 0x34];
            int Spt = Data[Vtoc + 0x35];
            int BytesPerSector = Data[Vtoc + 0x36] | (Data[Vtoc + 0x37] << 8);
            int FirstCatalogTrack = Data[Vtoc + 0x01];
            int FirstCatalogSector = Data[Vtoc + 0x02];

            if ((T < 35) || (T > 50))
                return false;
            if ((Spt != SectorsPerTrack) || (BytesPerSector != SectorSize))
                return false;
            if ((FirstCatalogTrack < 1) || (FirstCatalogTrack > T) ||
                (FirstCatalogSector >= SectorsPerTrack))
                return false;
            if (Data.Length < T * SectorsPerTrack * SectorSize)
                return false;

            // The VTOC is at the same offset in both orders; the catalog chain
            // tells which sector order the image uses.  Prefer the extension
            // only when both orders look equally plausible.
            int DosScore = ScoreCatalog(Data, T, FirstCatalogTrack, FirstCatalogSector, false);
            int ProDosScore = ScoreCatalog(Data, T, FirstCatalogTrack, FirstCatalogSector, true);
            bool PreferProDos =
                (SourceName != null) &&
                (SourceName.EndsWith(".po", StringComparison.OrdinalIgnoreCase) ||
                 SourceName.EndsWith(".woz", StringComparison.OrdinalIgnoreCase) ||
                 SourceName.EndsWith(".scp", StringComparison.OrdinalIgnoreCase));

            if (DosScore < 0 && ProDosScore < 0)
                return false;

            if (PreferProDos)
                ProDosOrder = (ProDosScore >= 0) && ((DosScore < 0) || (ProDosScore >= DosScore));
            else
                ProDosOrder = (ProDosScore >= 0) && ((DosScore < 0) || (ProDosScore > DosScore));

            Tracks = T;
            return true;
        }

        private static int ScoreCatalog(byte[] Data, int Tracks, int Track, int Sector, bool ProDos)
        {
            int Score = 0;
            var Visited = new HashSet<int>();
            for (int Guard = 0; Guard < 256; Guard++)
            {
                if (!TryOffset(Data, Tracks, Track, Sector, ProDos, out int Offset))
                {
                    // Real-world images sometimes leave a stale next pointer in
                    // the last catalog sector; keep the entries found so far.
                    return (Guard == 0) ? int.MinValue : Score;
                }
                if (!Visited.Add(Track * SectorsPerTrack + Sector))
                    return Score;

                if (Offset + SectorSize > Data.Length)
                    return (Guard == 0) ? int.MinValue : Score;

                for (int I = 0; I < CatalogEntriesPerSector; I++)
                {
                    int Entry = Offset + CatalogEntryStart + I * CatalogEntrySize;
                    if (Entry + CatalogEntrySize > Data.Length)
                        return Score;

                    int EntryTrack = Data[Entry];
                    int EntrySector = Data[Entry + 1];
                    if (EntryTrack == 0)
                    {
                        // Unused slot; the catalog keeps scanning.
                        continue;
                    }
                    if (EntryTrack == DeletedTrack)
                    {
                        Score++;
                        continue;
                    }
                    if ((EntryTrack <= Tracks) && (EntrySector < SectorsPerTrack) &&
                        HasPrintableName(Data, Entry + 3, 30))
                    {
                        // Plausible entry; stale/garbage slots are ignored so a
                        // real DOS-order catalog is not rejected because of them.
                        Score++;
                    }
                }

                int NextTrack = Data[Offset + 1];
                int NextSector = Data[Offset + 2];
                if (NextTrack == 0)
                    return (NextSector == 0) ? Score : (Guard == 0 ? int.MinValue : Score);
                if ((NextTrack > Tracks) || (NextSector >= SectorsPerTrack))
                    return (Guard == 0) ? int.MinValue : Score;

                Track = NextTrack;
                Sector = NextSector;
            }

            return Score;
        }

        private static bool HasPrintableName(byte[] Data, int Offset, int Length)
        {
            bool HasChar = false;
            for (int I = 0; I < Length; I++)
            {
                int B = Data[Offset + I] & 0x7F;
                if (B == 0)
                    continue;
                if ((B < 0x20) || (B > 0x7E))
                    return false;
                if (B != 0x20)
                    HasChar = true;
            }
            return HasChar;
        }

        public byte[] Read(string Path)
        {
            var Node = Find(Path);
            return Node?.Content;
        }

        public string ReadLink(string Path) => null;

        public DeviceInfo ReadDevice(string Path) => null;

        public FilesystemEntry[] ReadDir(string Path)
        {
            var Node = Find(Path);
            if (Node == null)
                return Array.Empty<FilesystemEntry>();

            var Parent = Normalize(Path);
            var Result = new List<FilesystemEntry>();
            foreach (var Child in Node.Children)
            {
                Result.Add(new FilesystemEntry(
                    FilesystemItemType.File,
                    Combine(Parent, Child.Name),
                    0,
                    0,
                    Child.Mode,
                    (uint)Child.Content.Length));
            }
            return Result.ToArray();
        }

        public bool TryGetRootFsItem(out uint User, out uint Group, out uint Mode)
        {
            User = 0;
            Group = 0;
            Mode = 0x1ED;
            return true;
        }

        private void BuildTree()
        {
            int Vtoc = (VtocTrack * SectorsPerTrack + VtocSector) * SectorSize;
            int Track = Data[Vtoc + 0x01];
            int Sector = Data[Vtoc + 0x02];
            var Visited = new HashSet<int>();

            for (int Guard = 0; Guard < 256; Guard++)
            {
                if (!TryOffset(Data, Tracks, Track, Sector, ProDosOrder, out int Offset))
                    break;
                if (!Visited.Add(Track * SectorsPerTrack + Sector))
                    break;

                for (int I = 0; I < CatalogEntriesPerSector; I++)
                {
                    int Entry = Offset + CatalogEntryStart + I * CatalogEntrySize;
                    if (Entry + CatalogEntrySize > Data.Length)
                        break;

                    int EntryTrack = Data[Entry];
                    int EntrySector = Data[Entry + 1];
                    if ((EntryTrack == 0) || (EntryTrack == DeletedTrack))
                        continue;
                    if ((EntryTrack > Tracks) || (EntrySector >= SectorsPerTrack))
                        continue;

                    byte Type = Data[Entry + 2];
                    byte FileType = (byte)(Type & 0x7F);
                    bool Locked = (Type & 0x80) != 0;
                    string Name = DecodeName(Data, Entry + 3, 30);
                    if (Name.Length == 0)
                        Name = "FILE_" + EntryTrack.ToString("X2") + EntrySector.ToString("X2");
                    Name = Sanitize(Name);

                    int SectorCount = Data[Entry + 33] | (Data[Entry + 34] << 8);
                    var Content = ReadFile(EntryTrack, EntrySector, SectorCount, FileType);

                    var Node = new Node
                    {
                        Name = Name,
                        Type = FileType,
                        Mode = Locked ? 0x124u : 0x1A4u,
                        Content = Content
                    };

                    string Unique = Name;
                    for (int Suffix = 2; Nodes.ContainsKey(Unique); Suffix++)
                        Unique = Name + "~" + Suffix;

                    Root.Children.Add(Node);
                    Nodes[Unique] = Node;
                    Node.Name = Unique;
                }

                int NextTrack = Data[Offset + 1];
                int NextSector = Data[Offset + 2];
                if (NextTrack == 0)
                    break;

                Track = NextTrack;
                Sector = NextSector;
            }
        }

        private byte[] ReadFile(int Track, int Sector, int SectorCount, byte FileType)
        {
            if (SectorCount <= 0)
                return Array.Empty<byte>();

            var Result = new byte[SectorCount * SectorSize];
            int Written = 0;
            int TsTrack = Track;
            int TsSector = Sector;
            var Visited = new HashSet<int>();

            for (int Guard = 0; (Guard < 1024) && (Written < Result.Length); Guard++)
            {
                if (!TryOffset(Data, Tracks, TsTrack, TsSector, ProDosOrder, out int Offset))
                    break;
                if (!Visited.Add(TsTrack * SectorsPerTrack + TsSector))
                    break;
                if (Offset + SectorSize > Data.Length)
                    break;

                for (int I = 0; (I < TsPairsPerSector) && (Written < Result.Length); I++)
                {
                    int DataTrack = Data[Offset + TsPairsStart + I * 2];
                    int DataSector = Data[Offset + TsPairsStart + I * 2 + 1];

                    if (DataTrack == 0)
                    {
                        // Sparse block: leave zeroes.
                    }
                    else if (TryOffset(Data, Tracks, DataTrack, DataSector, ProDosOrder, out int DataOffset) &&
                             (DataOffset + SectorSize <= Data.Length))
                    {
                        Array.Copy(Data, DataOffset, Result, Written, SectorSize);
                    }

                    Written += SectorSize;
                }

                int NextTrack = Data[Offset];
                int NextSector = Data[Offset + 1];
                if (NextTrack == 0)
                    break;

                TsTrack = NextTrack;
                TsSector = NextSector;
            }

            return Trim(Result, FileType);
        }

        private static byte[] Trim(byte[] Content, byte FileType)
        {
            if (Content.Length == 0)
                return Content;

            if (FileType == 0x04) // B: 2-byte load address + 2-byte length
            {
                if (Content.Length >= 4)
                {
                    int Length = Content[2] | (Content[3] << 8);
                    int Total = 4 + Length;
                    if ((Total >= 4) && (Total <= Content.Length))
                    {
                        var Binary = new byte[Total];
                        Array.Copy(Content, Binary, Total);
                        return Binary;
                    }
                }
                return Content;
            }

            if (FileType == 0x00) // T: NUL-padded text
            {
                int End = Content.Length;
                while ((End > 0) && (Content[End - 1] == 0))
                    End--;
                var Text = new byte[End];
                Array.Copy(Content, Text, End);
                return Text;
            }

            return Content;
        }

        private static bool TryOffset(byte[] Data, int Tracks, int Track, int Sector, bool ProDos, out int Offset)
        {
            Offset = 0;
            if ((Track < 0) || (Track >= Tracks) ||
                (Sector < 0) || (Sector >= SectorsPerTrack))
                return false;

            int Slot = ProDos ? DosToProDos[Sector] : Sector;
            long Position = (long)(Track * SectorsPerTrack + Slot) * SectorSize;
            if ((Position < 0) || (Position + SectorSize > Data.Length))
                return false;

            Offset = (int)Position;
            return true;
        }

        private static string DecodeName(byte[] Data, int Offset, int Length)
        {
            var Chars = new char[Length];
            for (int I = 0; I < Length; I++)
                Chars[I] = (char)(Data[Offset + I] & 0x7F);

            return new string(Chars).TrimEnd(' ', '\0');
        }

        private static string Sanitize(string Name)
        {
            var Chars = Name.ToCharArray();
            for (int I = 0; I < Chars.Length; I++)
            {
                char C = Chars[I];
                if ((C < 0x20) || (C == 0x7F))
                    Chars[I] = '_';
                else if ((C == '/') || (C == '\\'))
                    Chars[I] = '_';
            }
            return new string(Chars);
        }

        private Node Find(string Path)
        {
            var Key = Normalize(Path);
            return Nodes.TryGetValue(Key, out var Node) ? Node : null;
        }

        private static string Normalize(string Path)
        {
            if (String.IsNullOrEmpty(Path) || (Path == ".") || (Path == "/"))
                return "";
            return Path.Replace('\\', '/').Trim('/');
        }

        private static string Combine(string Parent, string Name) =>
            String.IsNullOrEmpty(Parent) ? Name : Parent + "/" + Name;
    }
}
