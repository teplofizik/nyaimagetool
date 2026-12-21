using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Read-only AMSDOS/CP/M 2.2 reader for Amstrad CPC disks. Accepts CPCEMU
    /// standard and Extended DSK containers (sector IDs looked up per track,
    /// so track interleaving is transparent), raw 40-track CPC sector images,
    /// and linear logical AMSDOS volumes. DATA (0 reserved tracks, 180 1 KiB
    /// blocks) and SYSTEM (2 reserved tracks, 171 blocks) formats are detected
    /// by sector IDs (0xC1..0xC9 / 0x41..0x49).
    ///
    /// A valid 128-byte AMSDOS header at the start of a file is stripped from
    /// the exposed content; its type/load/exec values are reported as xattrs
    /// (user.amsdos.type/load/exec) so a later write can recreate it. Files
    /// without a valid header are exposed as raw 128-byte records (including
    /// their padding), like CP/M.
    /// </summary>
    public sealed class AmsdosReader : IFilesystemReader, IReadCompleteness
    {
        private const int DirectorySize = AmsdosFormat.DirectoryBlocks * AmsdosFormat.BlockSize;
        private const int ExtentRecords = 128;
        private const int BlocksPerExtent = 16;
        private const int FileRecordSize = 128;
        private const int FileBlockSize = 1024;
        private const int RawTrackBytes = AmsdosFormat.SectorsPerTrack * AmsdosFormat.SectorSize;

        private sealed class CatalogEntry
        {
            public int User;
            public int Extent;
            public int Records;
            public bool ReadOnly;
            public bool Hidden;
            public byte[] Blocks;
        }

        private sealed class Group
        {
            public int User;
            public string Field;
            public string Base;
            public string Extension;
            public bool ReadOnly;
            public bool Hidden;
            public readonly List<CatalogEntry> Entries = new List<CatalogEntry>();
        }

        private sealed class Node
        {
            public string Name;
            public string Path;
            public bool IsDirectory;
            public uint Mode;
            public uint Size;
            public byte[] Content;
            public Dictionary<string, byte[]> Xattrs;
            public readonly List<Node> Children = new List<Node>();
        }

        private readonly Node Root = new Node
        {
            Name = "",
            Path = "",
            IsDirectory = true,
            Mode = 0x1ED
        };
        private readonly Dictionary<string, Node> Nodes = new Dictionary<string, Node>(StringComparer.Ordinal);
        private byte[] Volume;

        public AmsdosFormat Format { get; private set; }
        /// <summary>True when the input was a CPCEMU standard or Extended DSK container.</summary>
        public bool IsDskContainer { get; private set; }
        /// <summary>Parsed DSK container when <see cref="IsDskContainer"/> is true, otherwise null.</summary>
        public CpcDskImage Container { get; private set; }
        /// <summary>Input image size in bytes (container size for DSK files).</summary>
        public long VolumeBytes { get; private set; }
        /// <summary>Logical AMSDOS volume size (180 KiB DATA / 171 KiB SYSTEM).</summary>
        public long LogicalBytes => (Volume == null) ? 0 : Volume.LongLength;
        public int BlockCount => (Format == null) ? 0 : Format.Blocks;
        /// <summary>True when every directory entry and block pointer was consistent.</summary>
        public bool IsComplete { get; private set; }
        public int FileCount { get; private set; }

        private AmsdosReader()
        {
            Nodes[""] = Root;
        }

        public static bool IsAmsdos(byte[] Data, string SourceName = null) =>
            TryCreate(Data, SourceName, out _);

        public AmsdosReader(byte[] Data, string SourceName = null) : this()
        {
            if (!TryCreate(Data, SourceName, out var Parsed))
                throw new InvalidOperationException("Not an AMSDOS/CPC DSK filesystem");

            Volume = Parsed.Volume;
            Format = Parsed.Format;
            IsDskContainer = Parsed.IsDskContainer;
            Container = Parsed.Container;
            VolumeBytes = Parsed.VolumeBytes;
            foreach (var Node in Parsed.Nodes)
                Nodes[Node.Key] = Node.Value;
            Root.IsDirectory = true;
            Root.Children.AddRange(Parsed.Root.Children);
            IsComplete = Parsed.IsComplete;
            FileCount = Parsed.FileCount;
        }

        private static bool TryCreate(byte[] Data, string SourceName, out AmsdosReader Reader)
        {
            Reader = null;
            if (Data == null)
                return false;

            if (CpcDskImage.StartsWithMagic(Data))
            {
                if (!CpcDskImage.TryRead(Data, out var Dsk))
                    return false;

                var Fmt = MatchFormat(Dsk);
                if (Fmt == null)
                    return false;

                var Vol = BuildVolumeFromDsk(Dsk, Fmt);
                if (Vol == null)
                    return false;

                var R = new AmsdosReader
                {
                    Volume = Vol,
                    Format = Fmt,
                    IsDskContainer = true,
                    Container = Dsk,
                    VolumeBytes = Data.Length
                };
                R.BuildTree();
                Reader = R;
                return true;
            }

            bool RawShape = Data.Length ==
                AmsdosFormat.Tracks * RawTrackBytes;
            if (RawShape)
            {
                var RawData = new byte[AmsdosFormat.Data.Blocks * FileBlockSize];
                Array.Copy(Data, 0, RawData, 0, RawData.Length);
                var R = new AmsdosReader
                {
                    Volume = RawData,
                    Format = AmsdosFormat.Data,
                    IsDskContainer = false,
                    VolumeBytes = Data.Length
                };
                R.BuildTree();
                if (R.IsComplete && (R.FileCount > 0))
                {
                    Reader = R;
                    return true;
                }

                int SystemOffset = AmsdosFormat.System.ReservedTracks * RawTrackBytes;
                int SystemLength = AmsdosFormat.System.Blocks * FileBlockSize;
                if (SystemOffset + SystemLength <= Data.Length)
                {
                    var SystemData = new byte[SystemLength];
                    Array.Copy(Data, SystemOffset, SystemData, 0, SystemLength);
                    var S = new AmsdosReader
                    {
                        Volume = SystemData,
                        Format = AmsdosFormat.System,
                        IsDskContainer = false,
                        VolumeBytes = Data.Length
                    };
                    S.BuildTree();
                    if (S.IsComplete && (S.FileCount > 0))
                    {
                        Reader = S;
                        return true;
                    }
                }
                return false;
            }

            if (Data.Length == AmsdosFormat.System.Blocks * FileBlockSize)
            {
                var SystemVolume = new byte[Data.Length];
                Array.Copy(Data, 0, SystemVolume, 0, Data.Length);
                var R = new AmsdosReader
                {
                    Volume = SystemVolume,
                    Format = AmsdosFormat.System,
                    IsDskContainer = false,
                    VolumeBytes = Data.Length
                };
                R.BuildTree();
                if (R.IsComplete && (R.FileCount > 0))
                {
                    Reader = R;
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Check that a DSK image has the uniform 40x1x9x512 AMSDOS geometry
        /// with sector IDs 0xC1..0xC9 (DATA) or 0x41..0x49 (SYSTEM).
        /// </summary>
        public static AmsdosFormat MatchFormat(CpcDskImage Dsk)
        {
            if ((Dsk == null) || (Dsk.Cylinders != AmsdosFormat.Tracks) ||
                (Dsk.Sides != AmsdosFormat.Sides))
                return null;

            foreach (var Fmt in new[] { AmsdosFormat.Data, AmsdosFormat.System })
            {
                bool Ok = true;
                for (int TrackNo = 0; (TrackNo < AmsdosFormat.Tracks) && Ok; TrackNo++)
                {
                    var Track = Dsk.FindTrack(TrackNo, 0);
                    if ((Track == null) || (Track.SectorCount != AmsdosFormat.SectorsPerTrack))
                    {
                        Ok = false;
                        break;
                    }

                    var Seen = new bool[AmsdosFormat.SectorsPerTrack];
                    foreach (var Sector in Track.Sectors)
                    {
                        if (Sector.Size != AmsdosFormat.SectorSize)
                        {
                            Ok = false;
                            break;
                        }

                        int Index = Sector.Id - Fmt.FirstSectorId;
                        if ((Index < 0) || (Index >= AmsdosFormat.SectorsPerTrack) || Seen[Index])
                        {
                            Ok = false;
                            break;
                        }
                        Seen[Index] = true;
                    }

                    for (int I = 0; (I < Seen.Length) && Ok; I++)
                        if (!Seen[I])
                            Ok = false;
                }

                if (Ok)
                    return Fmt;
            }
            return null;
        }

        private static byte[] BuildVolumeFromDsk(CpcDskImage Dsk, AmsdosFormat Format)
        {
            int BlockCount = Format.Blocks;
            var Vol = new byte[BlockCount * FileBlockSize];
            int SectorCount = BlockCount * 2;
            for (int S = 0; S < SectorCount; S++)
            {
                int LogicalTrack = S / AmsdosFormat.SectorsPerTrack;
                int LogicalSector = S % AmsdosFormat.SectorsPerTrack;
                int PhysicalTrack = Format.ReservedTracks + LogicalTrack;
                int Id = Format.FirstSectorId + LogicalSector;
                var Sector = Dsk.FindSector(PhysicalTrack, 0, Id);
                if ((Sector == null) || (Sector.Size != AmsdosFormat.SectorSize))
                    return null;
                Array.Copy(Sector.Data, 0, Vol, S * AmsdosFormat.SectorSize,
                    AmsdosFormat.SectorSize);
            }
            return Vol;
        }

        private void BuildTree()
        {
            bool Clean = true;
            var Groups = new List<Group>();
            var IndexByKey = new Dictionary<string, Group>(StringComparer.Ordinal);
            int DirectoryBytes = Math.Min(DirectorySize, Volume.Length);

            for (int Slot = 0; Slot < AmsdosFormat.DirectoryEntries; Slot++)
            {
                int O = Slot * 32;
                if (O + 32 > DirectoryBytes)
                {
                    Clean = false;
                    break;
                }

                bool AllZero = true;
                for (int I = 0; I < 32; I++)
                {
                    if (Volume[O + I] != 0)
                    {
                        AllZero = false;
                        break;
                    }
                }
                if (AllZero)
                    continue;

                int User = Volume[O];
                if ((User == 0xE5) || (User > 15))
                    continue;

                var Chars = new char[11];
                bool Valid = true;
                for (int I = 0; I < 11; I++)
                {
                    int B = Volume[O + 1 + I] & 0x7F;
                    if (B == 0)
                        B = ' ';
                    if ((B < 0x20) || (B == 0x7F))
                    {
                        Valid = false;
                        break;
                    }
                    Chars[I] = (char)B;
                }
                if (!Valid)
                {
                    Clean = false;
                    continue;
                }

                string Field = new string(Chars);
                string BaseName = Field.Substring(0, 8).TrimEnd(' ');
                string ExtName = Field.Substring(8, 3).TrimEnd(' ');
                if (BaseName.Length == 0)
                    continue;

                bool ReadOnly = (Volume[O + 9] & 0x80) != 0;
                bool Hidden = (Volume[O + 10] & 0x80) != 0;
                int Extent = (Volume[O + 12] & 0x1F) | ((Volume[O + 14] & 0x3F) << 5);
                int Records = Volume[O + 15];
                var Blocks = new byte[16];
                Array.Copy(Volume, O + 16, Blocks, 0, 16);

                bool AnyBlock = false;
                for (int I = 0; I < 16; I++)
                    if (Blocks[I] != 0)
                    {
                        AnyBlock = true;
                        break;
                    }
                int EffectiveRecords = ((Records == 0) && AnyBlock) ? ExtentRecords : Records;

                int BlocksUsed = Math.Min(16, (EffectiveRecords + 7) / 8);
                for (int B = 0; B < BlocksUsed; B++)
                {
                    int Block = Blocks[B];
                    if ((Block != 0) && ((Block < AmsdosFormat.DirectoryBlocks) ||
                        (Block >= Format.Blocks)))
                        Clean = false;
                }

                string Key = User.ToString() + "|" + Field;
                if (!IndexByKey.TryGetValue(Key, out var Group))
                {
                    Group = new Group
                    {
                        User = User,
                        Field = Field,
                        Base = BaseName,
                        Extension = ExtName,
                        ReadOnly = ReadOnly,
                        Hidden = Hidden
                    };
                    IndexByKey[Key] = Group;
                    Groups.Add(Group);
                }

                Group.Entries.Add(new CatalogEntry
                {
                    User = User,
                    Extent = Extent,
                    Records = EffectiveRecords,
                    ReadOnly = ReadOnly,
                    Hidden = Hidden,
                    Blocks = Blocks
                });
            }

            var UserDirectories = new Dictionary<int, Node>();
            foreach (var Group in Groups)
            {
                var FileNode = BuildFileNode(Group, ref Clean);
                if (FileNode == null)
                    continue;

                Node Parent;
                if (Group.User == 0)
                {
                    Parent = Root;
                }
                else if (!UserDirectories.TryGetValue(Group.User, out Parent))
                {
                    Parent = new Node
                    {
                        Name = "u" + Group.User.ToString("00"),
                        Path = "u" + Group.User.ToString("00"),
                        IsDirectory = true,
                        Mode = 0x1ED
                    };
                    UserDirectories[Group.User] = Parent;
                    Nodes[Parent.Path] = Parent;
                    Root.Children.Add(Parent);
                }

                FileNode.Path = Combine(Parent.Path, FileNode.Name);
                if (Nodes.ContainsKey(FileNode.Path))
                {
                    Clean = false;
                    continue;
                }
                Nodes[FileNode.Path] = FileNode;
                Parent.Children.Add(FileNode);
                FileCount++;
            }

            IsComplete = Clean;
        }

        private Node BuildFileNode(Group Group, ref bool Clean)
        {
            var ByExtent = new Dictionary<int, CatalogEntry>();
            foreach (var Entry in Group.Entries)
                ByExtent[Entry.Extent] = Entry;

            int MaxExtent = 0;
            foreach (var Extent in ByExtent.Keys)
                if (Extent > MaxExtent)
                    MaxExtent = Extent;

            if (!ByExtent.ContainsKey(0))
                Clean = false;
            for (int Extent = 0; Extent <= MaxExtent; Extent++)
                if (!ByExtent.ContainsKey(Extent))
                    Clean = false;

            var Last = ByExtent[MaxExtent];
            int LastRecords = (MaxExtent == Last.Extent) ? Last.Records : 0;
            long SizeLong = (long)MaxExtent * BlocksPerExtent * FileBlockSize +
                (long)LastRecords * FileRecordSize;
            long MaxSize = (long)Format.Blocks * FileBlockSize;
            if ((SizeLong < 0) || (SizeLong > MaxSize))
            {
                Clean = false;
                SizeLong = MaxSize;
            }

            var Raw = new byte[(int)SizeLong];
            foreach (var Pair in ByExtent)
            {
                int ExtentNo = Pair.Key;
                var Entry = Pair.Value;
                int RecordsHere = (ExtentNo == MaxExtent) ? LastRecords : ExtentRecords;
                if (RecordsHere <= 0)
                    continue;

                int BlocksUsed = Math.Min(BlocksPerExtent, (RecordsHere + 7) / 8);
                for (int B = 0; B < BlocksUsed; B++)
                {
                    int Block = Entry.Blocks[B];
                    long Dest = ((long)ExtentNo * BlocksPerExtent + B) * FileBlockSize;
                    if (Dest >= Raw.Length)
                        break;
                    if (Block == 0)
                        continue;
                    if ((Block < AmsdosFormat.DirectoryBlocks) || (Block >= Format.Blocks))
                    {
                        Clean = false;
                        continue;
                    }

                    int Src = Block * FileBlockSize;
                    int Count = (int)Math.Min(FileBlockSize, Raw.Length - Dest);
                    if (Src + Count > Volume.Length)
                    {
                        Clean = false;
                        continue;
                    }
                    Array.Copy(Volume, Src, Raw, (int)Dest, Count);
                }
            }

            byte[] Payload;
            var Xattrs = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            if (AmsdosHeader.TryParse(Raw, out int Type, out int LoadAddress,
                    out int ExecAddress, out int Length))
            {
                Payload = new byte[Length];
                Array.Copy(Raw, AmsdosFormat.HeaderSize, Payload, 0, Length);
                Xattrs["user.amsdos.type"] = Encoding.ASCII.GetBytes(Type.ToString());
                Xattrs["user.amsdos.load"] = Encoding.ASCII.GetBytes("0x" + LoadAddress.ToString("x4"));
                Xattrs["user.amsdos.exec"] = Encoding.ASCII.GetBytes("0x" + ExecAddress.ToString("x4"));
            }
            else
            {
                Payload = Raw;
            }

            if (Group.Hidden)
                Xattrs["user.amsdos.hidden"] = Encoding.ASCII.GetBytes("1");

            string Name = Group.Base + ((Group.Extension.Length > 0) ? "." + Group.Extension : "");
            return new Node
            {
                Name = Name,
                IsDirectory = false,
                Mode = Group.ReadOnly ? 0x124u : 0x1A4u,
                Size = (uint)Payload.Length,
                Content = Payload,
                Xattrs = Xattrs
            };
        }

        public byte[] Read(string Path)
        {
            var Node = Find(Path);
            if ((Node == null) || Node.IsDirectory)
                return null;
            return (byte[])Node.Content.Clone();
        }

        public string ReadLink(string Path) => null;

        public DeviceInfo ReadDevice(string Path) => null;

        public FilesystemEntry[] ReadDir(string Path)
        {
            var Node = Find(Path);
            if ((Node == null) || !Node.IsDirectory)
                return Array.Empty<FilesystemEntry>();

            var Parent = Normalize(Path);
            var Result = new List<FilesystemEntry>();
            foreach (var Child in Node.Children)
            {
                var Entry = new FilesystemEntry(
                    Child.IsDirectory ? FilesystemItemType.Directory : FilesystemItemType.File,
                    Combine(Parent, Child.Name),
                    0,
                    0,
                    Child.Mode,
                    Child.IsDirectory ? 0u : Child.Size);
                if ((Child.Xattrs != null) && (Child.Xattrs.Count > 0))
                    Entry.Xattrs = new Dictionary<string, byte[]>(Child.Xattrs, StringComparer.Ordinal);
                Result.Add(Entry);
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

        private Node Find(string Path)
        {
            var Key = Normalize(Path);
            return Nodes.TryGetValue(Key, out var Node) ? Node : null;
        }

        private static string Normalize(string Path)
        {
            if (string.IsNullOrEmpty(Path) || (Path == ".") || (Path == "/"))
                return "";
            return Path.Replace('\\', '/').Trim('/');
        }

        private static string Combine(string Parent, string Name) =>
            string.IsNullOrEmpty(Parent) ? Name : Parent + "/" + Name;
    }
}
