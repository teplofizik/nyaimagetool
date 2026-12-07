using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Collections.Generic;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Read-only Acorn DFS reader for BBC Micro / Electron disc images
    /// (.ssd single-sided, .dsd double-sided with two interleaved volumes).
    ///
    /// DFS has no subdirectories: the catalogue stores a one-character
    /// directory for each file, and all directories share the volume catalogue.
    /// This reader exposes each DFS directory as a NyaFS directory; a .dsd image
    /// exposes its two volumes as side0/side1.
    /// </summary>
    public sealed class AcornDfsReader : IFilesystemReader
    {
        private const int SectorSize = 256;
        private const int SectorsPerTrack = 10;
        private const int MaxFiles = 31;

        private sealed class DfsFile
        {
            public string Name;
            public char Directory;
            public bool Locked;
            public uint Load;
            public uint Exec;
            public uint Length;
            public int Start;
        }

        private sealed class Catalogue
        {
            public int Side;
            public string Title;
            public int DiscSize;
            public readonly List<DfsFile> Files = new List<DfsFile>();
        }

        private sealed class Node
        {
            public string Name;
            public bool Directory;
            public uint Mode;
            public byte[] Content;
            public readonly List<Node> Children = new List<Node>();
        }

        private readonly byte[] Data;
        private readonly int Tracks;
        private readonly int Sides;
        private readonly int DiscSize;
        private readonly Catalogue[] Catalogues;
        private readonly Node Root;
        private readonly Dictionary<string, Node> Nodes = new Dictionary<string, Node>(StringComparer.Ordinal);

        public long VolumeBytes => Data.Length;

        public AcornDfsReader(byte[] Data, string SourceName = null)
        {
            this.Data = Data ?? throw new ArgumentNullException(nameof(Data));
            if (!TryOpen(Data, SourceName, out Tracks, out Sides, out Catalogues))
                throw new InvalidOperationException("Not an Acorn DFS disc image");

            DiscSize = Catalogues.Length > 0 ? Catalogues[0].DiscSize : 0;
            Root = new Node { Name = "", Directory = true, Mode = 0x1ED };
            Nodes[""] = Root;
            BuildTree();
        }

        public static bool IsAcornDfs(byte[] Data, string SourceName) =>
            TryOpen(Data, SourceName, out _, out _, out _);

        private static bool TryOpen(byte[] Data, string SourceName, out int Tracks, out int Sides,
            out Catalogue[] Catalogues)
        {
            Tracks = 0;
            Sides = 0;
            Catalogues = null;

            if ((Data == null) || (Data.Length < 2 * 10 * SectorSize))
                return false;

            bool PreferDsd = (SourceName != null) &&
                SourceName.EndsWith(".dsd", StringComparison.OrdinalIgnoreCase);
            bool PreferSsd = (SourceName != null) &&
                SourceName.EndsWith(".ssd", StringComparison.OrdinalIgnoreCase);

            // 102400 = 40 tracks x 1 side, 204800 = 80 tracks x 1 side or
            // 40 tracks x 2 sides, 409600 = 80 tracks x 2 sides.
            var Candidates = new List<(int Tracks, int Sides, Catalogue[] Cats, int Score)>();
            foreach (int S in new[] { 1, 2 })
            {
                if ((Data.Length % (S * SectorsPerTrack * SectorSize)) != 0)
                    continue;

                int T = Data.Length / (S * SectorsPerTrack * SectorSize);
                if ((T != 40) && (T != 80))
                    continue;

                var Cats = ReadCatalogues(Data, T, S);
                if (Cats == null)
                    continue;
                int Score = 0;
                foreach (var Cat in Cats)
                    if (Cat != null)
                        Score += Cat.Files.Count;
                Candidates.Add((T, S, Cats, Score));
            }

            if (Candidates.Count == 0)
                return false;

            (int Tracks, int Sides, Catalogue[] Cats, int Score) Best = Candidates[0];
            foreach (var Candidate in Candidates)
            {
                if (Candidate.Score > Best.Score)
                    Best = Candidate;
                else if ((Candidate.Score == Best.Score) &&
                         (Candidate.Sides == 2) && PreferDsd && (Best.Sides == 1))
                    Best = Candidate;
                else if ((Candidate.Score == Best.Score) &&
                         (Candidate.Sides == 1) && PreferSsd && (Best.Sides == 2))
                    Best = Candidate;
            }

            Tracks = Best.Tracks;
            Sides = Best.Sides;
            Catalogues = Best.Cats;
            return true;
        }

        private static Catalogue[] ReadCatalogues(byte[] Data, int Tracks, int Sides)
        {
            var Result = new Catalogue[Sides];
            bool Any = false;
            for (int Side = 0; Side < Sides; Side++)
            {
                // A formatted volume always has a valid side-0 catalogue; the
                // other side of a .dsd may be blank or unformatted.
                if (TryReadCatalogue(Data, Tracks, Sides, Side, out Catalogue Cat))
                {
                    Result[Side] = Cat;
                    Any = true;
                }
            }
            return Any && (Result[0] != null) ? Result : null;
        }

        private static bool TryReadCatalogue(byte[] Data, int Tracks, int Sides, int Side,
            out Catalogue Cat)
        {
            Cat = null;
            int DiscSize = Tracks * SectorsPerTrack;
            if (!TrySectorOffset(Data, Tracks, Sides, 0, 0, Side, out int O0))
                return false;
            if (!TrySectorOffset(Data, Tracks, Sides, 0, 1, Side, out int O1))
                return false;
            if ((O0 + SectorSize > Data.Length) || (O1 + SectorSize > Data.Length))
                return false;

            var S0 = new byte[SectorSize];
            var S1 = new byte[SectorSize];
            Array.Copy(Data, O0, S0, 0, SectorSize);
            Array.Copy(Data, O1, S1, 0, SectorSize);

            int Size = S1[7] | ((S1[6] & 0x03) << 8);
            if (Size != DiscSize)
                return false;
            if ((S1[6] & 0xCC) != 0) // reserved bits
                return false;

            int FileOffset = S1[5];
            if ((FileOffset % 8) != 0 || (FileOffset > MaxFiles * 8))
                return false;

            var TitleBytes = new byte[12];
            Array.Copy(S0, 0, TitleBytes, 0, 8);
            Array.Copy(S1, 0, TitleBytes, 8, 4);
            string Title = DecodeTitle(TitleBytes);
            if (Title == null)
                return false;

            var CatLocal = new Catalogue { Side = Side, Title = Title, DiscSize = DiscSize };
            var Names = new HashSet<string>(StringComparer.Ordinal);
            int Count = FileOffset / 8;
            int PreviousStart = DiscSize;

            for (int I = 0; I < Count; I++)
            {
                int NameOffset = 8 + I * 8;
                int AttrOffset = 8 + I * 8;

                if (!TryDecodeName(S0, NameOffset, out string Name) ||
                    !TryDecodeDirectory(S0[NameOffset + 7], out char Directory))
                    return false;

                bool Locked = (S0[NameOffset + 7] & 0x80) != 0;
                uint Load = (uint)(S1[AttrOffset] | (S1[AttrOffset + 1] << 8) |
                                   (((S1[AttrOffset + 6] >> 2) & 3) << 16));
                uint Exec = (uint)(S1[AttrOffset + 2] | (S1[AttrOffset + 3] << 8) |
                                   (((S1[AttrOffset + 6] >> 6) & 3) << 16));
                uint Length = (uint)(S1[AttrOffset + 4] | (S1[AttrOffset + 5] << 8) |
                                     (((S1[AttrOffset + 6] >> 4) & 3) << 16));
                int Start = S1[AttrOffset + 7] | ((S1[AttrOffset + 6] & 0x03) << 8);

                if ((Start <= 1) || (Start >= DiscSize))
                    return false;
                if (Length > DiscSize * SectorSize)
                    return false;

                int Needed = (int)((Length + SectorSize - 1) / SectorSize);
                if (Start + Needed > DiscSize)
                    return false;

                if (Length > 0)
                {
                    if (Start >= PreviousStart)
                        return false;
                    if (Start + Needed > PreviousStart)
                        return false;
                    PreviousStart = Start;
                }

                string Key = Directory + "\x01" + Name;
                if (!Names.Add(Key))
                    return false;

                CatLocal.Files.Add(new DfsFile
                {
                    Name = Name,
                    Directory = Directory,
                    Locked = Locked,
                    Load = Load,
                    Exec = Exec,
                    Length = Length,
                    Start = Start
                });
            }

            Cat = CatLocal;
            return true;
        }

        private static string DecodeTitle(byte[] Bytes)
        {
            var Chars = new char[Bytes.Length];
            for (int I = 0; I < Bytes.Length; I++)
            {
                byte B = Bytes[I];
                if ((B == 0) || (B == 0x20))
                {
                    Chars[I] = ' ';
                    continue;
                }
                if ((B < 0x20) || (B > 0x7E))
                    return null;
                Chars[I] = (char)B;
            }
            return new string(Chars).TrimEnd();
        }

        private static bool TryDecodeName(byte[] Sector, int Offset, out string Name)
        {
            Name = null;
            int End = 7;
            while ((End > 0) && (Sector[Offset + End - 1] == 0x20))
                End--;
            if (End == 0)
                return false;

            var Chars = new char[End];
            for (int I = 0; I < End; I++)
            {
                byte B = Sector[Offset + I];
                if (!IsValidNameChar((char)B))
                    return false;
                Chars[I] = (char)B;
            }
            Name = new string(Chars);
            return true;
        }

        private static bool TryDecodeDirectory(byte Dir, out char Directory)
        {
            Directory = (char)(Dir & 0x7F);
            if (Directory == 0x20) // Acorn System DFS uses a space directory
                return true;
            return IsValidNameChar(Directory);
        }

        private static bool IsValidNameChar(char C)
        {
            if ((C < 0x21) || (C > 0x7E))
                return false;
            return (C != '.') && (C != ':') && (C != '"') && (C != '#') && (C != '*') && (C != '/');
        }

        private void BuildTree()
        {
            for (int Side = 0; Side < Catalogues.Length; Side++)
            {
                var Cat = Catalogues[Side];
                if (Cat == null)
                    continue;

                Node Parent = Root;

                if (Sides == 2)
                {
                    Parent = new Node
                    {
                        Name = "side" + Side.ToString(),
                        Directory = true,
                        Mode = 0x1ED
                    };
                    Root.Children.Add(Parent);
                    Nodes[Parent.Name] = Parent;
                }

                var Directories = new Dictionary<char, Node>();
                foreach (var File in Cat.Files)
                {
                    if (!Directories.TryGetValue(File.Directory, out Node Dir))
                    {
                        string DirName = Sanitize(File.Directory.ToString());
                        Dir = new Node
                        {
                            Name = DirName,
                            Directory = true,
                            Mode = 0x1ED
                        };
                        Parent.Children.Add(Dir);
                        Nodes[Combine(Parent.Name, DirName)] = Dir;
                        Directories[File.Directory] = Dir;
                    }

                    string Name = Sanitize(File.Name);
                    string Unique = Name;
                    for (int Suffix = 2; Nodes.ContainsKey(Combine(Combine(Parent.Name, Dir.Name), Unique)); Suffix++)
                        Unique = Name + "~" + Suffix;

                    var Node = new Node
                    {
                        Name = Unique,
                        Directory = false,
                        Mode = File.Locked ? 0x124u : 0x1A4u,
                        Content = ReadFile(Side, File)
                    };
                    Dir.Children.Add(Node);
                    Nodes[Combine(Combine(Parent.Name, Dir.Name), Unique)] = Node;
                }
            }
        }

        private byte[] ReadFile(int Side, DfsFile File)
        {
            if (File.Length == 0)
                return Array.Empty<byte>();

            var Result = new byte[File.Length];
            int Written = 0;
            int Lba = File.Start;
            while (Written < Result.Length)
            {
                if (!TrySectorOffset(Data, Tracks, Sides, Lba / SectorsPerTrack,
                        Lba % SectorsPerTrack, Side, out int Offset))
                    break;

                int Copy = Math.Min(SectorSize, Result.Length - Written);
                Array.Copy(Data, Offset, Result, Written, Copy);
                Written += Copy;
                Lba++;
            }

            return Result;
        }

        private static bool TrySectorOffset(byte[] Data, int Tracks, int Sides, int Track,
            int Sector, int Side, out int Offset)
        {
            Offset = 0;
            if ((Track < 0) || (Track >= Tracks) || (Sector < 0) || (Sector >= SectorsPerTrack) ||
                (Side < 0) || (Side >= Sides))
                return false;

            long Position = Sides == 1
                ? ((long)Track * SectorsPerTrack + Sector) * SectorSize
                : (((long)Track * 2 + Side) * SectorsPerTrack + Sector) * SectorSize;
            if ((Position < 0) || (Position + SectorSize > Data.Length))
                return false;

            Offset = (int)Position;
            return true;
        }

        public byte[] Read(string Path)
        {
            var Node = Find(Path);
            return (Node == null || Node.Directory) ? null : Node.Content;
        }

        public string ReadLink(string Path) => null;

        public DeviceInfo ReadDevice(string Path) => null;

        public FilesystemEntry[] ReadDir(string Path)
        {
            var Node = Find(Path);
            if ((Node == null) || !Node.Directory)
                return Array.Empty<FilesystemEntry>();

            var Parent = Normalize(Path);
            var Result = new List<FilesystemEntry>();
            foreach (var Child in Node.Children)
            {
                Result.Add(new FilesystemEntry(
                    Child.Directory ? FilesystemItemType.Directory : FilesystemItemType.File,
                    Combine(Parent, Child.Name),
                    0,
                    0,
                    Child.Mode,
                    Child.Directory ? 0u : (uint)Child.Content.Length));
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

        private static string Sanitize(string Name)
        {
            var Chars = Name.ToCharArray();
            for (int I = 0; I < Chars.Length; I++)
            {
                char C = Chars[I];
                if ((C < 0x20) || (C == 0x7F) || (C == '/') || (C == '\\'))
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
