using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Read-only QNX EFS (F3S / Flash 3) reader. Scans raw NOR flash images
    /// for EFS partitions (boot record "QSSL_F3S", little- or big-endian),
    /// maps logical units, follows copy-on-write supersede chains, reads
    /// extent chains, directory entries, symlinks and special-mode nodes.
    /// </summary>
    public sealed class QnxEfsReader : IFilesystemReader, IRootFsInfo,
        IDirectoryIdentity, IReadCompleteness
    {
        public const int ExtentHeaderSize = 32;
        public const int BootIndex = 2;
        public const string Signature = "QSSL_F3S";

        private const uint NoNext = 0x02;
        private const uint NoSuper = 0x04;
        private const uint ExtLast = 0x80;
        private const uint ConditionMask = 0x70;
        private const uint CondAlloc = 0x30;
        private const uint CondDelete = 0x10;
        private const uint CondFree = 0x70;
        private const uint TypeMask = 0x300;
        private const uint TypeSys = 0x100;
        private const uint TypeDir = 0x200;
        private const uint TypeFile = 0x300;

        private const ushort ModeMask = 0xF000;
        private const ushort ModeFifo = 0x1000;
        private const ushort ModeChar = 0x2000;
        private const ushort ModeDir = 0x4000;
        private const ushort ModeBlock = 0x6000;
        private const ushort ModeReg = 0x8000;
        private const ushort ModeLink = 0xA000;
        private const ushort ModeSocket = 0xC000;

        private enum NodeKind
        {
            File,
            Directory,
            SymLink,
            Fifo,
            Socket,
            Character,
            Block
        }

        private struct ExtentPtr
        {
            public ushort Logi;
            public ushort Index;
        }

        private sealed class Extent
        {
            public int PhysicalUnit;
            public int Index;
            public uint Status0;
            public uint Status1;
            public uint Status2;
            public long TextOffset;
            public int TextSize;
            public ExtentPtr Next;
            public ExtentPtr Super;
        }

        private sealed class EfsUnit
        {
            public int PhysicalIndex;
            public byte[] Raw;
            public readonly List<Extent> Extents = new List<Extent>();
            public bool IsSpare;
            public int Logi;
        }

        private sealed class PartitionInfo
        {
            public int Base;
            public int Size;
            public int UnitSize;
            public int UnitTotal;
            public int UnitSpare;
            public int BootUnitIndex;
            public int AlignPow2;
            public bool BigEndian;
            public ExtentPtr RootPtr;
        }

        private sealed class Node
        {
            public string Name;
            public string Path;
            public NodeKind Kind;
            public uint User;
            public uint Group;
            public uint Perm;
            public uint FullMode;
            public ulong Size;
            public int LinkCount = 1;
            public DateTime Created = DateTime.MinValue;
            public DateTime Modified = DateTime.MinValue;
            public uint RawMTime;
            public byte[] SymlinkBytes;
            public string SymlinkTarget;
            public string DirectoryIdentity;
            public EfsPartition Partition;
            public ExtentPtr DirFirst;
            public ExtentPtr DataFirst;
            public List<Extent> DataExtents;
            public readonly List<Node> Children = new List<Node>();
        }

        private sealed class LiveDirInfo
        {
            public string Path;
            public ExtentPtr First;
        }

        private sealed class LiveFileInfo
        {
            public string Name;
            public string ParentPath;
            public uint Mode;
            public uint MTime;
            public uint Uid;
            public uint Gid;
            public ExtentPtr First;
        }

        private sealed class RecoveryDirent
        {
            public int UnitIndex;
            public Extent Extent;
            public string Name;
            public uint Mode;
            public uint Uid;
            public uint Gid;
            public uint MTime;
            public ExtentPtr First;
        }

        private sealed class RecoveryItem
        {
            public string Category;
            public string ParentPath;
            public string Name;
            public uint Mode;
            public uint Uid;
            public uint Gid;
            public uint MTime;
            public List<Extent> DataExtents;
            public bool Incomplete;
        }

        private sealed class EfsPartition
        {
            private readonly byte[] Data;
            private readonly PartitionInfo Info;
            private readonly List<EfsUnit> Units = new List<EfsUnit>();
            private readonly Dictionary<int, int> LogiToPhysical = new Dictionary<int, int>();
            private readonly bool RecoverDeleted;
            private readonly HashSet<long> LiveExtents = new HashSet<long>();
            private readonly List<LiveDirInfo> LiveDirs = new List<LiveDirInfo>();
            private readonly Dictionary<string, LiveFileInfo> LiveFiles = new Dictionary<string, LiveFileInfo>(StringComparer.Ordinal);
            public Node Root;
            public string RootName;

            public int Base => Info.Base;
            public int Size => Info.Size;
            public int UnitSize => Info.UnitSize;
            public int UnitTotal => Info.UnitTotal;
            public int UnitSpare => Info.UnitSpare;
            public bool BigEndian => Info.BigEndian;
            public bool Complete { get; private set; } = true;
            public bool RecoveryIncomplete { get; private set; }
            public int RecoveredCount { get; private set; }

            public EfsPartition(byte[] Data, PartitionInfo Info, ref bool CompleteRef, bool RecoverDeleted)
            {
                this.Data = Data;
                this.Info = Info;
                this.RecoverDeleted = RecoverDeleted;
                ParseUnits();
                BuildRoot();
                if (RecoverDeleted)
                    RecoverDeletedEntries();
                if (!Complete)
                    CompleteRef = false;
            }

            private ushort U16(byte[] B, int O) =>
                Info.BigEndian ? (ushort)((B[O] << 8) | B[O + 1]) : (ushort)(B[O] | (B[O + 1] << 8));

            private uint U32(byte[] B, int O) =>
                Info.BigEndian
                    ? (uint)((B[O] << 24) | (B[O + 1] << 16) | (B[O + 2] << 8) | B[O + 3])
                    : (uint)(B[O] | (B[O + 1] << 8) | (B[O + 2] << 16) | (B[O + 3] << 24));

            private ExtentPtr ReadPtr(byte[] B, int O) =>
                new ExtentPtr { Logi = U16(B, O), Index = U16(B, O + 2) };

            private static bool IsValidPtr(ExtentPtr P) => (P.Logi != 0xFFFF) || (P.Index != 0xFFFF);

            private void ParseUnits()
            {
                int Us = Info.UnitSize;
                for (int U = 0; U < Info.UnitTotal; U++)
                {
                    long Off = (long)Info.Base + (long)U * Us;
                    if ((Off < 0) || (Off + Us > Data.Length))
                    {
                        Complete = false;
                        break;
                    }
                    var Raw = new byte[Us];
                    Buffer.BlockCopy(Data, (int)Off, Raw, 0, Us);
                    var Unit = new EfsUnit { PhysicalIndex = U, Raw = Raw };
                    int MaxHeaders = Us / ExtentHeaderSize;
                    for (int I = 0; I < MaxHeaders; I++)
                    {
                        int HOff = Us - ExtentHeaderSize * (I + 1);
                        if (HOff < 0)
                            break;
                        uint S0 = U32(Raw, HOff);
                        uint S1 = U32(Raw, HOff + 4);
                        uint S2 = U32(Raw, HOff + 8);
                        int Hi = Raw[HOff + 19];
                        int Lo = U16(Raw, HOff + 20);
                        int Size = U16(Raw, HOff + 22);
                        long TextOff = ((long)(((uint)Hi << 16) | (uint)Lo)) << Info.AlignPow2;
                        var E = new Extent
                        {
                            PhysicalUnit = U,
                            Index = I,
                            Status0 = S0,
                            Status1 = S1,
                            Status2 = S2,
                            TextOffset = TextOff,
                            TextSize = Size,
                            Next = ReadPtr(Raw, HOff + 24),
                            Super = ReadPtr(Raw, HOff + 28)
                        };
                        Unit.Extents.Add(E);
                        if ((S0 & ExtLast) != 0)
                            break;
                    }
                    Unit.IsSpare = (Unit.Extents.Count == 1) ||
                        ((Unit.Extents.Count == 2) && (Unit.Extents[1].Status1 == 0xFFFFFFFF));
                    Units.Add(Unit);
                }
                if (Units.Count != Info.UnitTotal)
                {
                    Complete = false;
                    return;
                }

                for (int U = 0; U < Units.Count; U++)
                {
                    EfsUnit Unit = Units[U];
                    if (Unit.IsSpare || (Unit.Extents.Count < 2))
                        continue;
                    byte[] T = ExtentText(Unit, Unit.Extents[1]);
                    if ((T == null) || (T.Length < 4))
                    {
                        Complete = false;
                        continue;
                    }
                    Unit.Logi = U16(T, 2);
                    if (Unit.Logi == 0)
                    {
                        Complete = false;
                        continue;
                    }
                    if (!LogiToPhysical.ContainsKey(Unit.Logi))
                        LogiToPhysical[Unit.Logi] = U;
                }
                int LogicalCount = Info.UnitTotal - Info.UnitSpare;
                for (int L = 1; L <= LogicalCount; L++)
                    if (!LogiToPhysical.ContainsKey(L))
                        Complete = false;
            }

            private byte[] ExtentText(EfsUnit Unit, Extent E)
            {
                if ((E.TextOffset < 0) || (E.TextSize < 0))
                    return null;
                long HeaderStart = Info.UnitSize - (long)ExtentHeaderSize * Unit.Extents.Count;
                if ((E.TextOffset + E.TextSize > Unit.Raw.Length) || (E.TextOffset + E.TextSize > HeaderStart))
                    return null;
                var Result = new byte[E.TextSize];
                if (E.TextSize > 0)
                    Buffer.BlockCopy(Unit.Raw, (int)E.TextOffset, Result, 0, E.TextSize);
                return Result;
            }

            public byte[] ReadExtentText(Extent E)
            {
                if ((E == null) || (E.PhysicalUnit < 0) || (E.PhysicalUnit >= Units.Count))
                    return null;
                return ExtentText(Units[E.PhysicalUnit], E);
            }

            private Extent RawExtent(ExtentPtr Ptr)
            {
                if (!IsValidPtr(Ptr))
                    return null;
                int Phys;
                if (!LogiToPhysical.TryGetValue(Ptr.Logi, out Phys))
                    return null;
                EfsUnit Unit = Units[Phys];
                if ((Ptr.Index < 0) || (Ptr.Index >= Unit.Extents.Count))
                    return null;
                return Unit.Extents[Ptr.Index];
            }

            private Extent GetExtent(ExtentPtr Ptr)
            {
                Extent E = RawExtent(Ptr);
                var Seen = new HashSet<long>();
                while (E != null)
                {
                    if ((E.Status0 & NoSuper) != 0)
                        break;
                    if (!IsValidPtr(E.Super))
                        return null;
                    long Key = ((long)E.PhysicalUnit << 32) | (uint)E.Index;
                    if (!Seen.Add(Key))
                        return null;
                    E = RawExtent(E.Super);
                }
                if (E == null)
                    return null;
                if ((E.Status0 & ConditionMask) != CondAlloc)
                    return null;
                return E;
            }

            private static long ExtentKey(Extent E) => ((long)E.PhysicalUnit << 32) | (uint)E.Index;

            private List<Extent> ReadChain(ExtentPtr First)
            {
                var Result = new List<Extent>();
                var Seen = new HashSet<long>();
                Extent E = GetExtent(First);
                while (E != null)
                {
                    long Key = ExtentKey(E);
                    if (!Seen.Add(Key))
                    {
                        Complete = false;
                        break;
                    }
                    Result.Add(E);
                    if ((E.Status0 & NoNext) != 0)
                        break;
                    if (!IsValidPtr(E.Next))
                    {
                        Complete = false;
                        break;
                    }
                    E = GetExtent(E.Next);
                    if (E == null)
                    {
                        Complete = false;
                        break;
                    }
                }
                return Result;
            }

            private bool TryParseDirEntry(byte[] Text, out string Name, out uint Mode, out uint Uid,
                out uint Gid, out uint MTime, out uint CTime, out ExtentPtr First)
            {
                Name = "";
                Mode = Uid = Gid = MTime = CTime = 0;
                First = new ExtentPtr();
                if ((Text == null) || (Text.Length < 8))
                    return false;
                int NameLen = Text[3];
                int StatOff = 8 + ((NameLen + 3) & ~3);
                if (StatOff + 20 > Text.Length)
                    return false;
                int ActualNameLen = 0;
                while ((ActualNameLen < NameLen) && ((8 + ActualNameLen) < Text.Length) &&
                       (Text[8 + ActualNameLen] != 0))
                    ActualNameLen++;
                Name = Encoding.UTF8.GetString(Text, 8, ActualNameLen);
                First = ReadPtr(Text, 4);
                Mode = U16(Text, StatOff + 2);
                Uid = U32(Text, StatOff + 4);
                Gid = U32(Text, StatOff + 8);
                MTime = U32(Text, StatOff + 12);
                CTime = U32(Text, StatOff + 16);
                return true;
            }

            private static NodeKind? KindForMode(uint Mode)
            {
                switch (Mode & ModeMask)
                {
                    case ModeDir: return NodeKind.Directory;
                    case ModeReg: return NodeKind.File;
                    case ModeLink: return NodeKind.SymLink;
                    case ModeFifo: return NodeKind.Fifo;
                    case ModeSocket: return NodeKind.Socket;
                    case ModeChar: return NodeKind.Character;
                    case ModeBlock: return NodeKind.Block;
                    default: return null;
                }
            }

            private byte[] ReadData(List<Extent> Extents, int Limit)
            {
                int Total = 0;
                foreach (Extent E in Extents)
                {
                    Total += E.TextSize;
                    if (Total < 0)
                        return null;
                }
                if (Limit >= 0)
                    Total = Math.Min(Total, Limit);
                var Result = new byte[Total];
                int Pos = 0;
                foreach (Extent E in Extents)
                {
                    if (Pos >= Total)
                        break;
                    byte[] T = ReadExtentText(E);
                    if (T == null)
                    {
                        Complete = false;
                        break;
                    }
                    int Take = Math.Min(T.Length, Total - Pos);
                    Buffer.BlockCopy(T, 0, Result, Pos, Take);
                    Pos += Take;
                }
                return Result;
            }

            private void BuildRoot()
            {
                Extent RootExt = GetExtent(Info.RootPtr);
                if (RootExt == null)
                {
                    Complete = false;
                    return;
                }
                byte[] RootText = ReadExtentText(RootExt);
                string RootName;
                uint Mode, Uid, Gid, MTime, CTime;
                ExtentPtr First;
                if (!TryParseDirEntry(RootText, out RootName, out Mode, out Uid, out Gid, out MTime, out CTime, out First) ||
                    ((Mode & ModeMask) != ModeDir))
                {
                    Complete = false;
                    return;
                }
                RootName = RootName ?? "";
                this.RootName = RootName;
                Root = new Node
                {
                    Name = "/",
                    Path = "",
                    Kind = NodeKind.Directory,
                    User = Uid,
                    Group = Gid,
                    Perm = Mode & 0xFFF,
                    FullMode = Mode,
                    Size = 0,
                    LinkCount = 1,
                    Modified = ToDateTime(MTime),
                    RawMTime = MTime,
                    DirectoryIdentity = "qnxefs:" + ExtentKey(RootExt).ToString(),
                    Partition = this,
                    DirFirst = First
                };
                LiveExtents.Add(ExtentKey(RootExt));
                var Visited = new HashSet<long> { ExtentKey(RootExt) };
                ReadChildren(Root, First, 0, Visited);
            }

            private void ReadChildren(Node Dir, ExtentPtr First, int Depth, HashSet<long> Visited)
            {
                if (Depth > 64)
                {
                    Complete = false;
                    return;
                }
                if (!IsValidPtr(First))
                {
                    // An empty directory can leave its first pointer unset.
                    return;
                }
                Extent E = GetExtent(First);
                var SeenChain = new HashSet<long>();
                var SeenNames = new HashSet<string>(StringComparer.Ordinal);
                while (E != null)
                {
                    long Key = ExtentKey(E);
                    if (!SeenChain.Add(Key))
                    {
                        Complete = false;
                        break;
                    }
                    LiveExtents.Add(Key);
                    byte[] Text = ReadExtentText(E);
                    if (Text == null)
                    {
                        Complete = false;
                        break;
                    }
                    if (Text.Length == 0)
                        break;
                    string Name;
                    uint Mode, Uid, Gid, MTime, CTime;
                    ExtentPtr ChildFirst;
                    if (!TryParseDirEntry(Text, out Name, out Mode, out Uid, out Gid, out MTime, out CTime, out ChildFirst))
                    {
                        Complete = false;
                        break;
                    }
                    if (String.IsNullOrEmpty(Name) || (Name == ".") || (Name == "..") ||
                        (Name.IndexOf('/') >= 0) || (Name.IndexOf('\0') >= 0))
                    {
                        Complete = false;
                    }
                    else if (!SeenNames.Add(Name))
                    {
                        Complete = false;
                    }
                    else
                    {
                        NodeKind? Kind = KindForMode(Mode);
                        if (!Kind.HasValue)
                            Complete = false;
                        else
                        {
                            string Path = (Dir.Path.Length == 0) ? Name : Dir.Path + "/" + Name;
                            var Child = new Node
                            {
                                Name = Name,
                                Path = Path,
                                Kind = Kind.Value,
                                User = Uid,
                                Group = Gid,
                                Perm = Mode & 0xFFF,
                                FullMode = Mode,
                                LinkCount = 1,
                                Modified = ToDateTime(MTime),
                                RawMTime = MTime,
                                DirectoryIdentity = "qnxefs:" + Key.ToString(),
                                Partition = this
                            };
                            if (Kind.Value == NodeKind.Directory)
                            {
                                Child.Size = 0;
                                Child.DirFirst = ChildFirst;
                                Dir.Children.Add(Child);
                                if (!Visited.Add(Key))
                                    Complete = false;
                                else
                                    ReadChildren(Child, ChildFirst, Depth + 1, Visited);
                            }
                            else
                            {
                                Child.DataFirst = ChildFirst;
                                List<Extent> Data = ReadChain(ChildFirst);
                                Child.DataExtents = Data;
                                foreach (Extent D in Data)
                                    LiveExtents.Add(ExtentKey(D));
                                int Size = 0;
                                foreach (Extent D in Data)
                                    Size += D.TextSize;
                                Child.Size = (ulong)Math.Max(0, Size);
                                if (Kind.Value == NodeKind.SymLink)
                                {
                                    Child.SymlinkBytes = ReadData(Data, -1) ?? Array.Empty<byte>();
                                    Child.SymlinkTarget = Encoding.UTF8.GetString(Child.SymlinkBytes);
                                }
                                Dir.Children.Add(Child);
                            }
                        }
                    }
                    if ((E.Status0 & NoNext) != 0)
                        break;
                    if (!IsValidPtr(E.Next))
                    {
                        Complete = false;
                        break;
                    }
                    E = GetExtent(E.Next);
                    if (E == null)
                    {
                        Complete = false;
                        break;
                    }
                }
            }

            private Extent GetRecoveryExtent(ExtentPtr Ptr)
            {
                Extent E = RawExtent(Ptr);
                var Seen = new HashSet<long>();
                while ((E != null) && ((E.Status0 & NoSuper) == 0))
                {
                    if (!Seen.Add(ExtentKey(E)))
                        return null;
                    if (!IsValidPtr(E.Super))
                        return null;
                    E = RawExtent(E.Super);
                }
                return E;
            }

            private string RecoveryFileKey(ExtentPtr First)
            {
                Extent E = GetRecoveryExtent(First);
                if (E != null)
                    return "E" + ExtentKey(E).ToString();
                return "U" + (((long)First.Logi << 32) | First.Index).ToString();
            }

            private HashSet<long> Reach(ExtentPtr First, uint Type)
            {
                var Result = new HashSet<long>();
                var Stack = new Stack<ExtentPtr>();
                Stack.Push(First);
                while (Stack.Count > 0)
                {
                    Extent E = RawExtent(Stack.Pop());
                    if (E == null)
                        continue;
                    long Key = ExtentKey(E);
                    if (Result.Contains(Key))
                        continue;
                    if ((E.Status0 & TypeMask) != Type)
                        continue;
                    Result.Add(Key);
                    if ((E.Status0 & NoNext) == 0)
                        Stack.Push(E.Next);
                    if ((E.Status0 & NoSuper) == 0)
                        Stack.Push(E.Super);
                }
                return Result;
            }

            private bool TryParseRecoveryDirent(int UnitIndex, Extent E, out RecoveryDirent Result)
            {
                Result = null;
                byte[] Text = ExtentText(Units[UnitIndex], E);
                if (Text == null)
                    return false;
                if (!TryParseDirEntry(Text, out string Name, out uint Mode, out uint Uid, out uint Gid,
                    out uint MTime, out uint CTime, out ExtentPtr First))
                    return false;
                if ((Mode & ModeMask) != ModeReg)
                    return false;
                Result = new RecoveryDirent
                {
                    UnitIndex = UnitIndex,
                    Extent = E,
                    Name = Name ?? "",
                    Mode = Mode,
                    Uid = Uid,
                    Gid = Gid,
                    MTime = MTime,
                    First = First
                };
                return true;
            }

            private void CollectLiveRecoveryInfo(Node Dir, string RelPath)
            {
                if ((Dir == null) || (Dir.Kind != NodeKind.Directory))
                    return;
                LiveDirs.Add(new LiveDirInfo { Path = RelPath, First = Dir.DirFirst });
                foreach (Node Child in Dir.Children)
                {
                    string ChildRel = (RelPath.Length == 0) ? Child.Name : RelPath + "/" + Child.Name;
                    if (Child.Kind == NodeKind.Directory)
                    {
                        CollectLiveRecoveryInfo(Child, ChildRel);
                    }
                    else if (Child.Kind == NodeKind.File)
                    {
                        if ((Child.DataExtents != null) && (Child.DataExtents.Count > 0))
                        {
                            string Key = "E" + ExtentKey(Child.DataExtents[0]).ToString();
                            LiveFiles[Key] = new LiveFileInfo
                            {
                                Name = Child.Name,
                                ParentPath = RelPath,
                                Mode = Child.FullMode,
                                MTime = Child.RawMTime,
                                Uid = Child.User,
                                Gid = Child.Group,
                                First = Child.DataFirst
                            };
                        }
                    }
                }
            }

            private List<Extent> ChainFromRecovery(ExtentPtr First, out string Why)
            {
                var Result = new List<Extent>();
                var Seen = new HashSet<long>();
                Extent E = GetRecoveryExtent(First);
                while (true)
                {
                    if (E == null)
                    {
                        Why = "unresolved extent pointer";
                        return Result;
                    }
                    long Key = ExtentKey(E);
                    if (!Seen.Add(Key))
                    {
                        Why = "extent chain loop";
                        return Result;
                    }
                    Result.Add(E);
                    if ((E.Status0 & NoNext) != 0)
                    {
                        Why = null;
                        return Result;
                    }
                    if (!IsValidPtr(E.Next))
                    {
                        Why = "chain ends without NO_NEXT";
                        return Result;
                    }
                    E = GetRecoveryExtent(E.Next);
                }
            }

            private void NamedRecoveryInfo(string Key, Dictionary<string, List<RecoveryDirent>> Dirents,
                Dictionary<long, string> ParentOf, out string Name, out string ParentPath,
                out uint Mode, out uint Uid, out uint Gid, out uint MTime, out ExtentPtr First)
            {
                if (LiveFiles.TryGetValue(Key, out LiveFileInfo LF))
                {
                    Name = LF.Name;
                    ParentPath = LF.ParentPath ?? "";
                    Mode = LF.Mode;
                    Uid = LF.Uid;
                    Gid = LF.Gid;
                    MTime = LF.MTime;
                    First = LF.First;
                    return;
                }

                RecoveryDirent Best = null;
                if (Dirents.TryGetValue(Key, out List<RecoveryDirent> List))
                {
                    foreach (RecoveryDirent R in List)
                    {
                        if (Best == null)
                        {
                            Best = R;
                            continue;
                        }
                        bool RNoSuper = (R.Extent.Status0 & NoSuper) != 0;
                        bool BNoSuper = (Best.Extent.Status0 & NoSuper) != 0;
                        if (RNoSuper != BNoSuper)
                        {
                            if (RNoSuper) Best = R;
                            continue;
                        }
                        if (R.MTime != Best.MTime)
                        {
                            if (R.MTime > Best.MTime) Best = R;
                            continue;
                        }
                        if (R.Extent.PhysicalUnit != Best.Extent.PhysicalUnit)
                        {
                            if (R.Extent.PhysicalUnit > Best.Extent.PhysicalUnit) Best = R;
                            continue;
                        }
                        if (R.Extent.Index > Best.Extent.Index)
                            Best = R;
                    }
                }
                if (Best == null)
                {
                    Name = "";
                    ParentPath = "";
                    Mode = ModeReg | 0x1A4;
                    Uid = Gid = MTime = 0;
                    First = new ExtentPtr { Logi = 0xFFFF, Index = 0xFFFF };
                    return;
                }
                Name = Best.Name;
                ParentPath = "";
                if (ParentOf.TryGetValue(ExtentKey(Best.Extent), out string Parent))
                    ParentPath = Parent ?? "";
                Mode = Best.Mode;
                Uid = Best.Uid;
                Gid = Best.Gid;
                MTime = Best.MTime;
                First = Best.First;
            }

            private static string RecoveryOwnerValue(Dictionary<long, string> Owner, long Key) =>
                Owner.TryGetValue(Key, out string Value) ? Value : null;

            private static string SanitizeRecoveryName(string Name)
            {
                if (String.IsNullOrEmpty(Name))
                    return "unnamed";
                Name = Name.Replace('/', '_').Replace('\0', '_');
                if ((Name == ".") || (Name == ".."))
                    Name = "_" + Name;
                return Name;
            }

            private Node EnsureRecoveryDir(Node Parent, string Name)
            {
                foreach (Node Child in Parent.Children)
                    if ((Child.Kind == NodeKind.Directory) && (Child.Name == Name))
                        return Child;
                string Path = (Parent.Path.Length == 0) ? Name : Parent.Path + "/" + Name;
                var Dir = new Node
                {
                    Name = Name,
                    Path = Path,
                    Kind = NodeKind.Directory,
                    User = 0,
                    Group = 0,
                    Perm = 0x1ED,
                    FullMode = ModeDir | 0x1ED,
                    Size = 0,
                    LinkCount = 1,
                    DirectoryIdentity = "qnxefs:" + Path,
                    Partition = this
                };
                Parent.Children.Add(Dir);
                return Dir;
            }

            private static string UniqueRecoveryName(Node Dir, string Name)
            {
                bool Exists(string Candidate)
                {
                    foreach (Node Child in Dir.Children)
                        if (Child.Name == Candidate)
                            return true;
                    return false;
                }
                if (!Exists(Name))
                    return Name;
                for (int I = 2; I < 10000; I++)
                {
                    string Candidate = Name + "~" + I.ToString();
                    if (!Exists(Candidate))
                        return Candidate;
                }
                return Name;
            }

            private void RecoverDeletedEntries()
            {
                if (Root == null)
                    return;
                CollectLiveRecoveryInfo(Root, "");
                var Old = new Dictionary<long, Extent>();
                var Dirents = new Dictionary<string, List<RecoveryDirent>>(StringComparer.Ordinal);

                for (int U = 0; U < Units.Count; U++)
                {
                    EfsUnit Unit = Units[U];
                    foreach (Extent E in Unit.Extents)
                    {
                        uint Cond = E.Status0 & ConditionMask;
                        if ((Cond != CondAlloc) && (Cond != CondDelete))
                            continue;
                        long Pos = ExtentKey(E);
                        if (LiveExtents.Contains(Pos))
                            continue;
                        uint Type = E.Status0 & TypeMask;
                        if (Type == TypeFile)
                        {
                            if ((E.TextSize > 0) && (ExtentText(Unit, E) != null))
                                Old[Pos] = E;
                        }
                        else if (Type == TypeDir)
                        {
                            if (!TryParseRecoveryDirent(U, E, out RecoveryDirent D) ||
                                String.IsNullOrEmpty(D.Name))
                                continue;
                            string Key = RecoveryFileKey(D.First);
                            if (!Dirents.TryGetValue(Key, out List<RecoveryDirent> List))
                            {
                                List = new List<RecoveryDirent>();
                                Dirents[Key] = List;
                            }
                            List.Add(D);
                        }
                    }
                }

                var ParentOf = new Dictionary<long, string>();
                foreach (LiveDirInfo Dir in LiveDirs)
                    foreach (long Key in Reach(Dir.First, TypeDir))
                        if (!ParentOf.ContainsKey(Key))
                            ParentOf[Key] = Dir.Path;

                var Items = new List<RecoveryItem>();
                var Claimed = new HashSet<long>();

                var DeletedKeys = new List<string>();
                foreach (string Key in Dirents.Keys)
                    if (!LiveFiles.ContainsKey(Key))
                        DeletedKeys.Add(Key);
                DeletedKeys.Sort(StringComparer.Ordinal);

                foreach (string Key in DeletedKeys)
                {
                    NamedRecoveryInfo(Key, Dirents, ParentOf, out string Name, out string ParentPath,
                        out uint Mode, out uint Uid, out uint Gid, out uint MTime, out ExtentPtr First);
                    List<Extent> Chain = ChainFromRecovery(First, out string Why);
                    if (Why == null)
                    {
                        foreach (Extent X in Chain)
                        {
                            long Pos = ExtentKey(X);
                            if ((X.Status0 & ConditionMask) == CondFree)
                            {
                                Why = "extent chain runs into free space";
                                break;
                            }
                            if (LiveExtents.Contains(Pos))
                            {
                                Why = "extent chain is reused by a live file";
                                break;
                            }
                            if ((X.Status0 & TypeMask) != TypeFile)
                            {
                                Why = "extent chain is not file data";
                                break;
                            }
                            if (!Old.ContainsKey(Pos) && (X.TextSize > 0))
                            {
                                Why = "extent chain has no recoverable text";
                                break;
                            }
                            if (Claimed.Contains(Pos))
                            {
                                Why = "extent chain overlaps another deleted file";
                                break;
                            }
                        }
                    }

                    if (Why != null)
                    {
                        Items.Add(new RecoveryItem
                        {
                            Category = "unrecoverable",
                            ParentPath = ParentPath ?? "",
                            Name = Name,
                            Mode = Mode,
                            Uid = Uid,
                            Gid = Gid,
                            MTime = MTime,
                            DataExtents = new List<Extent>(),
                            Incomplete = true
                        });
                        RecoveryIncomplete = true;
                    }
                    else
                    {
                        var DataChain = new List<Extent>();
                        foreach (Extent X in Chain)
                        {
                            if (X.TextSize > 0)
                            {
                                DataChain.Add(X);
                                Claimed.Add(ExtentKey(X));
                            }
                        }
                        Items.Add(new RecoveryItem
                        {
                            Category = "deleted",
                            ParentPath = ParentPath ?? "",
                            Name = Name,
                            Mode = Mode,
                            Uid = Uid,
                            Gid = Gid,
                            MTime = MTime,
                            DataExtents = DataChain,
                            Incomplete = false
                        });
                    }
                }

                // Attribute leftover deleted/superseded file extents to the file
                // (live or deleted) whose directory entry chain still reaches them.
                var Owner = new Dictionary<long, string>();
                var AllKeys = new HashSet<string>(Dirents.Keys, StringComparer.Ordinal);
                foreach (string Key in LiveFiles.Keys)
                    AllKeys.Add(Key);
                foreach (string Key in AllKeys)
                {
                    var Firsts = new Dictionary<long, ExtentPtr>();
                    if (Dirents.TryGetValue(Key, out List<RecoveryDirent> Recs))
                        foreach (RecoveryDirent R in Recs)
                            Firsts[((long)R.First.Logi << 32) | R.First.Index] = R.First;
                    if (LiveFiles.TryGetValue(Key, out LiveFileInfo LF))
                        Firsts[((long)LF.First.Logi << 32) | LF.First.Index] = LF.First;

                    foreach (ExtentPtr First in Firsts.Values)
                    {
                        foreach (long Pos in Reach(First, TypeFile))
                        {
                            if (!Old.ContainsKey(Pos) || Claimed.Contains(Pos))
                                continue;
                            if (!Owner.TryGetValue(Pos, out string Prev))
                                Owner[Pos] = Key;
                            else if (Prev != Key)
                                Owner[Pos] = null;
                        }
                    }
                }

                var Left = new Dictionary<long, Extent>();
                foreach (var Pair in Old)
                    if (!Claimed.Contains(Pair.Key))
                        Left[Pair.Key] = Pair.Value;

                var Follows = new Dictionary<long, long>();
                foreach (var Pair in Left)
                {
                    Extent X = Pair.Value;
                    if ((X.Status0 & NoNext) != 0)
                        continue;
                    Extent Next = RawExtent(X.Next);
                    if (Next == null)
                        continue;
                    long NextPos = ExtentKey(Next);
                    if ((NextPos != Pair.Key) && Left.ContainsKey(NextPos) &&
                        (RecoveryOwnerValue(Owner, NextPos) == RecoveryOwnerValue(Owner, Pair.Key)))
                        Follows[Pair.Key] = NextPos;
                }

                var Heads = new SortedSet<long>(Left.Keys);
                foreach (long V in Follows.Values)
                    Heads.Remove(V);
                var Starts = new List<long>(Heads);
                var SortedLeft = new List<long>(Left.Keys);
                SortedLeft.Sort();
                Starts.AddRange(SortedLeft);

                var Done = new HashSet<long>();
                foreach (long Start in Starts)
                {
                    if (!Left.ContainsKey(Start) || Done.Contains(Start))
                        continue;
                    var Run = new List<Extent>();
                    long? Cur = Start;
                    while (Cur.HasValue && !Done.Contains(Cur.Value) && Left.ContainsKey(Cur.Value))
                    {
                        Done.Add(Cur.Value);
                        Run.Add(Left[Cur.Value]);
                        Cur = Follows.TryGetValue(Cur.Value, out long Next) ? Next : (long?)null;
                    }
                    if (Run.Count == 0)
                        continue;

                    string OwnerKey = RecoveryOwnerValue(Owner, Start);
                    if ((OwnerKey != null) && (LiveFiles.ContainsKey(OwnerKey) || Dirents.ContainsKey(OwnerKey)))
                    {
                        NamedRecoveryInfo(OwnerKey, Dirents, ParentOf, out string Name, out string ParentPath,
                            out uint Mode, out uint Uid, out uint Gid, out uint MTime, out _);
                        Items.Add(new RecoveryItem
                        {
                            Category = "old",
                            ParentPath = ParentPath ?? "",
                            Name = Name,
                            Mode = Mode,
                            Uid = Uid,
                            Gid = Gid,
                            MTime = MTime,
                            DataExtents = Run,
                            Incomplete = false
                        });
                    }
                    else
                    {
                        Items.Add(new RecoveryItem
                        {
                            Category = "unnamed",
                            ParentPath = "",
                            Name = "",
                            Mode = ModeReg | 0x1A4,
                            Uid = 0,
                            Gid = 0,
                            MTime = 0,
                            DataExtents = Run,
                            Incomplete = false
                        });
                    }
                }

                if (Items.Count == 0)
                    return;

                var LostFound = new Node
                {
                    Name = "lost+found",
                    Path = "lost+found",
                    Kind = NodeKind.Directory,
                    User = 0,
                    Group = 0,
                    Perm = 0x1ED,
                    FullMode = ModeDir | 0x1ED,
                    Size = 0,
                    LinkCount = 1,
                    DirectoryIdentity = "qnxefs:lost+found",
                    Partition = this
                };
                Root.Children.Add(LostFound);

                foreach (RecoveryItem Item in Items)
                {
                    Node Dir = EnsureRecoveryDir(LostFound, Item.Category);
                    string ParentPath = Item.ParentPath ?? "";
                    if (ParentPath.Length > 0)
                    {
                        foreach (string Part in ParentPath.Split('/'))
                        {
                            if (Part.Length == 0)
                                continue;
                            Dir = EnsureRecoveryDir(Dir, SanitizeRecoveryName(Part));
                        }
                    }

                    string Name = Item.Name;
                    if (Item.Category == "unnamed")
                    {
                        Extent First = Item.DataExtents[0];
                        Name = "unit" + First.PhysicalUnit.ToString() + "_extent" + First.Index.ToString();
                    }
                    Name = SanitizeRecoveryName(Name);
                    Name = UniqueRecoveryName(Dir, Name);

                    long Size = 0;
                    if (Item.DataExtents != null)
                        foreach (Extent X in Item.DataExtents)
                            Size += Math.Max(0, X.TextSize);

                    var Child = new Node
                    {
                        Name = Name,
                        Path = Dir.Path + "/" + Name,
                        Kind = NodeKind.File,
                        User = Item.Uid,
                        Group = Item.Gid,
                        Perm = Item.Mode & 0xFFF,
                        FullMode = Item.Mode,
                        Size = (ulong)Math.Max(0, Size),
                        LinkCount = 1,
                        Modified = ToDateTime(Item.MTime),
                        RawMTime = Item.MTime,
                        DataExtents = Item.DataExtents ?? new List<Extent>(),
                        Partition = this
                    };
                    Dir.Children.Add(Child);
                }

                RecoveredCount = Items.Count;
            }

            public byte[] ReadNodeContent(Node Node)
            {
                if ((Node == null) || (Node.DataExtents == null))
                    return null;
                return ReadData(Node.DataExtents, -1);
            }
        }

        private readonly byte[] Data;
        private readonly List<EfsPartition> Partitions = new List<EfsPartition>();
        private readonly Node Root;
        private readonly Dictionary<string, Node> Nodes = new Dictionary<string, Node>(StringComparer.Ordinal);
        private bool Complete = true;

        private uint RootUser;
        private uint RootGroup;
        private uint RootPerm;

        public long VolumeBytes { get; private set; }
        public int PartitionCount => Partitions.Count;
        public int UnitSize => Partitions.Count > 0 ? Partitions[0].UnitSize : 0;
        public bool BigEndian => Partitions.Count > 0 && Partitions[0].BigEndian;
        public bool RecoverDeleted { get; }
        public bool RecoveryIncomplete { get; private set; }
        public int RecoveredFileCount { get; private set; }
        public bool IsComplete => Complete;

        public QnxEfsReader(byte[] Data, string SourceName = null, bool RecoverDeleted = false)
        {
            this.Data = Data ?? throw new ArgumentNullException(nameof(Data));
            this.RecoverDeleted = RecoverDeleted;
            var Infos = FindPartitions(this.Data);
            if (Infos.Count == 0)
                throw new InvalidOperationException("Not a QNX EFS (F3S) image");
            foreach (PartitionInfo Info in Infos)
            {
                var Part = new EfsPartition(this.Data, Info, ref Complete, RecoverDeleted);
                if (Part.Root != null)
                {
                    Partitions.Add(Part);
                    if (Part.RecoveryIncomplete)
                        RecoveryIncomplete = true;
                    RecoveredFileCount += Part.RecoveredCount;
                }
            }
            if (Partitions.Count == 0)
                throw new InvalidOperationException("QNX EFS root directory is invalid");

            if (Partitions.Count == 1)
            {
                Root = Partitions[0].Root;
                RootUser = Root.User;
                RootGroup = Root.Group;
                RootPerm = Root.Perm;
                RegisterTree(Root, "");
                VolumeBytes = Partitions[0].Size;
            }
            else
            {
                Root = new Node
                {
                    Name = "/",
                    Path = "",
                    Kind = NodeKind.Directory,
                    User = 0,
                    Group = 0,
                    Perm = 0x1ED,
                    FullMode = ModeDir | 0x1ED,
                    Size = 0,
                    LinkCount = 1,
                    DirectoryIdentity = "qnxefs:root"
                };
                RootUser = 0;
                RootGroup = 0;
                RootPerm = 0x1ED;
                Nodes[""] = Root;
                for (int I = 0; I < Partitions.Count; I++)
                {
                    EfsPartition Part = Partitions[I];
                    string Prefix = "partition" + (I + 1).ToString();
                    Part.Root.Name = Prefix;
                    Part.Root.Path = Prefix;
                    Part.Root.DirectoryIdentity = "qnxefs:partition" + (I + 1).ToString();
                    Root.Children.Add(Part.Root);
                    RegisterTree(Part.Root, Prefix);
                }
                SortChildren(Root);
                VolumeBytes = Data.Length;
            }
        }

        public static bool IsQnxEfs(byte[] Data, string SourceName = null)
        {
            if ((Data == null) || (Data.Length < 512))
                return false;
            try
            {
                var Infos = FindPartitions(Data);
                if (Infos.Count == 0)
                    return false;
                new QnxEfsReader(Data, SourceName);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static ushort U16(byte[] B, int O, bool Be) =>
            Be ? (ushort)((B[O] << 8) | B[O + 1]) : (ushort)(B[O] | (B[O + 1] << 8));

        private static uint U32(byte[] B, int O, bool Be) =>
            Be ? (uint)((B[O] << 24) | (B[O + 1] << 16) | (B[O + 2] << 8) | B[O + 3])
               : (uint)(B[O] | (B[O + 1] << 8) | (B[O + 2] << 16) | (B[O + 3] << 24));

        private static ExtentPtr Ptr(byte[] B, int O, bool Be) =>
            new ExtentPtr { Logi = U16(B, O, Be), Index = U16(B, O + 2, Be) };

        private static bool TryGetUnitInfo(byte[] Data, long Offset, out bool BigEndian, out int Pow2)
        {
            BigEndian = false;
            Pow2 = 0;
            if ((Offset < 0) || (Offset + 16 > Data.Length))
                return false;
            var B = new byte[16];
            Buffer.BlockCopy(Data, (int)Offset, B, 0, 16);
            if ((B[3] != 0xFF) || (B[6] != 0xFF) || (B[7] != 0xFF))
                return false;
            bool OkLe = U16(B, 0, false) == 0x10;
            bool OkBe = U16(B, 0, true) == 0x10;
            if (OkLe && !OkBe && (B[2] == (byte)'L'))
            {
                BigEndian = false;
                Pow2 = U16(B, 4, false);
                return (Pow2 >= 9) && (Pow2 <= 30);
            }
            if (OkBe && !OkLe && (B[2] == (byte)'B'))
            {
                BigEndian = true;
                Pow2 = U16(B, 4, true);
                return (Pow2 >= 9) && (Pow2 <= 30);
            }
            return false;
        }

        private static bool TryPartitionFromSignature(byte[] Data, long SigOffset, out PartitionInfo Info)
        {
            Info = null;
            if (SigOffset < 4)
                return false;
            long BootOffset = SigOffset - 4;
            if (BootOffset + 24 > Data.Length)
                return false;
            var Boot = new byte[24];
            Buffer.BlockCopy(Data, (int)BootOffset, Boot, 0, 24);
            if (Encoding.ASCII.GetString(Boot, 4, 8) != Signature)
                return false;
            bool Be;
            if (U16(Boot, 0, false) == 0x18)
                Be = false;
            else if (U16(Boot, 0, true) == 0x18)
                Be = true;
            else
                return false;
            if ((Boot[2] != 3) || (Boot[3] != 0))
                return false;
            int UnitIndex = U16(Boot, 12, Be);
            int UnitTotal = U16(Boot, 14, Be);
            int UnitSpare = U16(Boot, 16, Be);
            int AlignPow2 = U16(Boot, 18, Be);
            ExtentPtr Root = Ptr(Boot, 20, Be);
            if ((UnitTotal < 1) || (UnitIndex >= UnitTotal) || (UnitSpare >= UnitTotal) ||
                (AlignPow2 > 30) || (Root.Logi < 1))
                return false;

            int FoundUnitSize = 0;
            long FoundUnitStart = 0;
            var TriedStarts = new HashSet<long>();
            for (int Pow2 = 9; Pow2 <= 30; Pow2++)
            {
                long UnitSize = 1L << Pow2;
                if (UnitSize > Int32.MaxValue)
                    break;
                long UnitStart = SigOffset & ~(UnitSize - 1);
                if (!TriedStarts.Add(UnitStart))
                    continue;
                if ((BootOffset < UnitStart) || (BootOffset >= UnitStart + UnitSize))
                    continue;
                if ((UnitStart < 0) || (UnitStart + UnitSize > Data.Length))
                    continue;
                bool UiBe;
                int UiPow2;
                if (!TryGetUnitInfo(Data, UnitStart, out UiBe, out UiPow2) || (UiBe != Be))
                    continue;
                long ActualUnitSize = 1L << UiPow2;
                if (ActualUnitSize > Int32.MaxValue)
                    continue;
                long ActualUnitStart = SigOffset & ~(ActualUnitSize - 1);
                if (ActualUnitStart != UnitStart)
                    continue;
                if ((BootOffset < ActualUnitStart) || (BootOffset >= ActualUnitStart + ActualUnitSize))
                    continue;
                if ((ActualUnitStart < 0) || (ActualUnitStart + ActualUnitSize > Data.Length))
                    continue;
                long HeaderOff = ActualUnitStart + ActualUnitSize - ExtentHeaderSize * (BootIndex + 1);
                if ((HeaderOff < 0) || (HeaderOff + ExtentHeaderSize > Data.Length))
                    continue;
                var H = new byte[ExtentHeaderSize];
                Buffer.BlockCopy(Data, (int)HeaderOff, H, 0, ExtentHeaderSize);
                long Toff = ((long)(((uint)H[19] << 16) | U16(H, 20, Be))) << AlignPow2;
                if (Toff != BootOffset - ActualUnitStart)
                    continue;
                FoundUnitSize = (int)ActualUnitSize;
                FoundUnitStart = ActualUnitStart;
                break;
            }
            if (FoundUnitSize == 0)
                return false;
            long Base = FoundUnitStart - (long)UnitIndex * FoundUnitSize;
            long Size = (long)UnitTotal * FoundUnitSize;
            if ((Base < 0) || (Base + Size > Data.Length))
                return false;
            Info = new PartitionInfo
            {
                Base = (int)Base,
                Size = (int)Size,
                UnitSize = FoundUnitSize,
                UnitTotal = UnitTotal,
                UnitSpare = UnitSpare,
                BootUnitIndex = UnitIndex,
                AlignPow2 = AlignPow2,
                BigEndian = Be,
                RootPtr = Root
            };
            return true;
        }

        private static List<PartitionInfo> FindPartitions(byte[] Data)
        {
            var ByBase = new Dictionary<int, PartitionInfo>();
            byte[] Needle = Encoding.ASCII.GetBytes(Signature);
            int Pos = 0;
            while (Pos <= Data.Length - Needle.Length)
            {
                int Hit = Data.AsSpan(Pos).IndexOf(Needle);
                if (Hit < 0)
                    break;
                long Sig = Pos + Hit;
                PartitionInfo Info;
                if (TryPartitionFromSignature(Data, Sig, out Info))
                    ByBase[Info.Base] = Info;
                Pos = Pos + Hit + 1;
            }
            var Sorted = new List<PartitionInfo>(ByBase.Values);
            Sorted.Sort((A, B) => A.Base.CompareTo(B.Base));
            var Result = new List<PartitionInfo>();
            long End = 0;
            foreach (PartitionInfo P in Sorted)
            {
                if (P.Base >= End)
                {
                    Result.Add(P);
                    End = (long)P.Base + P.Size;
                }
            }
            return Result;
        }

        private void RegisterTree(Node Node, string Prefix)
        {
            if (Node.Path.Length > 0 || Prefix.Length > 0)
            {
                string P = Prefix.Length == 0 ? Node.Path : Prefix;
                Node.Path = P;
                if (Nodes.ContainsKey(P))
                    Complete = false;
                else
                    Nodes[P] = Node;
            }
            else
            {
                Nodes[""] = Node;
            }
            foreach (Node Child in Node.Children)
            {
                string ChildName = Child.Name;
                string ChildPrefix = Prefix.Length == 0 ? ChildName : Prefix + "/" + ChildName;
                Child.Path = ChildPrefix;
                if (Nodes.ContainsKey(ChildPrefix))
                    Complete = false;
                else
                    Nodes[ChildPrefix] = Child;
                RegisterSubtree(Child, ChildPrefix);
            }
        }

        private void RegisterSubtree(Node Node, string Prefix)
        {
            foreach (Node Child in Node.Children)
            {
                string Path = Prefix + "/" + Child.Name;
                Child.Path = Path;
                if (Nodes.ContainsKey(Path))
                    Complete = false;
                else
                    Nodes[Path] = Child;
                RegisterSubtree(Child, Path);
            }
        }

        private static void SortChildren(Node Dir)
        {
            Dir.Children.Sort((A, B) => String.CompareOrdinal(A.Name, B.Name));
            foreach (Node Child in Dir.Children)
                if (Child.Kind == NodeKind.Directory)
                    SortChildren(Child);
        }

        private static DateTime ToDateTime(uint UnixSeconds)
        {
            if (UnixSeconds == 0)
                return DateTime.MinValue;
            try
            {
                return DateTimeOffset.FromUnixTimeSeconds(UnixSeconds).UtcDateTime;
            }
            catch
            {
                return DateTime.MinValue;
            }
        }

        private static string NormalizePath(string Path)
        {
            if (String.IsNullOrEmpty(Path) || (Path == "/"))
                return "";
            var Parts = new List<string>();
            foreach (string Part in Path.Split('/'))
            {
                if ((Part.Length == 0) || (Part == "."))
                    continue;
                if (Part == "..")
                    return null;
                Parts.Add(Part);
            }
            return String.Join("/", Parts);
        }

        private Node Resolve(string Path)
        {
            string Normalized = NormalizePath(Path);
            if (Normalized == null)
                return null;
            Nodes.TryGetValue(Normalized, out Node Node);
            return Node;
        }

        public FilesystemEntry[] ReadDir(string Path)
        {
            Node Dir = Resolve(Path);
            if ((Dir == null) || (Dir.Kind != NodeKind.Directory))
                return Array.Empty<FilesystemEntry>();
            var Result = new List<FilesystemEntry>(Dir.Children.Count);
            foreach (Node Child in Dir.Children)
            {
                FilesystemItemType Type;
                switch (Child.Kind)
                {
                    case NodeKind.Directory: Type = FilesystemItemType.Directory; break;
                    case NodeKind.SymLink: Type = FilesystemItemType.SymLink; break;
                    case NodeKind.Fifo: Type = FilesystemItemType.Fifo; break;
                    case NodeKind.Socket: Type = FilesystemItemType.Socket; break;
                    case NodeKind.Character: Type = FilesystemItemType.Character; break;
                    case NodeKind.Block: Type = FilesystemItemType.Block; break;
                    default: Type = FilesystemItemType.File; break;
                }
                uint Size = (Child.Kind == NodeKind.Directory) ? 0u : (uint)Math.Min(Child.Size, UInt32.MaxValue);
                var Entry = new FilesystemEntry(Type, Child.Path, Child.User, Child.Group, Child.Perm, Size)
                {
                    Created = Child.Created,
                    Modified = Child.Modified,
                    LinkCount = 1
                };
                Result.Add(Entry);
            }
            return Result.ToArray();
        }

        public byte[] Read(string Path)
        {
            Node Node = Resolve(Path);
            if ((Node == null) || (Node.Kind == NodeKind.Directory))
                return null;
            if (Node.Kind == NodeKind.SymLink)
                return Node.SymlinkBytes;
            if (Node.Kind != NodeKind.File)
                return null;
            return Node.Partition?.ReadNodeContent(Node);
        }

        public string ReadLink(string Path)
        {
            Node Node = Resolve(Path);
            if ((Node == null) || (Node.Kind != NodeKind.SymLink))
                return null;
            return Node.SymlinkTarget;
        }

        public DeviceInfo ReadDevice(string Path) => null;

        public bool TryGetRootFsItem(out uint User, out uint Group, out uint Mode)
        {
            User = RootUser;
            Group = RootGroup;
            Mode = RootPerm;
            return true;
        }

        public string GetDirectoryIdentity(string Path)
        {
            Node Node = Resolve(Path);
            if ((Node == null) || (Node.Kind != NodeKind.Directory))
                return null;
            return Node.DirectoryIdentity ?? ("qnxefs:" + Node.Path);
        }
    }
}
