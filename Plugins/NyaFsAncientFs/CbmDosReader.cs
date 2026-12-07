using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Collections.Generic;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Read-only Commodore DOS reader for .d64 (1541), .d71 (1571) and .d81
    /// (1581) images.  CBM DOS is flat: all files live in the root namespace.
    ///
    /// A 1571 image is a 70-track logical disk (side 1 is tracks 36-70), and a
    /// 1581 image has 80 tracks with 40 sectors each; the directory chain and
    /// file chains are stored the same way in all three.
    /// </summary>
    public sealed class CbmDosReader : IFilesystemReader
    {
        private const int SectorSize = 256;
        private const int DirectoryTrack = 18;
        private const int DirectorySector = 1;
        private const int D81DirectoryTrack = 40;

        private enum CbmType
        {
            D64,
            D71,
            D81
        }

        private sealed class Node
        {
            public string Name;
            public byte FileType;
            public uint Mode;
            public byte FirstTrack;
            public byte FirstSector;
            public uint Blocks;
            public uint Size;
            public readonly List<Node> Children = new List<Node>();
        }

        private readonly byte[] Data;
        private readonly int[] SectorCounts;
        private readonly int DirectoryStartTrack;
        private readonly int DirectoryStartSector;
        private readonly Node Root;
        private readonly Dictionary<string, Node> Nodes = new Dictionary<string, Node>(StringComparer.Ordinal);

        public long VolumeBytes => Data.Length;

        public CbmDosReader(byte[] Data, string SourceName = null)
        {
            this.Data = Data ?? throw new ArgumentNullException(nameof(Data));
            if (!TryGetGeometry(this.Data, SourceName, out _, out SectorCounts,
                    out DirectoryStartTrack, out DirectoryStartSector))
                throw new InvalidOperationException("Not a Commodore DOS image");

            Root = new Node { Name = "", FileType = 0 };
            Nodes[""] = Root;
            BuildTree();
        }

        public static bool IsCbmDos(byte[] Data, string SourceName) =>
            TryGetGeometry(Data, SourceName, out _, out _, out _, out _);

        private static bool TryGetGeometry(byte[] Data, string SourceName, out CbmType Type,
            out int[] Counts, out int DirTrack, out int DirSector)
        {
            Type = CbmType.D64;
            Counts = null;
            DirTrack = DirectoryTrack;
            DirSector = DirectorySector;

            if (Data == null)
                return false;

            bool D64Ext = HasExtension(SourceName, ".d64");
            bool D71Ext = HasExtension(SourceName, ".d71");
            bool D81Ext = HasExtension(SourceName, ".d81");

            // .d64: 35 tracks (or 40 with the extended-track variants).
            if (D64Ext || (String.IsNullOrEmpty(SourceName) && (Data.Length >= 174848)))
            {
                if (Data.Length < 174848)
                    return false;

                Counts = BuildD64Counts();
                if (!LooksLikeDirectory(Data, Counts, DirectoryTrack, DirectorySector))
                    return false;
                Type = CbmType.D64;
                return true;
            }

            // .d71: 70 logical tracks (two sides); one directory on track 18.
            if (D71Ext)
            {
                if (Data.Length != 349696)
                    return false;

                Counts = BuildD71Counts();
                if (!LooksLikeDirectory(Data, Counts, DirectoryTrack, DirectorySector))
                    return false;
                Type = CbmType.D71;
                return true;
            }

            // .d81: 80 tracks x 40 sectors; disk header at 40/0 points at the
            // first directory sector, BAM at 40/1 and 40/2.
            if (D81Ext)
            {
                if (Data.Length != 819200)
                    return false;

                Counts = BuildD81Counts();
                if (!LooksLikeD81Header(Data, Counts, out int HeaderDirTrack, out int HeaderDirSector))
                    return false;

                DirTrack = HeaderDirTrack;
                DirSector = HeaderDirSector;
                if (!LooksLikeDirectory(Data, Counts, DirTrack, DirSector))
                    return false;
                Type = CbmType.D81;
                return true;
            }

            return false;
        }

        private static bool HasExtension(string SourceName, string Extension) =>
            (SourceName != null) && SourceName.EndsWith(Extension, StringComparison.OrdinalIgnoreCase);

        private static bool LooksLikeDirectory(byte[] Data, int[] Counts, int Track, int Sector)
        {
            if (!TryOffset(Data, Counts, Track, Sector, out int Offset))
                return false;
            if (Offset + SectorSize > Data.Length)
                return false;

            int NextTrack = Data[Offset];
            int NextSector = Data[Offset + 1];
            if (NextTrack == 0)
                return true;
            return (NextTrack <= Counts.Length) && (NextSector < Counts[NextTrack - 1]);
        }

        private static bool LooksLikeD81Header(byte[] Data, int[] Counts, out int DirTrack, out int DirSector)
        {
            DirTrack = 0;
            DirSector = 0;
            if (!TryOffset(Data, Counts, D81DirectoryTrack, 0, out int Header))
                return false;
            if (Header + 32 > Data.Length)
                return false;

            DirTrack = Data[Header];
            DirSector = Data[Header + 1];
            if ((DirTrack < 1) || (DirTrack > Counts.Length) || (DirSector >= Counts[DirTrack - 1]))
                return false;
            if (Data[Header + 2] != 0x44) // 'D' = 1581 DOS
                return false;

            if (!TryOffset(Data, Counts, D81DirectoryTrack, 1, out int Bam))
                return false;
            if (Bam + 4 > Data.Length)
                return false;
            if ((Data[Bam] != D81DirectoryTrack) || (Data[Bam + 1] != 2))
                return false;

            return true;
        }

        private static int[] BuildD64Counts()
        {
            var Result = new int[40];
            for (int Track = 1; Track <= Result.Length; Track++)
                Result[Track - 1] = (Track <= 17) ? 21 : (Track <= 24) ? 19 : (Track <= 30) ? 18 : 17;
            return Result;
        }

        private static int[] BuildD71Counts()
        {
            var Result = new int[70];
            for (int Track = 1; Track <= Result.Length; Track++)
            {
                int Zone = ((Track - 1) % 35) + 1;
                Result[Track - 1] = (Zone <= 17) ? 21 : (Zone <= 24) ? 19 : (Zone <= 30) ? 18 : 17;
            }
            return Result;
        }

        private static int[] BuildD81Counts()
        {
            var Result = new int[80];
            for (int Track = 0; Track < Result.Length; Track++)
                Result[Track] = 40;
            return Result;
        }

        public byte[] Read(string Path)
        {
            var Node = Find(Path);
            if (Node == null)
                return null;
            return ReadChain(Node.FirstTrack, Node.FirstSector);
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
                    Child.Size));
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
            int Track = DirectoryStartTrack;
            int Sector = DirectoryStartSector;
            int Guard = 0;

            while ((Track != 0) && (Guard++ < 256))
            {
                int Offset;
                if (!TryOffset(Track, Sector, out Offset) || (Offset + SectorSize > Data.Length))
                    break;

                int NextTrack = Data[Offset];
                int NextSector = Data[Offset + 1];

                for (int I = 0; I < 8; I++)
                {
                    int Entry = Offset + 2 + I * 32;
                    if (Entry + 32 > Data.Length)
                        break;

                    byte Type = Data[Entry];
                    byte FileType = (byte)(Type & 0x0F);
                    if (FileType == 0)
                        continue;

                    string Name = DecodeName(Data, Entry + 3, 16);
                    if (Name.Length == 0)
                        continue;

                    var Node = new Node
                    {
                        Name = Sanitize(Name),
                        FileType = FileType,
                        Mode = ((Type & 0x40) != 0) ? 0x124u : 0x1A4u,
                        FirstTrack = Data[Entry + 1],
                        FirstSector = Data[Entry + 2],
                        Blocks = (uint)(Data[Entry + 28] | (Data[Entry + 29] << 8))
                    };
                    Node.Size = (uint)ReadChain(Node.FirstTrack, Node.FirstSector).Length;

                    Root.Children.Add(Node);
                    Nodes[Node.Name] = Node;
                }

                Track = NextTrack;
                Sector = NextSector;
            }
        }

        private byte[] ReadChain(byte Track, byte Sector)
        {
            var Result = new List<byte>();
            int Guard = 0;

            while ((Track != 0) && (Guard++ < 4096))
            {
                int Offset;
                if (!TryOffset(Track, Sector, out Offset) || (Offset + SectorSize > Data.Length))
                    break;

                int NextTrack = Data[Offset];
                int NextSector = Data[Offset + 1];
                for (int I = 2; I < SectorSize; I++)
                    Result.Add(Data[Offset + I]);

                if ((NextTrack == 0) && (NextSector == 0))
                    break;

                Track = (byte)NextTrack;
                Sector = (byte)NextSector;
            }

            return Result.ToArray();
        }

        private bool TryOffset(int Track, int Sector, out int Offset) =>
            TryOffset(Data, SectorCounts, Track, Sector, out Offset);

        private static bool TryOffset(byte[] Data, int[] Counts, int Track, int Sector, out int Offset)
        {
            Offset = 0;
            if (Counts == null)
                return false;
            if ((Track < 1) || (Track > Counts.Length) ||
                (Sector < 0) || (Sector >= Counts[Track - 1]))
                return false;

            int Sectors = 0;
            for (int I = 0; I < Track - 1; I++)
                Sectors += Counts[I];

            long Position = (long)(Sectors + Sector) * SectorSize;
            if ((Position < 0) || (Position + SectorSize > Data.Length))
                return false;

            Offset = (int)Position;
            return true;
        }

        private static string DecodeName(byte[] Data, int Offset, int Length)
        {
            int End = Offset;
            while ((End < Offset + Length) && (Data[End] != 0xA0) && (Data[End] != 0))
                End++;

            var Chars = new char[End - Offset];
            for (int I = 0; I < Chars.Length; I++)
            {
                byte B = Data[Offset + I];
                if ((B >= 0x41) && (B <= 0x5A))
                    Chars[I] = (char)('A' + (B - 0x41));
                else if ((B >= 0xC1) && (B <= 0xDA))
                    Chars[I] = (char)('A' + (B - 0xC1));
                else if ((B >= 0x20) && (B <= 0x7E))
                    Chars[I] = (char)B;
                else
                    Chars[I] = '?';
            }
            return new string(Chars).TrimEnd();
        }

        private static string Sanitize(string Name) =>
            Name.Replace('/', '_').Replace('\\', '_');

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
