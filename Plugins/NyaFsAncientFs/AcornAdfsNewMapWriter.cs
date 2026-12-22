using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Items;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Elements.Fs.Writer;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Builds a fresh RISC OS ADFS FileCore new-map (E+/big map) image with
    /// long-filename big directories ("SBPr"/"oven"), zoned allocation map
    /// with zone/cross checks, boot block at 0xC00 and indirect disc addresses.
    /// </summary>
    public sealed class AcornAdfsNewMapWriter : Writer
    {
        private sealed class Fragment
        {
            public int Zone;
            public int Start;
            public int Length;
            public uint Id;
        }

        private sealed class WNode
        {
            public string Name = "";
            public byte[] NameBytes = Array.Empty<byte>();
            public bool IsDir;
            public uint Load;
            public uint Exec;
            public byte Attributes;
            public byte[] Content = Array.Empty<byte>();
            public readonly List<WNode> Children = new List<WNode>();
            public uint IndDiscAddr;
            public uint DirSize;
            public byte[] Data = Array.Empty<byte>();
            public readonly List<Fragment> Fragments = new List<Fragment>();
            public uint EntryLength => IsDir ? DirSize : (uint)Content.LongLength;
        }

        private sealed class Layout
        {
            public int TotalBytes;
            public int SecSize;
            public int Log2SecSize;
            public int Log2Bpmb;
            public int Bpmb;
            public int NZones;
            public int ZoneSpare;
            public int Bpzm;
            public int IdLen;
            public int IdPz;
            public int MapZone;
            public long MapAddress;
            public int MapSize;
            public int MapBits;
            public int LastZone;
            public int LastLocalEnd;
            public int RootFragId;
            public int RootSpan;
            public int Zone0Prefix;
            public int ZoneBits(int Z) =>
                (Z == 0) ? (Bpzm - AcornAdfsNewMapFormat.Zone0HeaderBits) : Bpzm;
            public int ZoneStartBit(int Z) =>
                (Z == 0) ? 0 : (Z * Bpzm - AcornAdfsNewMapFormat.Zone0HeaderBits);
        }

        private sealed class Plan
        {
            public Layout L;
            public WNode Root;
            public readonly List<WNode> AllNodes = new List<WNode>();
            public readonly List<Fragment>[] Frags;
            public readonly int[] Prefix;
            public readonly int[] Limit;
            public AdfsNewMapRecord Record;
            public int[] FreeStart;
            public Plan(Layout L)
            {
                this.L = L;
                Frags = new List<Fragment>[L.NZones];
                Prefix = new int[L.NZones];
                Limit = new int[L.NZones];
                FreeStart = new int[L.NZones];
                for (int I = 0; I < L.NZones; I++)
                {
                    Frags[I] = new List<Fragment>();
                    FreeStart[I] = -1;
                }
            }
        }

        private byte[] FsData;

        public override bool HasRawStreamData => FsData != null;
        public override byte[] RawStream => FsData;

        private static bool TryParseLong(string V, out long R) =>
            Int64.TryParse((V ?? "").Trim(), NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out R);

        private static uint ReadLe32(Dictionary<string, byte[]> X, string Key)
        {
            if ((X == null) || !X.TryGetValue(Key, out byte[] V) ||
                (V == null) || (V.Length < 4))
                return 0;
            return (uint)(V[0] | (V[1] << 8) | (V[2] << 16) | (V[3] << 24));
        }

        private static bool TryBuildTree(Dir Source, WNode Parent, int Depth,
            Plan P, out string Error)
        {
            Error = null;
            if (Depth > AcornAdfsNewMapFormat.MaxDepth)
            {
                Error = "tree too deep";
                return false;
            }
            var Seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var Nodes = new List<WNode>();
            foreach (var Item in Source.Items)
            {
                if (Item == null)
                {
                    Error = "null item";
                    return false;
                }
                bool IsDir = Item.ItemType == FilesystemItemType.Directory;
                byte[] Content = Array.Empty<byte>();
                if (!IsDir)
                {
                    if (Item is File F)
                        Content = F.Content ?? Array.Empty<byte>();
                    else if (Item is SymLink L)
                        Content = Encoding.Latin1.GetBytes(L.Target ?? "");
                    else
                    {
                        Error = "unsupported item type";
                        return false;
                    }
                }
                string Name = Item.ShortFilename ?? "";
                if (!AcornAdfsNewMapFormat.TryEncodeName(Name, out byte[] NB))
                {
                    Error = "invalid name";
                    return false;
                }
                if (!Seen.Add(Name))
                {
                    Error = "duplicate name";
                    return false;
                }
                byte Attr;
                if ((Item.Xattrs != null) &&
                    Item.Xattrs.TryGetValue("adfs.access", out byte[] Access) &&
                    (Access != null) && (Access.Length >= 1))
                {
                    Attr = (byte)(Access[0] & ~0x08);
                    if (IsDir) Attr |= 0x08;
                }
                else
                {
                    Attr = AcornAdfsNewMapFormat.DeriveAccess(Item.Mode, IsDir);
                }
                var Node = new WNode
                {
                    Name = Name, NameBytes = NB, IsDir = IsDir, Attributes = Attr,
                    Content = Content,
                    Load = IsDir ? 0u : ReadLe32(Item.Xattrs, "adfs.load"),
                    Exec = IsDir ? 0u : ReadLe32(Item.Xattrs, "adfs.exec")
                };
                if (IsDir)
                {
                    if (!(Item is Dir D) ||
                        !TryBuildTree(D, Node, Depth + 1, P, out Error))
                        return false;
                }
                Nodes.Add(Node);
            }
            Nodes.Sort((A, B) => String.Compare(A.Name, B.Name,
                StringComparison.OrdinalIgnoreCase));
            foreach (WNode N in Nodes)
            {
                Parent.Children.Add(N);
                P.AllNodes.Add(N);
            }
            return true;
        }

        private static bool ComputeDirectorySizes(Plan P, WNode Dir, out string Error)
        {
            Error = null;
            foreach (WNode C in Dir.Children)
                if (C.IsDir && !ComputeDirectorySizes(P, C, out Error))
                    return false;
            var Names = new List<byte[]>();
            foreach (WNode C in Dir.Children)
                Names.Add(C.NameBytes);
            int Size = AdfsNewMapBigDir.ComputeSize(Dir.NameBytes, Names, out Error);
            if (Size == 0)
                return false;
            Dir.DirSize = (uint)Size;
            return true;
        }

        private static bool TryFindLayout(long TotalBytes, int SecSize,
            uint RootSize, out Layout L)
        {
            L = null;
            if ((TotalBytes <= 0) || (TotalBytes > Int32.MaxValue) ||
                (TotalBytes % SecSize) != 0)
                return false;
            int Log2SS = 0;
            for (int B = SecSize; B > 1; B >>= 1) Log2SS++;
            int[] PassStart = { Log2SS, 7 };
            for (int Pass = 0; Pass < PassStart.Length; Pass++)
            {
                int StartLog = PassStart[Pass];
                int EndLog = (Pass == 0) ? 25 : Log2SS - 1;
                if (StartLog > EndLog) continue;
                for (int Log2Bpmb = StartLog; Log2Bpmb <= EndLog; Log2Bpmb++)
                {
                    int Bpmb = 1 << Log2Bpmb;
                    if ((TotalBytes % Bpmb) != 0)
                        continue;
                    long Disc = TotalBytes / Bpmb;
                    int BaseZones = (int)Math.Max(2L, Disc / (8L * SecSize));
                    int MaxZones = Math.Min(4096, BaseZones + 32 + BaseZones / 4);
                    for (int Zones = BaseZones; Zones <= MaxZones; Zones++)
                    {
                        for (int Spare = 32; Spare < 64; Spare++)
                        {
                            int Bpzm = 8 * SecSize - Spare;
                            long MapAllocs = (long)Bpzm * Zones -
                                AcornAdfsNewMapFormat.Zone0HeaderBits;
                            if (MapAllocs < Disc)
                                continue;
                            long Excess = MapAllocs - Disc;
                            if ((Excess > 0) &&
                                (Excess <= AcornAdfsNewMapFormat.MaxIdLen))
                                continue;
                            long MapSizeL = (long)SecSize * Zones;
                            if ((2 * MapSizeL) % Bpmb != 0)
                                continue;
                            int MapBits = (int)(2 * MapSizeL / Bpmb);
                            int MapZone = Zones / 2;
                            long MapAddr = ((long)MapZone * Bpzm -
                                AcornAdfsNewMapFormat.Zone0HeaderBits) * Bpmb;
                            if ((MapAddr < 0) ||
                                (MapAddr + 2 * MapSizeL > TotalBytes))
                                continue;
                            for (int IdLen = Log2SS;
                                IdLen <= AcornAdfsNewMapFormat.MaxIdLen; IdLen++)
                            {
                                int IdPz = Bpzm / (IdLen + 1);
                                if (IdPz <= 0)
                                    continue;
                                if ((1L << IdLen) < (long)IdPz * Zones)
                                    continue;
                                if ((MapBits < IdLen + 1) || (MapBits > Bpzm))
                                    continue;
                                int RootFrag = MapZone * IdPz;
                                if (RootFrag >= (1 << IdLen))
                                    continue;
                                long DiscBits = TotalBytes / Bpmb;
                                int Last = Zones - 1;
                                while ((Last > 0) &&
                                    (ZoneStartRaw(Last, Bpzm) >= DiscBits))
                                    Last--;
                                long StartBit = ZoneStartRaw(Last, Bpzm);
                                long LocalEnd = DiscBits - StartBit;
                                int ZbLast = (Last == 0) ?
                                    (Bpzm - AcornAdfsNewMapFormat.Zone0HeaderBits) : Bpzm;
                                if ((LocalEnd <= IdLen) || (LocalEnd > ZbLast))
                                    continue;
                                long OverLen = ZbLast - LocalEnd;
                                if ((OverLen != 0) && (OverLen < IdLen + 1))
                                    continue;
                                int RootSpan = Math.Max(IdLen + 1,
                                    (int)((RootSize + (ulong)Bpmb - 1) / (ulong)Bpmb));
                                int MapLimit = (MapZone == Last) ?
                                    (int)LocalEnd : Bpzm;
                                if (MapBits + RootSpan > MapLimit)
                                    continue;
                                int Zone0Prefix = Math.Max(IdLen + 1,
                                    (0xE00 + Bpmb - 1) / Bpmb);
                                bool Bad = false;
                                for (int Z = 0; Z < Zones; Z++)
                                {
                                    int Zb = (Z == 0) ?
                                        (Bpzm - AcornAdfsNewMapFormat.Zone0HeaderBits) : Bpzm;
                                    int Pref, Lim;
                                    if (Z == 0)
                                    {
                                        Pref = Zone0Prefix;
                                        Lim = Zb;
                                    }
                                    else if (Z == MapZone)
                                    {
                                        Pref = MapBits + RootSpan;
                                        Lim = (Z == Last) ? (int)LocalEnd : Zb;
                                    }
                                    else if (Z == Last)
                                    {
                                        Pref = 0;
                                        Lim = (int)LocalEnd;
                                    }
                                    else
                                    {
                                        Pref = 0;
                                        Lim = Zb;
                                    }
                                    if ((Lim < Pref) ||
                                        ((Lim - Pref) != 0 &&
                                         (Lim - Pref) < IdLen + 1))
                                    {
                                        Bad = true;
                                        break;
                                    }
                                }
                                if (Bad)
                                    continue;
                                L = new Layout
                                {
                                    TotalBytes = (int)TotalBytes,
                                    SecSize = SecSize,
                                    Log2SecSize = Log2SS,
                                    Log2Bpmb = Log2Bpmb,
                                    Bpmb = Bpmb,
                                    NZones = Zones,
                                    ZoneSpare = Spare,
                                    Bpzm = Bpzm,
                                    IdLen = IdLen,
                                    IdPz = IdPz,
                                    MapZone = MapZone,
                                    MapAddress = MapAddr,
                                    MapSize = (int)MapSizeL,
                                    MapBits = MapBits,
                                    LastZone = Last,
                                    LastLocalEnd = (int)LocalEnd,
                                    RootFragId = RootFrag,
                                    RootSpan = RootSpan,
                                    Zone0Prefix = Zone0Prefix
                                };
                                return true;
                            }
                        }
                    }
                }
            }
            return false;
        }

        private static long ZoneStartRaw(int Zone, int Bpzm) =>
            (Zone == 0) ? 0 : ((long)Zone * Bpzm -
                AcornAdfsNewMapFormat.Zone0HeaderBits);

        private static bool TryPlanVolume(LinuxFilesystem Fs, out Plan P,
            out string Error)
        {
            P = null;
            Error = null;
            if ((Fs == null) || (Fs.Fs?.Root == null))
            {
                Error = "no filesystem";
                return false;
            }
            string Title = Fs.GetFilesystemOption("adfs-newmap", "name", "NYAFS")
                ?? "NYAFS";
            if ((Title.Length < 1) || (Title.Length > 10))
            {
                Error = "disc name must be 1..10 characters";
                return false;
            }
            foreach (char C in Title)
                if ((C < 0x20) || (C > 0x7E))
                {
                    Error = "disc name must be printable ASCII";
                    return false;
                }
            if (!TryParseLong(Fs.GetFilesystemOption("adfs-newmap", "sector", "512"),
                    out long OptSector) ||
                !AcornAdfsNewMapFormat.IsValidSectorSize((int)OptSector))
            {
                Error = "invalid sector size";
                return false;
            }
            int SecSize = (int)OptSector;
            if (!TryParseLong(Fs.GetFilesystemOption("adfs-newmap", "sectors", "0"),
                    out long OptSectors) || (OptSectors < 0))
            {
                Error = "invalid sectors option";
                return false;
            }
            var P0 = new Plan(new Layout()) { Root = new WNode
            {
                Name = "$", NameBytes = new byte[] { (byte)'$' }, IsDir = true,
                Attributes = 0x0B
            } };
            P0.Root.Children.Clear();
            if (!TryBuildTree(Fs.Fs.Root, P0.Root, 0, P0, out Error))
                return false;
            if (!ComputeDirectorySizes(P0, P0.Root, out Error))
                return false;
            long? ExplicitBytes = null;
            if (Fs.FsSize > 0)
            {
                if (((Fs.FsSize % SecSize) != 0) || (Fs.FsSize > Int32.MaxValue))
                {
                    Error = "invalid FsSize";
                    return false;
                }
                long Sectors = Fs.FsSize / SecSize;
                if ((OptSectors > 0) && (OptSectors != Sectors))
                {
                    Error = "FsSize and sectors mismatch";
                    return false;
                }
                ExplicitBytes = Fs.FsSize;
            }
            else if (OptSectors > 0)
            {
                long Bytes = OptSectors * SecSize;
                if (Bytes > Int32.MaxValue)
                {
                    Error = "volume too large";
                    return false;
                }
                ExplicitBytes = Bytes;
            }
            long Estimate = 1024 * 1024;
            foreach (WNode N in P0.AllNodes)
                Estimate += N.IsDir ? N.DirSize + 4096 :
                    (long)N.Content.Length + 8192;
            long StartTotal;
            long Step;
            int Attempts;
            if (ExplicitBytes.HasValue)
            {
                StartTotal = ExplicitBytes.Value;
                Step = 0;
                Attempts = 1;
            }
            else
            {
                StartTotal = Math.Max(10L * 1024 * 1024, Estimate * 2);
                StartTotal = ((StartTotal + 1024 * 1024 - 1) / (1024 * 1024)) * 1024 * 1024;
                Step = 1024 * 1024;
                Attempts = 256;
            }
            for (int A = 0; A < Attempts; A++)
            {
                long Total = StartTotal + A * Step;
                if (Total > Int32.MaxValue)
                    break;
                if (!TryFindLayout(Total, SecSize, P0.Root.DirSize,
                        out Layout L))
                    continue;
                if (!TryPack(P0, L, SecSize, Title, out P, out Error))
                    continue;
                return true;
            }
            if (String.IsNullOrEmpty(Error))
                Error = "no valid new-map layout fits the image";
            return false;
        }

        private static bool TryPack(Plan P0, Layout L, int SecSize, string Title,
            out Plan P, out string Error)
        {
            P = null;
            Error = null;
            foreach (WNode Old in P0.AllNodes)
            {
                Old.Fragments.Clear();
                Old.IndDiscAddr = 0;
                Old.Data = Array.Empty<byte>();
            }
            P0.Root.Fragments.Clear();
            P0.Root.IndDiscAddr = 0;
            var Plan = new Plan(L) { Root = P0.Root };
            Plan.AllNodes.AddRange(P0.AllNodes);
            int IdLen = L.IdLen;
            int Bpmb = L.Bpmb;
            int IdPz = L.IdPz;
            int Zones = L.NZones;
            int MapZone = L.MapZone;
            int Last = L.LastZone;
            // fixed fragments
            Plan.Prefix[0] = L.Zone0Prefix;
            Plan.Limit[0] = L.ZoneBits(0);
            Plan.Frags[0].Add(new Fragment
            { Zone = 0, Start = 0, Length = L.Zone0Prefix, Id = 2 });
            Plan.Frags[MapZone].Add(new Fragment
            { Zone = MapZone, Start = 0, Length = L.MapBits, Id = 2 });
            Plan.Frags[MapZone].Add(new Fragment
            { Zone = MapZone, Start = L.MapBits, Length = L.RootSpan, Id = (uint)L.RootFragId });
            Plan.Root.Fragments.Add(new Fragment
            { Zone = MapZone, Start = L.MapBits, Length = L.RootSpan, Id = (uint)L.RootFragId });
            Plan.Root.IndDiscAddr = ((uint)L.RootFragId << 8) | 1u;
            for (int Z = 0; Z < Zones; Z++)
            {
                ProgramZoneLimits(Plan, L, Z);
            }
            if (Plan.Prefix[MapZone] > Plan.Limit[MapZone])
            {
                Error = "root does not fit map zone";
                return false;
            }
            if (Last != 0)
            {
                int OverLen = L.ZoneBits(Last) - L.LastLocalEnd;
                if (OverLen > 0)
                    Plan.Frags[Last].Add(new Fragment
                    { Zone = Last, Start = L.LastLocalEnd, Length = OverLen, Id = 1 });
            }
            var UsedIds = new HashSet<uint> { 0, 1, 2, (uint)L.RootFragId };
            foreach (WNode N in Plan.AllNodes)
            {
                if (!AllocateObject(Plan, N, UsedIds, out Error))
                    return false;
            }
            // free gaps and fragment sorting
            for (int Z = 0; Z < Zones; Z++)
            {
                if (Plan.Prefix[Z] < Plan.Limit[Z])
                {
                    int FLen = Plan.Limit[Z] - Plan.Prefix[Z];
                    if (FLen < IdLen + 1)
                    {
                        Error = "internal small free fragment";
                        return false;
                    }
                    Plan.FreeStart[Z] = Plan.Prefix[Z];
                    Plan.Frags[Z].Add(new Fragment
                    { Zone = Z, Start = Plan.Prefix[Z], Length = FLen, Id = 0 });
                }
                Plan.Frags[Z].Sort((A, B) => A.Start.CompareTo(B.Start));
                int Pos = 0;
                foreach (Fragment F in Plan.Frags[Z])
                {
                    if (F.Start != Pos)
                    {
                        Error = "fragment packing gap";
                        return false;
                    }
                    Pos += F.Length;
                }
                if (Pos != L.ZoneBits(Z))
                {
                    Error = "fragment packing coverage";
                    return false;
                }
            }
            if (!BuildDirectoryData(Plan.Root, Plan.Root.IndDiscAddr, true,
                    out Error))
                return false;
            var Record = new AdfsNewMapRecord
            {
                Log2SecSize = (byte)L.Log2SecSize,
                IdLen = (byte)IdLen, Log2Bpmb = (byte)L.Log2Bpmb,
                NZones = (ushort)Zones, ZoneSpare = (ushort)L.ZoneSpare,
                Root = Plan.Root.IndDiscAddr, DiscSize = (ulong)L.TotalBytes,
                DiscId = 0, DiscName = Title, DiscType = 0,
                Log2Share = 0, BigFlag = 1, FormatVersion = 1,
                RootSize = Plan.Root.DirSize, Density = 0, Skew = 0,
                BootOption = 0, LowSector = 1
            };
            long Sectors = L.TotalBytes / SecSize;
            bool Shape = false;
            for (int Spt = 63; Spt >= 16 && !Shape; Spt--)
                for (int Heads = 255; Heads >= 16; Heads--)
                    if ((Sectors % ((long)Spt * Heads) == 0) &&
                        (Sectors / ((long)Spt * Heads) <= 65535))
                    {
                        Record.SecsPerTrack = (byte)Spt;
                        Record.Heads = (byte)Heads;
                        Shape = true;
                        break;
                    }
            if (!Shape)
            {
                Record.SecsPerTrack = 32;
                Record.Heads = 128;
            }
            Plan.Record = Record;
            P = Plan;
            return true;
        }

        private static void ProgramZoneLimits(Plan P, Layout L, int Z)
        {
            int Zb = L.ZoneBits(Z);
            if (Z == 0)
            {
                P.Prefix[Z] = L.Zone0Prefix;
                P.Limit[Z] = Zb;
            }
            else if (Z == L.MapZone)
            {
                P.Prefix[Z] = L.MapBits + L.RootSpan;
                P.Limit[Z] = (Z == L.LastZone) ? L.LastLocalEnd : Zb;
            }
            else if (Z == L.LastZone)
            {
                P.Prefix[Z] = 0;
                P.Limit[Z] = L.LastLocalEnd;
            }
            else
            {
                P.Prefix[Z] = 0;
                P.Limit[Z] = Zb;
            }
        }

        private static bool AllocateObject(Plan P, WNode Node,
            HashSet<uint> UsedIds, out string Error)
        {
            Error = null;
            Layout L = P.L;
            int IdLen = L.IdLen;
            int Bpmb = L.Bpmb;
            int Zones = L.NZones;
            int IdPz = L.IdPz;
            long LenBytes = Node.EntryLength;
            long Need = Math.Max(1, (LenBytes + Bpmb - 1) / Bpmb);
            for (int Z0 = 0; Z0 < Zones; Z0++)
            {
                int Avail0 = P.Limit[Z0] - P.Prefix[Z0];
                if (Avail0 < IdLen + 1)
                    continue;
                uint Oid = 0;
                bool FoundId = false;
                for (int S = 0; S < IdPz; S++)
                {
                    uint Candidate = (uint)(Z0 * IdPz + S);
                    if ((Candidate >= (uint)(1 << IdLen)) ||
                        UsedIds.Contains(Candidate))
                        continue;
                    Oid = Candidate;
                    FoundId = true;
                    break;
                }
                if (!FoundId)
                    continue;
                int[] Saved = (int[])P.Prefix.Clone();
                var NewFrags = new List<Fragment>();
                long Rem = Need;
                int Z = Z0;
                for (int Step = 0; Step < Zones && Rem > 0; Step++)
                {
                    int Avail = P.Limit[Z] - P.Prefix[Z];
                    if (Avail >= IdLen + 1)
                    {
                        long Target = Math.Max(Rem, IdLen + 1);
                        int Take;
                        if (Avail < Target)
                            Take = Avail;
                        else if (((Avail - Target) <= IdLen) &&
                            (Avail != Target))
                            Take = Avail;
                        else
                            Take = (int)Target;
                        NewFrags.Add(new Fragment
                        { Zone = Z, Start = P.Prefix[Z], Length = Take, Id = Oid });
                        P.Prefix[Z] += Take;
                        Rem -= Take;
                        if (Rem <= 0)
                            break;
                    }
                    Z = (Z + 1) % Zones;
                }
                if (Rem > 0)
                {
                    Array.Copy(Saved, P.Prefix, Zones);
                    continue;
                }
                UsedIds.Add(Oid);
                Node.IndDiscAddr = (Oid << 8) | 1u;
                Node.Fragments.Clear();
                foreach (Fragment F in NewFrags)
                {
                    Node.Fragments.Add(F);
                    P.Frags[F.Zone].Add(F);
                }
                return true;
            }
            Error = "out of space for " + Node.Name;
            return false;
        }

        private static bool BuildDirectoryData(WNode Dir, uint ParentInd,
            bool IsRoot, out string Error)
        {
            Error = null;
            var Entries = new List<AdfsNewMapBigDirEntry>();
            foreach (WNode C in Dir.Children)
            {
                Entries.Add(new AdfsNewMapBigDirEntry
                {
                    Name = C.Name, NameBytes = C.NameBytes,
                    Load = C.Load, Exec = C.Exec, Length = C.EntryLength,
                    IndDiscAddr = C.IndDiscAddr, Attributes = C.Attributes
                });
            }
            byte Seq = 0;
            Dir.Data = AdfsNewMapBigDir.Build(Dir.NameBytes, Seq, ParentInd,
                Entries, (int)Dir.DirSize);
            foreach (WNode C in Dir.Children)
            {
                if (C.IsDir)
                {
                    if (!BuildDirectoryData(C, Dir.IndDiscAddr, false,
                            out Error))
                        return false;
                }
                else
                {
                    C.Data = C.Content;
                }
            }
            return true;
        }

        public override bool CheckFilesystem(LinuxFilesystem Fs) =>
            TryPlanVolume(Fs, out _, out _);

        public override void WriteFs(LinuxFilesystem Fs)
        {
            if (!TryPlanVolume(Fs, out Plan P, out string Error))
                throw new InvalidOperationException(
                    "ADFS new-map cannot build this image: " + (Error ?? "invalid input"));
            FsData = Render(P);
        }

        private static byte[] Render(Plan P)
        {
            Layout L = P.L;
            byte[] Img = new byte[L.TotalBytes];
            byte[] Rec = P.Record.Build();
            // Boot block
            byte[] Boot = new byte[AcornAdfsNewMapFormat.BootBlockSize];
            AcornAdfsNewMapFormat.WriteU32(Boot, 0, 0x20000000);
            AcornAdfsNewMapFormat.WriteU32(Boot, 4, 0x40000000);
            Array.Copy(Rec, 0, Boot, AcornAdfsNewMapFormat.DiscRecordOffset,
                Rec.Length);
            Boot[AcornAdfsNewMapFormat.BootBlockSize - 1] =
                AcornAdfsNewMapFormat.BootChecksum(Boot, 0,
                    AcornAdfsNewMapFormat.BootBlockSize);
            Array.Copy(Boot, 0, Img, AcornAdfsNewMapFormat.BootBlockOffset,
                Boot.Length);
            // Map
            byte[] Map = new byte[L.MapSize];
            for (int Z = 0; Z < L.NZones; Z++)
            {
                int ZOff = Z * L.SecSize;
                if (Z == 0)
                    Array.Copy(Rec, 0, Map, 4, Rec.Length);
                foreach (Fragment F in P.Frags[Z])
                {
                    for (int I = 0; I < L.IdLen; I++)
                        AcornAdfsNewMapFormat.SetMapBit(Map, 0, L.SecSize, Z,
                            F.Start + I, ((F.Id >> I) & 1) != 0);
                    for (int I = F.Start + L.IdLen;
                        I < F.Start + F.Length - 1; I++)
                        AcornAdfsNewMapFormat.SetMapBit(Map, 0, L.SecSize, Z,
                            I, false);
                    AcornAdfsNewMapFormat.SetMapBit(Map, 0, L.SecSize, Z,
                        F.Start + F.Length - 1, true);
                }
                if (P.FreeStart[Z] >= 0)
                {
                    int Const = 0x18 + ((Z == 0) ?
                        AcornAdfsNewMapFormat.Zone0HeaderBits : 0);
                    int Raw = 0x8000 | (P.FreeStart[Z] + Const);
                    Map[ZOff + 1] = (byte)(Raw & 0xFF);
                    Map[ZOff + 2] = (byte)((Raw >> 8) & 0xFF);
                }
                else
                {
                    Map[ZOff + 1] = 0x00;
                    Map[ZOff + 2] = 0x80;
                }
                Map[ZOff + 3] = (byte)(Z == 0 ? 0xFF : 0x00);
                Map[ZOff] = 0;
                Map[ZOff] = AcornAdfsNewMapFormat.CalcZoneCheck(Map, ZOff,
                    L.SecSize);
            }
            Array.Copy(Map, 0, Img, (int)L.MapAddress, Map.Length);
            Array.Copy(Map, 0, Img, (int)(L.MapAddress + Map.Length), Map.Length);
            // Object data
            WriteObjectData(Img, L, P.Root);
            foreach (WNode N in P.AllNodes)
                WriteObjectData(Img, L, N);
            return Img;
        }

        private static void WriteObjectData(byte[] Img, Layout L, WNode N)
        {
            if (N.Data == null || N.Data.Length == 0)
                return;
            int Off = 0;
            foreach (Fragment F in N.Fragments)
            {
                long Bit = (long)L.ZoneStartBit(F.Zone) + F.Start;
                long ByteOff = Bit * L.Bpmb;
                long Cap = (long)F.Length * L.Bpmb;
                int Take = (int)Math.Min(Cap, N.Data.Length - Off);
                if (Take > 0)
                {
                    Array.Copy(N.Data, Off, Img, ByteOff, Take);
                    Off += Take;
                }
            }
            if (Off < N.Data.Length)
                throw new InvalidOperationException("ADFS object fragments too small");
        }
    }
}
