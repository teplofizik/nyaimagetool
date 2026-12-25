using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Read-only AdvFS (Tru64 / Digital UNIX Advanced File System) reader.
    /// Supports ODS v3 (Digital UNIX 4.x) and ODS v4 (Tru64 5.x), single-volume
    /// domains, BMT/RBMT extent maps, tag directories, clone fallback,
    /// extents, sparse holes, frag files, inline symlinks and 512-byte
    /// directory blocks inside 8 KiB pages.
    /// </summary>
    public sealed class AdvfsReader : IFilesystemReader, IRootFsInfo,
        IDirectoryIdentity, IReadCompleteness
    {
        public const int PageSize = 8192;
        public const int BlockSize = 512;
        public const int BlocksPerPage = 16;
        public const uint Magic = 0x11081953u;
        public const int MagicOffset = 1372;
        public const int FakeSuperBlock = 16;
        public const int ReservedBlocks = 32;
        public const long MagicAbsoluteOffset = (long)FakeSuperBlock * BlockSize + MagicOffset;
        public const int FirstBmtPage = 2;
        public const int CellsPerPage = 28;
        public const int McellSize = 292;
        public const int McellHeaderSize = 24;
        public const int McellRecordsSize = 268;
        public const int TagsPerPage = 1022;
        public const int RootTagNum = 2;
        public const uint FragFileTagNum = 1;

        private const uint XtntTerm = 0xFFFFFFFFu;
        private const uint PermHole = 0xFFFFFFFEu;
        private const int MaxExtents = 32768;
        private const int MaxBmtExtents = 4096;
        private const int MaxChainHops = 16;
        private const int MaxExtentChainHops = 512;
        private const int MaxDirPages = 16384;
        private const int MaxTagDirPages = 16384;
        private const int MaxFragSlotSize = 1024;

        private const byte BsrNils = 0;
        private const byte BsrXtnTs = 1;
        private const byte BsrDmnAttr = 4;
        private const byte BsrXtraXtnTs = 5;
        private const byte BsrShadowXtnTs = 6;
        private const byte BsrBfsAttr = 8;
        private const byte BsrDmnMattr = 15;
        private const byte BsrVdAttr = 3;
        private const byte BmtrFsStat = 255;
        private const byte BmtrFsData = 254;

        private const uint ModeMask = 0xF000u;
        private const uint ModeDir = 0x4000u;
        private const uint ModeReg = 0x8000u;
        private const uint ModeLink = 0xA000u;
        private const uint ModeChar = 0x2000u;
        private const uint ModeBlock = 0x6000u;
        private const uint ModeFifo = 0x1000u;
        private const uint ModeSocket = 0xC000u;

        private sealed class Extent
        {
            public uint BsPage;
            public uint VdBlk;
            public uint VdIndex;
        }

        public struct BfTag
        {
            public uint Num;
            public uint Seq;
            public override string ToString() => Num + "." + Seq;
        }

        public sealed class FilesetInfo
        {
            public string Name = "";
            public BfTag DirTag;
            public BfTag OrigSetTag;
            public BfTag NextCloneSetTag;
            public uint CloneId;
            public uint CloneCnt;
            public uint State;
            public uint Flags;
            public uint FsDev;
        }

        private sealed class StatInfo
        {
            public BfTag Ino;
            public uint Mode;
            public uint Dev;
            public uint Uid;
            public uint Gid;
            public ulong Size;
            public int AtimeSec;
            public int Uatime;
            public int MtimeSec;
            public int Umtime;
            public int CtimeSec;
            public int Uctime;
            public uint Flags;
            public BfTag DirTag;
            public uint FragSlot;
            public uint FragType;
            public uint Nlink;
            public uint FragPageOffset;
        }

        private sealed class DirEntryInfo
        {
            public string Name;
            public BfTag Tag;
        }

        private sealed class McellInfo
        {
            public uint NextMcid;
            public ushort NextVdIndex;
            public ushort LinkSegment;
            public BfTag Tag;
            public BfTag SetTag;
            public int RecordOffset;
        }

        private sealed class VolumeInfo
        {
            public byte[] Data;
            public long Pages;
            public uint VdIndex;
            public readonly List<Extent> BmtMap = new List<Extent>();
        }

        private readonly byte[] Data;
        private readonly long VolumePages;
        private readonly VolumeInfo PrimaryVolume;
        private readonly List<VolumeInfo> Volumes = new List<VolumeInfo>();
        private readonly Dictionary<uint, VolumeInfo> VolumeByVd = new Dictionary<uint, VolumeInfo>();
        private readonly List<Extent> BmtMap = new List<Extent>();
        private readonly List<Extent> RbmtMap = new List<Extent>();
        private readonly List<Extent> BfsdirExtents = new List<Extent>();
        private readonly List<FilesetInfo> Filesets = new List<FilesetInfo>();
        private readonly Dictionary<uint, List<Extent>> FilesetTagExtentCache = new Dictionary<uint, List<Extent>>();

        private List<Extent> FsTagExtents = new List<Extent>();
        private FilesetInfo SelectedFileset;
        private StatInfo RootStat;
        private bool CloneFallbackInitialized;
        private bool CloneFallbackReady;
        private List<Extent> CloneFsTagExtents;

        public bool IsComplete { get; private set; } = true;
        public int OdsVersion { get; private set; }
        public string VolumeName => SelectedFileset?.Name ?? "";
        public string FilesetName => SelectedFileset?.Name ?? "";
        public IReadOnlyList<FilesetInfo> FilesetInfos => Filesets;
        public IReadOnlyList<string> FilesetNames
        {
            get
            {
                var Names = new List<string>(Filesets.Count);
                foreach (var F in Filesets)
                    Names.Add(F.Name);
                return Names;
            }
        }
        public long VolumeBytes => Data.Length;
        public int VolumeCount => Volumes.Count;
        public long TotalVolumeBytes
        {
            get
            {
                long Total = 0;
                foreach (var V in Volumes)
                    Total += V.Data.Length;
                return Total;
            }
        }
        public long FileSystemPageSize => PageSize;
        public long DomainIdSec { get; private set; }
        public int DomainIdUsec { get; private set; }
        public uint DeclaredVolumeCount { get; private set; }
        public uint PrimaryVdIndex { get; private set; } = 1;
        public uint SourceFilesetTagNum => SelectedFileset?.DirTag.Num ?? 0;
        public bool SelectedFilesetIsClone => (SelectedFileset != null) && (SelectedFileset.CloneId != 0);

        private BfTag RootTag => new BfTag { Num = RootTagNum, Seq = 0 };

        public AdvfsReader(byte[] Data, string SourceName = null, string FilesetName = null)
            : this(SplitConcatenatedVolumes(Data), SourceName, FilesetName)
        {
        }

        private static IReadOnlyList<byte[]> SplitConcatenatedVolumes(byte[] Data)
        {
            if (Data == null)
                throw new ArgumentNullException(nameof(Data));
            if ((Data.Length < MagicAbsoluteOffset + 4) ||
                (ReadU32(Data, (int)MagicAbsoluteOffset) != Magic))
                return new[] { Data };
            var Parts = new List<byte[]>();
            int Offset = 0;
            while (Offset < Data.Length)
            {
                if ((Data.Length - Offset) < (FirstBmtPage + 1) * PageSize)
                    return new[] { Data };
                if (ReadU32(Data, Offset + (int)MagicAbsoluteOffset) != Magic)
                    return new[] { Data };
                uint VdBlocks = 0;
                byte[] Page0 = new byte[PageSize];
                Buffer.BlockCopy(Data, Offset + FirstBmtPage * PageSize, Page0, 0, PageSize);
                if (FindRecordInPage(Page0, BsrVdAttr, out byte[] Vd, out _, out int VdLen, out _) &&
                    (VdLen >= 36))
                    VdBlocks = ReadU32(Vd, 16);
                if (VdBlocks == 0)
                    return new[] { Data };
                long VolBytes = (long)VdBlocks * BlockSize;
                if ((VolBytes <= 0) || (VolBytes > Data.Length - Offset) ||
                    ((VolBytes % PageSize) != 0))
                    return new[] { Data };
                int Len = (int)VolBytes;
                if ((Offset + Len) < Data.Length)
                {
                    // Only split if the next member really starts another AdvFS volume.
                    if ((Data.Length - (Offset + Len) < (FirstBmtPage + 1) * PageSize) ||
                        (ReadU32(Data, Offset + Len + (int)MagicAbsoluteOffset) != Magic))
                        return new[] { Data };
                }
                var Part = new byte[Len];
                Buffer.BlockCopy(Data, Offset, Part, 0, Len);
                Parts.Add(Part);
                Offset += Len;
                if (Parts.Count > 8)
                    return new[] { Data };
            }
            if (Offset != Data.Length)
                return new[] { Data };
            return (Parts.Count > 1) ? (IReadOnlyList<byte[]>)Parts : new[] { Data };
        }

        public AdvfsReader(IReadOnlyList<byte[]> InputVolumes, string SourceName = null,
            string FilesetName = null)
        {
            if ((InputVolumes == null) || (InputVolumes.Count == 0))
                throw new ArgumentException("At least one AdvFS volume is required", nameof(InputVolumes));
            byte[] PrimaryData = InputVolumes[0] ?? throw new ArgumentNullException(nameof(InputVolumes));
            if (PrimaryData.Length < MagicAbsoluteOffset + 4)
                throw new InvalidOperationException("Not an AdvFS volume (image too small)");
            if (ReadU32(PrimaryData, (int)MagicAbsoluteOffset) != Magic)
                throw new InvalidOperationException("Not an AdvFS volume (bad magic)");

            long Pages = PrimaryData.Length / PageSize;
            if (Pages <= FirstBmtPage)
                throw new InvalidOperationException("AdvFS volume is too small");

            PrimaryVolume = new VolumeInfo { Data = PrimaryData, Pages = Pages };
            Data = PrimaryData;
            VolumePages = Pages;

            if (!ReadPageFromVolume(PrimaryVolume, FirstBmtPage, out byte[] Page0))
                throw new InvalidOperationException("AdvFS BMT page 0 is missing");

            OdsVersion = (int)((ReadU32(Page0, 12) >> 27) & 0x1F);
            if ((OdsVersion != 3) && (OdsVersion != 4))
                throw new InvalidOperationException("Unsupported AdvFS ODS version " + OdsVersion);

            ReadDomain(Page0);

            PrimaryVolume.VdIndex = PrimaryVdIndex;
            PrimaryVolume.BmtMap.AddRange(BmtMap);
            Volumes.Add(PrimaryVolume);
            VolumeByVd[PrimaryVolume.VdIndex] = PrimaryVolume;

            for (int I = 1; I < InputVolumes.Count; I++)
                AttachSecondaryVolume(InputVolumes[I]);

            EnumerateFilesets();
            SelectFileset(FilesetName);
            if (!ResolveFilesetTagExtents(SelectedFileset.DirTag, out FsTagExtents))
                throw new InvalidOperationException("Cannot resolve AdvFS fileset tag directory extents");

            RootStat = ReadStat(RootTag);
            if (RootStat == null)
            {
                IsComplete = false;
                RootStat = new StatInfo
                {
                    Mode = ModeDir | 0x1EDu,
                    Nlink = 2
                };
            }
        }

        private void AttachSecondaryVolume(byte[] VolumeData)
        {
            if (Volumes.Count >= 8)
                throw new InvalidOperationException("AdvFS supports at most 8 volumes");
            if (VolumeData == null)
                throw new ArgumentNullException(nameof(VolumeData));
            if (VolumeData.Length < MagicAbsoluteOffset + 4)
                throw new InvalidOperationException("Not an AdvFS volume (image too small)");
            if (ReadU32(VolumeData, (int)MagicAbsoluteOffset) != Magic)
                throw new InvalidOperationException("Not an AdvFS volume (bad magic)");
            long Pages = VolumeData.Length / PageSize;
            if (Pages <= FirstBmtPage)
                throw new InvalidOperationException("AdvFS volume is too small");
            var Vol = new VolumeInfo { Data = VolumeData, Pages = Pages };
            if (!ReadPageFromVolume(Vol, FirstBmtPage, out byte[] Page0))
                throw new InvalidOperationException("AdvFS volume metadata page 0 is missing");
            int Ver = (int)((ReadU32(Page0, 12) >> 27) & 0x1F);
            if (Ver != OdsVersion)
                throw new InvalidOperationException("AdvFS volume ODS version does not match the domain");
            if (!FindRecordInPage(Page0, BsrDmnAttr, out byte[] Dmn, out _, out int DmnLen, out _) ||
                (DmnLen < 20))
                throw new InvalidOperationException("AdvFS secondary volume has no domain attributes");
            if ((ReadI32(Dmn, 0) != (int)DomainIdSec) ||
                (ReadI32(Dmn, 4) != DomainIdUsec))
                throw new InvalidOperationException("AdvFS secondary volume belongs to a different domain");

            uint VdIndex = 0;
            if (FindRecordInPage(Page0, BsrVdAttr, out byte[] VdRec, out _, out int VdLen, out _) &&
                (VdLen >= 36))
                VdIndex = ReadU16(VdRec, 12);
            if (VdIndex == 0)
                VdIndex = (uint)Volumes.Count + 1;
            if (VolumeByVd.ContainsKey(VdIndex))
                throw new InvalidOperationException("Duplicate AdvFS volume index " + VdIndex);
            Vol.VdIndex = VdIndex;

            if (OdsVersion >= 4)
            {
                var RbmtTmp = new List<Extent>();
                if (!BuildMetaExtentMap(Vol, Page0, 0, null, RbmtTmp))
                    throw new InvalidOperationException("Cannot build secondary AdvFS RBMT extent map");
                if (!BuildMetaExtentMap(Vol, Page0, 4, RbmtTmp, Vol.BmtMap))
                    throw new InvalidOperationException("Cannot build secondary AdvFS BMT extent map");
            }
            else
            {
                if (!BuildMetaExtentMap(Vol, Page0, 0, null, Vol.BmtMap))
                    throw new InvalidOperationException("Cannot build secondary AdvFS BMT extent map");
            }
            Volumes.Add(Vol);
            VolumeByVd[VdIndex] = Vol;
        }

        private VolumeInfo GetVolume(uint VdIndex)
        {
            if ((VdIndex == 0) || (VdIndex == PrimaryVdIndex))
                return PrimaryVolume;
            return VolumeByVd.TryGetValue(VdIndex, out VolumeInfo Vol) ? Vol : null;
        }

        public static bool IsAdvfs(byte[] Data)
        {
            if ((Data == null) || (Data.Length < MagicAbsoluteOffset + 4))
                return false;
            if (ReadU32(Data, (int)MagicAbsoluteOffset) != Magic)
                return false;
            if (Data.Length < (FirstBmtPage + 1) * PageSize)
                return false;
            int Ver = (int)((ReadU32(Data, FirstBmtPage * PageSize + 12) >> 27) & 0x1F);
            return (Ver == 3) || (Ver == 4);
        }

        private static ushort ReadU16(byte[] B, int O) =>
            (ushort)(B[O] | (B[O + 1] << 8));

        private static uint ReadU32(byte[] B, int O) =>
            (uint)(B[O] | (B[O + 1] << 8) | (B[O + 2] << 16) | (B[O + 3] << 24));

        private static int ReadI32(byte[] B, int O) => (int)ReadU32(B, O);

        private static ulong ReadU64(byte[] B, int O) =>
            ReadU32(B, O) | ((ulong)ReadU32(B, O + 4) << 32);

        private static BfTag ReadTag(byte[] B, int O) =>
            new BfTag { Num = ReadU32(B, O), Seq = ReadU32(B, O + 4) };

        private static bool ReadPageFromVolume(VolumeInfo Vol, uint Page, out byte[] Buf)
        {
            Buf = null;
            if (Vol == null)
                return false;
            long Off = (long)Page * PageSize;
            if ((Off < 0) || (Off + PageSize > Vol.Data.Length))
                return false;
            Buf = new byte[PageSize];
            Buffer.BlockCopy(Vol.Data, (int)Off, Buf, 0, PageSize);
            return true;
        }

        private bool ReadPage(uint Page, out byte[] Buf) =>
            ReadPageFromVolume(PrimaryVolume, Page, out Buf);

        private McellInfo GetMcell(byte[] Page, int Cell)
        {
            if ((Page == null) || (Cell < 0) || (Cell >= CellsPerPage))
                return null;
            int Off = 16 + Cell * McellSize;
            return new McellInfo
            {
                NextMcid = ReadU32(Page, Off),
                NextVdIndex = ReadU16(Page, Off + 4),
                LinkSegment = ReadU16(Page, Off + 6),
                Tag = ReadTag(Page, Off + 8),
                SetTag = ReadTag(Page, Off + 16),
                RecordOffset = Off + McellHeaderSize
            };
        }

        private static bool TryFindRecord(byte[] Page, McellInfo Mc, byte RecType,
            out byte[] Rec, out int RecLen)
        {
            Rec = null;
            RecLen = 0;
            if ((Page == null) || (Mc == null))
                return false;
            int Ptr = Mc.RecordOffset;
            int End = Ptr + McellRecordsSize;
            while (Ptr + 4 <= End)
            {
                uint Raw = ReadU32(Page, Ptr);
                int Bcnt = (int)(Raw & 0xFFFFu);
                byte Type = (byte)((Raw >> 16) & 0xFFu);
                if (Type == BsrNils)
                    break;
                if ((Bcnt < 4) || (Ptr + Bcnt > End))
                    break;
                if (Type == RecType)
                {
                    RecLen = Bcnt - 4;
                    Rec = new byte[RecLen];
                    if (RecLen > 0)
                        Buffer.BlockCopy(Page, Ptr + 4, Rec, 0, RecLen);
                    return true;
                }
                int Advance = (Bcnt + 3) & ~3;
                if (Advance <= 0)
                    break;
                Ptr += Advance;
            }
            return false;
        }

        private static bool FindRecordInPage(byte[] Page, byte RecType,
            out byte[] Rec, out int CellIndex, out int RecLen, out McellInfo McOut)
        {
            Rec = null;
            CellIndex = -1;
            RecLen = 0;
            McOut = null;
            for (int C = 0; C < CellsPerPage; C++)
            {
                int Off = 16 + C * McellSize;
                var Mc = new McellInfo
                {
                    NextMcid = ReadU32(Page, Off),
                    NextVdIndex = ReadU16(Page, Off + 4),
                    LinkSegment = ReadU16(Page, Off + 6),
                    Tag = ReadTag(Page, Off + 8),
                    SetTag = ReadTag(Page, Off + 16),
                    RecordOffset = Off + McellHeaderSize
                };
                if (TryFindRecord(Page, Mc, RecType, out Rec, out RecLen))
                {
                    CellIndex = C;
                    McOut = Mc;
                    return true;
                }
            }
            return false;
        }

        private static bool ResolveMapPage(List<Extent> Map, uint PageNum, out uint VolPage)
        {
            VolPage = 0;
            if (Map == null)
                return false;
            int Found = -1;
            for (int I = 0; I < Map.Count; I++)
            {
                if (PageNum < Map[I].BsPage)
                    continue;
                if (I + 1 < Map.Count)
                {
                    if (PageNum < Map[I + 1].BsPage)
                    {
                        Found = I;
                        break;
                    }
                }
                else
                {
                    if ((Map[I].VdBlk == XtntTerm) || (Map[I].VdBlk == PermHole))
                        break;
                    Found = I;
                    break;
                }
            }
            if (Found < 0)
                return false;
            uint Blk = Map[Found].VdBlk;
            if ((Blk == XtntTerm) || (Blk == PermHole))
                return false;
            long DiskBlock = (long)Blk + (long)(PageNum - Map[Found].BsPage) * BlocksPerPage;
            if ((DiskBlock < 0) || (DiskBlock > uint.MaxValue))
                return false;
            VolPage = (uint)(DiskBlock / BlocksPerPage);
            return true;
        }

        private bool ReadBmtPage(uint VdIndex, uint BmtPageNum, out byte[] Page)
        {
            Page = null;
            uint Vd = (VdIndex == 0) ? PrimaryVdIndex : VdIndex;
            VolumeInfo Vol = GetVolume(Vd);
            if (Vol == null)
            {
                IsComplete = false;
                return false;
            }
            if (!ResolveMapPage(Vol.BmtMap, BmtPageNum, out uint VolPage))
            {
                IsComplete = false;
                return false;
            }
            if (!ReadPageFromVolume(Vol, VolPage, out Page))
            {
                IsComplete = false;
                return false;
            }
            int Ver = (int)((ReadU32(Page, 12) >> 27) & 0x1F);
            if ((Ver < 3) || (Ver > 4))
            {
                IsComplete = false;
                return false;
            }
            return true;
        }

        private void AddExtentsFromArray(byte[] Rec, int Offset, int Count, int Max,
            uint VdIndex, List<Extent> Out, out int Added)
        {
            Added = 0;
            if (Count > Max)
                Count = Max;
            for (int I = 0; I < Count; I++)
            {
                if (Out.Count >= MaxExtents)
                {
                    IsComplete = false;
                    break;
                }
                int O = Offset + I * 8;
                if (O + 8 > Rec.Length)
                    break;
                Out.Add(new Extent
                {
                    BsPage = ReadU32(Rec, O),
                    VdBlk = ReadU32(Rec, O + 4),
                    VdIndex = VdIndex
                });
                Added++;
            }
        }

        private bool BuildMetaExtentMap(VolumeInfo Vol, byte[] Page0, int CellIdx,
            List<Extent> ResolveMap, List<Extent> MapOut)
        {
            MapOut.Clear();
            var PrimMc = GetMcell(Page0, CellIdx);
            if (PrimMc == null)
                return false;
            if (!TryFindRecord(Page0, PrimMc, BsrXtnTs, out byte[] Xr, out int XrLen))
            {
                IsComplete = false;
                return false;
            }
            if (XrLen < 76)
            {
                IsComplete = false;
                return false;
            }
            uint ChainMcid = ReadU32(Xr, 8);
            int xcnt = ReadU16(Xr, 58);
            AddExtentsFromArray(Xr, 60, xcnt, 2, 0, MapOut, out _);

            int Hops = 0;
            while ((ChainMcid != 0) && (Hops < 64))
            {
                uint ChainPg = ChainMcid >> 5;
                int ChainCell = (int)(ChainMcid & 31);
                List<Extent> RMap = ResolveMap ?? MapOut;
                if (!ResolveMapPage(RMap, ChainPg, out uint VolPage))
                {
                    IsComplete = false;
                    break;
                }
                if (!ReadPageFromVolume(Vol, VolPage, out byte[] ChainPage))
                {
                    IsComplete = false;
                    break;
                }
                var ChainMc = GetMcell(ChainPage, ChainCell);
                if (ChainMc == null)
                {
                    IsComplete = false;
                    break;
                }
                if (TryFindRecord(ChainPage, ChainMc, BsrXtraXtnTs, out byte[] Xtra, out int XtraLen))
                {
                    if (XtraLen < 4)
                    {
                        IsComplete = false;
                        return false;
                    }
                    int xc = ReadU16(Xtra, 2);
                    AddExtentsFromArray(Xtra, 4, xc, 32, 0, MapOut, out _);
                }
                else if (TryFindRecord(ChainPage, ChainMc, BsrShadowXtnTs, out byte[] Shadow, out int ShadowLen))
                {
                    if (ShadowLen < 8)
                    {
                        IsComplete = false;
                        return false;
                    }
                    int xc = ReadU16(Shadow, 6);
                    AddExtentsFromArray(Shadow, 8, xc, 31, 0, MapOut, out _);
                }
                else
                {
                    break;
                }
                ChainMcid = ChainMc.NextMcid;
                Hops++;
            }
            return true;
        }

        private void ReadDomain(byte[] Page0)
        {
            if (!FindRecordInPage(Page0, BsrDmnAttr, out byte[] Dmn, out _, out int DmnLen, out _))
            {
                IsComplete = false;
                throw new InvalidOperationException("AdvFS BSR_DMN_ATTR not found");
            }
            if (DmnLen < 20)
                throw new InvalidOperationException("AdvFS BSR_DMN_ATTR too small");
            DomainIdSec = ReadI32(Dmn, 0);
            DomainIdUsec = ReadI32(Dmn, 4);
            BfTag SetDirTag = ReadTag(Dmn, 12);

            if (FindRecordInPage(Page0, BsrDmnMattr, out byte[] Mattr, out _, out int MattrLen, out _) &&
                (MattrLen >= 48))
            {
                DeclaredVolumeCount = ReadU16(Mattr, 24);
                BfTag MSetTag = ReadTag(Mattr, 28);
                if (MSetTag.Num != 0)
                    SetDirTag = MSetTag;
            }

            if (FindRecordInPage(Page0, BsrVdAttr, out byte[] Vd, out _, out int VdLen, out _) &&
                (VdLen >= 36))
            {
                uint VdIndex = ReadU16(Vd, 12);
                if (VdIndex != 0)
                    PrimaryVdIndex = VdIndex;
                if (DeclaredVolumeCount == 0)
                    DeclaredVolumeCount = 1;
            }
            else if (DeclaredVolumeCount == 0)
            {
                DeclaredVolumeCount = 1;
            }

            if (OdsVersion >= 4)
            {
                if (!BuildMetaExtentMap(PrimaryVolume, Page0, 0, null, RbmtMap))
                    throw new InvalidOperationException("Cannot build AdvFS RBMT extent map");
                if (!BuildMetaExtentMap(PrimaryVolume, Page0, 4, RbmtMap, BmtMap))
                    throw new InvalidOperationException("Cannot build AdvFS BMT extent map");
            }
            else
            {
                if (!BuildMetaExtentMap(PrimaryVolume, Page0, 0, null, BmtMap))
                    throw new InvalidOperationException("Cannot build AdvFS BMT extent map");
            }

            if (!ReadExtentsFromPrimaryPage(PrimaryVolume, Page0, 2,
                    OdsVersion >= 4 ? RbmtMap : BmtMap, false, 0, BfsdirExtents))
                throw new InvalidOperationException("Cannot read AdvFS BFSDIR extent map");
        }

        private bool ReadExtentsFromPrimaryPage(VolumeInfo PrimaryVol, byte[] PrimaryPage,
            int CellIdx, List<Extent> ChainResolveMap, bool DomainMode, uint PrimaryVd,
            List<Extent> OutExtents)
        {
            OutExtents.Clear();
            var PrimMc = GetMcell(PrimaryPage, CellIdx);
            if (PrimMc == null)
                return false;
            if (!TryFindRecord(PrimaryPage, PrimMc, BsrXtnTs, out byte[] Xr, out int XrLen))
                return false;
            if (XrLen < 76)
            {
                IsComplete = false;
                return false;
            }

            int MapType = ReadI32(Xr, 0);
            bool IsStripe = (MapType == 2) && DomainMode;
            uint SegmentSize = ReadU32(Xr, 24);
            uint ChainMcid = ReadU32(Xr, 8);
            uint PrimVd = DomainMode ? ((PrimaryVd == 0) ? PrimaryVdIndex : PrimaryVd) : 0u;
            uint ChainVd = PrimVd;
            if (DomainMode && (ReadU32(Xr, 4) != 0))
                ChainVd = ReadU32(Xr, 4);

            var Raw = new List<Extent>();
            int xcnt = ReadU16(Xr, 58);
            AddExtentsFromArray(Xr, 60, xcnt, 2, PrimVd, Raw, out _);

            var ColStarts = new List<int>();
            bool FoundShadow = false;
            int Hops = 0;
            while ((ChainMcid != 0) && (Hops < MaxExtentChainHops))
            {
                uint ChainPg = ChainMcid >> 5;
                int ChainCell = (int)(ChainMcid & 31);
                byte[] ChainPage;
                if (DomainMode)
                {
                    if (!ReadBmtPage(ChainVd, ChainPg, out ChainPage))
                    {
                        IsComplete = false;
                        return false;
                    }
                }
                else
                {
                    if (!ResolveMapPage(ChainResolveMap, ChainPg, out uint VolPage))
                    {
                        IsComplete = false;
                        return false;
                    }
                    if (!ReadPageFromVolume(PrimaryVol, VolPage, out ChainPage))
                    {
                        IsComplete = false;
                        return false;
                    }
                }
                var ChainMc = GetMcell(ChainPage, ChainCell);
                if (ChainMc == null)
                {
                    IsComplete = false;
                    return false;
                }
                uint ExtVd = DomainMode ? ChainVd : 0;
                if (TryFindRecord(ChainPage, ChainMc, BsrXtraXtnTs, out byte[] Xtra, out int XtraLen))
                {
                    if (XtraLen < 4)
                    {
                        IsComplete = false;
                        return false;
                    }
                    int xc = ReadU16(Xtra, 2);
                    AddExtentsFromArray(Xtra, 4, xc, 32, ExtVd, Raw, out _);
                }
                else if (TryFindRecord(ChainPage, ChainMc, BsrShadowXtnTs, out byte[] Shadow, out int ShadowLen))
                {
                    if (ShadowLen < 8)
                    {
                        IsComplete = false;
                        return false;
                    }
                    if (!FoundShadow)
                    {
                        Raw.Clear();
                        FoundShadow = true;
                    }
                    if (IsStripe)
                    {
                        if (ColStarts.Count >= 16)
                        {
                            IsComplete = false;
                            return false;
                        }
                        ColStarts.Add(Raw.Count);
                    }
                    int xc = ReadU16(Shadow, 6);
                    AddExtentsFromArray(Shadow, 8, xc, 31, ExtVd, Raw, out _);
                }
                else
                {
                    break;
                }
                if (DomainMode && (ChainMc.NextVdIndex != 0))
                    ChainVd = ChainMc.NextVdIndex;
                ChainMcid = ChainMc.NextMcid;
                Hops++;
            }

            if (IsStripe && (ColStarts.Count >= 2))
            {
                if (SegmentSize == 0)
                {
                    IsComplete = false;
                    return false;
                }
                ColStarts.Add(Raw.Count);
                return StripeInterleave(Raw, ColStarts, SegmentSize, OutExtents);
            }

            OutExtents.AddRange(Raw);
            return true;
        }

        private bool StripeInterleave(List<Extent> Raw, List<int> ColStarts,
            uint SegmentSize, List<Extent> OutExtents)
        {
            int Cols = ColStarts.Count - 1;
            if ((Cols < 1) || (Cols > 16) || (SegmentSize == 0))
                return false;
            ulong Total64 = 0;
            for (int C = 0; C < Cols; C++)
            {
                int Start = ColStarts[C];
                int End = ColStarts[C + 1];
                uint Max = 0;
                for (int I = Start; I < End; I++)
                {
                    uint Cand = (Raw[I].VdBlk == XtntTerm || Raw[I].VdBlk == PermHole)
                        ? Raw[I].BsPage : (Raw[I].BsPage + 1);
                    if (Cand > Max) Max = Cand;
                }
                Total64 += Max;
            }
            if (Total64 > uint.MaxValue)
            {
                IsComplete = false;
                return false;
            }
            uint Total = (uint)Total64;
            uint FPage = 0;
            while (FPage < Total)
            {
                uint Seg = FPage / SegmentSize;
                uint InSeg = FPage % SegmentSize;
                int Col = (int)(Seg % (uint)Cols);
                uint Xm = (Seg / (uint)Cols) * SegmentSize + InSeg;
                int CStart = ColStarts[Col];
                int CCount = ColStarts[Col + 1] - CStart;

                uint Blk = XtntTerm;
                uint Vd = 0;
                uint Run = uint.MaxValue;
                for (int I = 0; I < CCount; I++)
                {
                    Extent E = Raw[CStart + I];
                    if (Xm < E.BsPage)
                        continue;
                    uint End = (I + 1 < CCount) ? Raw[CStart + I + 1].BsPage : uint.MaxValue;
                    if (Xm >= End)
                        continue;
                    Vd = E.VdIndex;
                    Run = End - Xm;
                    if ((E.VdBlk == XtntTerm) || (E.VdBlk == PermHole))
                    {
                        Blk = E.VdBlk;
                    }
                    else
                    {
                        ulong B = (ulong)E.VdBlk + (ulong)(Xm - E.BsPage) * BlocksPerPage;
                        Blk = (B > uint.MaxValue) ? XtntTerm : (uint)B;
                    }
                    break;
                }

                uint N = SegmentSize - InSeg;
                if (Run < N) N = Run;
                if ((Total - FPage) < N) N = Total - FPage;
                if (N == 0) N = 1;

                bool Merged = false;
                if (OutExtents.Count > 0)
                {
                    Extent Prev = OutExtents[OutExtents.Count - 1];
                    bool PrevHole = (Prev.VdBlk == XtntTerm) || (Prev.VdBlk == PermHole);
                    bool CurHole = (Blk == XtntTerm) || (Blk == PermHole);
                    if (PrevHole && CurHole && (Prev.VdBlk == Blk))
                    {
                        Merged = true;
                    }
                    else if (!PrevHole && !CurHole && (Prev.VdIndex == Vd) &&
                        (((ulong)Prev.VdBlk + (ulong)(FPage - Prev.BsPage) * BlocksPerPage) == Blk))
                    {
                        Merged = true;
                    }
                }
                if (!Merged)
                {
                    OutExtents.Add(new Extent { BsPage = FPage, VdBlk = Blk, VdIndex = Vd });
                }
                FPage += N;
            }
            OutExtents.Add(new Extent { BsPage = Total, VdBlk = XtntTerm, VdIndex = 0 });
            return true;
        }

        private bool ReadExtentsViaChainDom(uint VdIndex, uint BmtPageNum, int CellIdx,
            List<Extent> OutExtents)
        {
            uint Vd = (VdIndex == 0) ? PrimaryVdIndex : VdIndex;
            uint Pg = BmtPageNum;
            int Cell = CellIdx;
            for (int Hop = 0; Hop <= MaxChainHops; Hop++)
            {
                if (!ReadBmtPage(Vd, Pg, out byte[] Page))
                    return false;
                var Mc = GetMcell(Page, Cell);
                if (Mc == null)
                {
                    IsComplete = false;
                    return false;
                }
                if (TryFindRecord(Page, Mc, BsrXtnTs, out _, out _))
                {
                    VolumeInfo Vol = GetVolume(Vd);
                    if (Vol == null)
                    {
                        IsComplete = false;
                        return false;
                    }
                    return ReadExtentsFromPrimaryPage(Vol, Page, Cell, null, true, Vd, OutExtents);
                }
                uint Next = Mc.NextMcid;
                if ((Next == 0) || (Hop == MaxChainHops))
                    return false;
                if (Mc.NextVdIndex != 0)
                    Vd = Mc.NextVdIndex;
                Pg = Next >> 5;
                Cell = (int)(Next & 31);
            }
            return false;
        }

        private bool FindXtnTsMcell(uint VdIndex, uint BmtPageNum, int CellIdx,
            out uint XtntVd, out uint XtntPg, out int XtntCell)
        {
            XtntVd = (VdIndex == 0) ? PrimaryVdIndex : VdIndex;
            XtntPg = BmtPageNum;
            XtntCell = CellIdx;
            uint Vd = XtntVd;
            uint Pg = BmtPageNum;
            int Cell = CellIdx;
            for (int Hop = 0; Hop <= MaxChainHops; Hop++)
            {
                if (!ReadBmtPage(Vd, Pg, out byte[] Page))
                    return false;
                var Mc = GetMcell(Page, Cell);
                if (Mc == null)
                {
                    IsComplete = false;
                    return false;
                }
                if (TryFindRecord(Page, Mc, BsrXtnTs, out _, out _))
                {
                    XtntVd = Vd;
                    XtntPg = Pg;
                    XtntCell = Cell;
                    return true;
                }
                uint Next = Mc.NextMcid;
                if ((Next == 0) || (Hop == MaxChainHops))
                    return false;
                if (Mc.NextVdIndex != 0)
                    Vd = Mc.NextVdIndex;
                Pg = Next >> 5;
                Cell = (int)(Next & 31);
            }
            return false;
        }

        private bool ReadDirectoryTagMapEntry(List<Extent> DirExtents, BfTag Tag,
            out uint VdIndex, out uint BmtPageNum, out int CellIdx)
        {
            VdIndex = 0;
            BmtPageNum = 0;
            CellIdx = 0;
            uint TagPage = Tag.Num / TagsPerPage;
            uint TagIdx = Tag.Num % TagsPerPage;
            if (!TryReadExtentsPage(DirExtents, TagPage, out byte[] Page, out bool PermHole))
                return false;
            if (PermHole)
                return false;
            int Off = 16 + (int)TagIdx * 8;
            ushort SeqNo = ReadU16(Page, Off);
            if ((SeqNo & 0x8000) == 0 || SeqNo == 0xFFFF)
                return false;
            VdIndex = ReadU16(Page, Off + 2);
            uint Mcid = ReadU32(Page, Off + 4);
            BmtPageNum = Mcid >> 5;
            CellIdx = (int)(Mcid & 31);
            return true;
        }

        private bool FindTagByBmtScan(BfTag FsTag, uint TargetTagNum,
            out uint VdIndex, out uint BmtPageNum, out int CellIdx)
        {
            VdIndex = PrimaryVdIndex;
            BmtPageNum = 0;
            CellIdx = 0;
            foreach (VolumeInfo Vol in Volumes)
            {
                uint MaxPages = BmtScanPages(Vol.BmtMap);
                for (uint Pg = 0; Pg < MaxPages; Pg++)
                {
                    if (!ReadBmtPage(Vol.VdIndex, Pg, out byte[] Page))
                        continue;
                    for (int C = 0; C < CellsPerPage; C++)
                    {
                        var Mc = GetMcell(Page, C);
                        if ((Mc == null) || (Mc.Tag.Num == 0))
                            continue;
                        if ((Mc.Tag.Num == TargetTagNum) &&
                            (Mc.SetTag.Num == FsTag.Num))
                        {
                            VdIndex = Vol.VdIndex;
                            BmtPageNum = Pg;
                            CellIdx = C;
                            return true;
                        }
                    }
                }
            }
            return false;
        }

        private static uint BmtScanPages(List<Extent> Map)
        {
            uint Max = 0;
            for (int I = 0; I < Map.Count; I++)
            {
                uint Cand;
                if (Map[I].VdBlk == XtntTerm)
                    Cand = Map[I].BsPage;
                else
                    Cand = Map[I].BsPage + ((I + 1 < Map.Count) ? 1u : 64u);
                if (Cand > Max)
                    Max = Cand;
            }
            if (Max > 4096)
                Max = 4096;
            if (Max == 0)
                Max = 16;
            return Max;
        }

        private bool ResolveTagMcell(List<Extent> FsTagExtentsIn, BfTag FsTag,
            BfTag FileTag, out uint VdIndex, out uint BmtPageNum, out int CellIdx)
        {
            VdIndex = 0;
            BmtPageNum = 0;
            CellIdx = 0;
            if (FileTag.Num == 0)
                return false;
            if (ReadDirectoryTagMapEntry(FsTagExtentsIn, FileTag,
                out VdIndex, out BmtPageNum, out CellIdx))
                return true;
            return FindTagByBmtScan(FsTag, FileTag.Num, out VdIndex,
                out BmtPageNum, out CellIdx);
        }

        private bool DirResolveExtents(List<Extent> FsTagExtentsIn, BfTag FsTag,
            BfTag DirTag, out List<Extent> DirExtents,
            out uint PrimVd, out uint PrimPg, out int PrimCell)
        {
            DirExtents = new List<Extent>();
            PrimVd = 0;
            PrimPg = 0;
            PrimCell = 0;
            if (!ResolveTagMcell(FsTagExtentsIn, FsTag, DirTag,
                out uint Vd, out uint Pg, out int Cell))
                return false;
            PrimVd = Vd;
            PrimPg = Pg;
            PrimCell = Cell;
            if (!FindXtnTsMcell(Vd, Pg, Cell, out uint XVd, out uint XPg, out int XCell))
            {
                // A directory with no extent map is treated as empty.
                return true;
            }
            return ReadExtentsViaChainDom(XVd, XPg, XCell, DirExtents);
        }

        private bool ParseFilesetAttr(byte[] Rec, int RecLen, McellInfo Mc, out FilesetInfo Info)
        {
            Info = null;
            if ((Rec == null) || (RecLen < 216))
                return false;
            Info = new FilesetInfo
            {
                Name = ReadCString(Rec, 88, 32),
                DirTag = Mc.Tag,
                NextCloneSetTag = ReadTag(Rec, 24),
                OrigSetTag = ReadTag(Rec, 32),
                State = ReadU16(Rec, 48),
                Flags = ReadU16(Rec, 50),
                CloneId = ReadU32(Rec, 52),
                CloneCnt = ReadU32(Rec, 56),
                FsDev = ReadU32(Rec, 64)
            };
            return true;
        }

        private void EnumerateFilesets()
        {
            Filesets.Clear();
            uint PageCount = ExtentsPageCount(BfsdirExtents);
            if (PageCount > MaxTagDirPages)
                PageCount = MaxTagDirPages;
            for (uint Pg = 0; Pg < PageCount; Pg++)
            {
                if (!TryReadExtentsPage(BfsdirExtents, Pg, out byte[] Page, out bool PermHole))
                    continue;
                if (PermHole)
                    continue;
                uint Start = (Pg == 0) ? 1u : 0u;
                for (uint I = Start; I < TagsPerPage; I++)
                {
                    int Off = 16 + (int)I * 8;
                    ushort SeqNo = ReadU16(Page, Off);
                    if ((SeqNo & 0x8000) == 0)
                        continue;
                    uint Vd = ReadU16(Page, Off + 2);
                    uint Mcid = ReadU32(Page, Off + 4);
                    uint BmtPg = Mcid >> 5;
                    int Cell = (int)(Mcid & 31);
                    if (!ReadBmtPage(Vd, BmtPg, out byte[] BmtPage))
                        continue;
                    var Mc = GetMcell(BmtPage, Cell);
                    if (Mc == null)
                        continue;
                    var CurPage = BmtPage;
                    var CurMc = Mc;
                    uint CurVd = (Vd == 0) ? PrimaryVdIndex : Vd;
                    uint CurPg = BmtPg;
                    int CurCell = Cell;
                    for (int Hop = 0; Hop <= 8; Hop++)
                    {
                        if (TryFindRecord(CurPage, CurMc, BsrBfsAttr, out byte[] Rec, out int RecLen) &&
                            ParseFilesetAttr(Rec, RecLen, CurMc, out FilesetInfo Info))
                        {
                            Filesets.Add(Info);
                            break;
                        }
                        uint Next = CurMc.NextMcid;
                        if ((Next == 0) || (Hop == 8))
                            break;
                        if (CurMc.NextVdIndex != 0)
                            CurVd = CurMc.NextVdIndex;
                        CurPg = Next >> 5;
                        CurCell = (int)(Next & 31);
                        if (!ReadBmtPage(CurVd, CurPg, out CurPage))
                            break;
                        CurMc = GetMcell(CurPage, CurCell);
                        if (CurMc == null)
                            break;
                    }
                }
            }

            if (Filesets.Count == 0)
            {
                // Fallback: scan occupied mcells on BMT page 0 (older V3 images).
                if (ReadBmtPage(PrimaryVdIndex, 0, out byte[] Bmt0))
                {
                    for (int C = 0; C < CellsPerPage; C++)
                    {
                        var Mc = GetMcell(Bmt0, C);
                        if (Mc == null)
                            continue;
                        if (TryFindRecord(Bmt0, Mc, BsrBfsAttr, out byte[] Rec, out int RecLen) &&
                            ParseFilesetAttr(Rec, RecLen, Mc, out FilesetInfo Info))
                            Filesets.Add(Info);
                    }
                }
            }
            if (Filesets.Count == 0)
                throw new InvalidOperationException("No AdvFS filesets found");
        }

        private void SelectFileset(string Name)
        {
            SelectedFileset = null;
            if (!String.IsNullOrEmpty(Name))
            {
                foreach (var F in Filesets)
                    if (String.Equals(F.Name, Name, StringComparison.Ordinal))
                    {
                        SelectedFileset = F;
                        break;
                    }
                if (SelectedFileset == null)
                    throw new InvalidOperationException("AdvFS fileset not found: " + Name);
                return;
            }
            foreach (var F in Filesets)
                if (F.CloneId == 0)
                {
                    SelectedFileset = F;
                    return;
                }
            SelectedFileset = Filesets[0];
        }

        private bool ResolveFilesetTagExtents(BfTag FsDirTag, out List<Extent> Extents)
        {
            Extents = null;
            if (FilesetTagExtentCache.TryGetValue(FsDirTag.Num, out Extents))
                return true;
            if (!ReadDirectoryTagMapEntry(BfsdirExtents, FsDirTag,
                out uint Vd, out uint BmtPg, out int Cell))
                return false;
            var Result = new List<Extent>();
            if (!ReadExtentsViaChainDom(Vd, BmtPg, Cell, Result))
                return false;
            FilesetTagExtentCache[FsDirTag.Num] = Result;
            Extents = Result;
            return true;
        }

        private static uint ExtentsPageCount(List<Extent> Extents)
        {
            uint Max = 0;
            if (Extents == null)
                return 0;
            foreach (var E in Extents)
            {
                uint Cand;
                if ((E.VdBlk == XtntTerm) || (E.VdBlk == PermHole))
                    Cand = E.BsPage;
                else
                    Cand = E.BsPage + 1;
                if (Cand > Max)
                    Max = Cand;
            }
            return Max;
        }

        private bool TryReadExtentsPage(List<Extent> Extents, uint PageNum,
            out byte[] Buf, out bool PermHoleOut)
        {
            Buf = null;
            PermHoleOut = false;
            if ((Extents == null) || (Extents.Count == 0))
                return false;
            int Found = -1;
            for (int I = 0; I < Extents.Count; I++)
            {
                if (PageNum < Extents[I].BsPage)
                    continue;
                if (I + 1 < Extents.Count)
                {
                    if (PageNum < Extents[I + 1].BsPage)
                    {
                        Found = I;
                        break;
                    }
                }
                else
                {
                    if ((Extents[I].VdBlk == XtntTerm) || (Extents[I].VdBlk == PermHole))
                        break;
                    Found = I;
                    break;
                }
            }
            if (Found < 0)
                return false;
            uint Blk = Extents[Found].VdBlk;
            Buf = new byte[PageSize];
            if ((Blk == PermHole) || (Blk == 0))
            {
                PermHoleOut = true;
                return true;
            }
            if (Blk == XtntTerm)
                return true; // sparse hole: zero page, no perm hole
            uint Vd = Extents[Found].VdIndex;
            VolumeInfo Vol = GetVolume(Vd);
            if (Vol == null)
            {
                IsComplete = false;
                return false;
            }
            long DiskBlock = (long)Blk + (long)(PageNum - Extents[Found].BsPage) * BlocksPerPage;
            if ((DiskBlock < 0) || (DiskBlock > uint.MaxValue))
            {
                IsComplete = false;
                return false;
            }
            uint VolPage = (uint)(DiskBlock / BlocksPerPage);
            if (!ReadPageFromVolume(Vol, VolPage, out byte[] Page))
            {
                IsComplete = false;
                return false;
            }
            Buffer.BlockCopy(Page, 0, Buf, 0, PageSize);
            return true;
        }

        private bool TryReadExtentsPageEx(List<Extent> Extents, uint PageNum,
            out byte[] Buf, out bool PermHoleOut, out bool NotFound)
        {
            NotFound = false;
            PermHoleOut = false;
            Buf = null;
            if ((Extents == null) || (Extents.Count == 0))
            {
                NotFound = true;
                return false;
            }
            int Found = -1;
            for (int I = 0; I < Extents.Count; I++)
            {
                if (PageNum < Extents[I].BsPage)
                    continue;
                if (I + 1 < Extents.Count)
                {
                    if (PageNum < Extents[I + 1].BsPage)
                    {
                        Found = I;
                        break;
                    }
                }
                else
                {
                    if ((Extents[I].VdBlk == XtntTerm) || (Extents[I].VdBlk == PermHole))
                        break;
                    Found = I;
                    break;
                }
            }
            if (Found < 0)
            {
                NotFound = true;
                return false;
            }
            uint Blk = Extents[Found].VdBlk;
            Buf = new byte[PageSize];
            if ((Blk == PermHole) || (Blk == 0))
            {
                PermHoleOut = true;
                return true;
            }
            if (Blk == XtntTerm)
                return true;
            uint Vd = Extents[Found].VdIndex;
            VolumeInfo Vol = GetVolume(Vd);
            if (Vol == null)
            {
                IsComplete = false;
                return false;
            }
            long DiskBlock = (long)Blk + (long)(PageNum - Extents[Found].BsPage) * BlocksPerPage;
            if ((DiskBlock < 0) || (DiskBlock > uint.MaxValue))
            {
                IsComplete = false;
                return false;
            }
            uint VolPage = (uint)(DiskBlock / BlocksPerPage);
            if (!ReadPageFromVolume(Vol, VolPage, out byte[] Page))
            {
                IsComplete = false;
                return false;
            }
            Buffer.BlockCopy(Page, 0, Buf, 0, PageSize);
            return true;
        }

        private bool FindRecordInTagChain(List<Extent> FsTagExtentsIn, BfTag FsTag,
            BfTag FileTag, byte RecType, out byte[] Rec, out int RecLen)
        {
            Rec = null;
            RecLen = 0;
            if (!ResolveTagMcell(FsTagExtentsIn, FsTag, FileTag,
                out uint Vd, out uint Pg, out int Cell))
                return false;
            uint CurVd = Vd;
            uint CurPg = Pg;
            int CurCell = Cell;
            for (int Hop = 0; Hop <= MaxChainHops; Hop++)
            {
                if (!ReadBmtPage(CurVd, CurPg, out byte[] Page))
                    return false;
                var Mc = GetMcell(Page, CurCell);
                if (Mc == null)
                {
                    IsComplete = false;
                    return false;
                }
                if (TryFindRecord(Page, Mc, RecType, out Rec, out RecLen))
                    return true;
                uint Next = Mc.NextMcid;
                if ((Next == 0) || (Hop == MaxChainHops))
                    return false;
                if (Mc.NextVdIndex != 0)
                    CurVd = Mc.NextVdIndex;
                CurPg = Next >> 5;
                CurCell = (int)(Next & 31);
            }
            return false;
        }

        private StatInfo ReadStat(BfTag Tag)
        {
            if (!FindRecordInTagChain(FsTagExtents, SelectedFileset.DirTag, Tag,
                BmtrFsStat, out byte[] Rec, out int RecLen))
                return null;
            if (RecLen < 88)
                return null;
            return new StatInfo
            {
                Ino = ReadTag(Rec, 0),
                Mode = ReadU32(Rec, 8),
                Dev = ReadU32(Rec, 12),
                Uid = ReadU32(Rec, 16),
                Gid = ReadU32(Rec, 20),
                Size = ReadU64(Rec, 24),
                AtimeSec = ReadI32(Rec, 32),
                Uatime = ReadI32(Rec, 36),
                MtimeSec = ReadI32(Rec, 40),
                Umtime = ReadI32(Rec, 44),
                CtimeSec = ReadI32(Rec, 48),
                Uctime = ReadI32(Rec, 52),
                Flags = ReadU32(Rec, 56),
                DirTag = ReadTag(Rec, 60),
                FragSlot = ReadU32(Rec, 68),
                FragType = ReadU32(Rec, 72),
                Nlink = ReadU32(Rec, 76),
                FragPageOffset = ReadU32(Rec, 80)
            };
        }

        private bool InitializeCloneFallback()
        {
            if (CloneFallbackInitialized)
                return CloneFallbackReady;
            CloneFallbackInitialized = true;
            CloneFallbackReady = false;
            if ((SelectedFileset == null) || (SelectedFileset.CloneId == 0) ||
                (SelectedFileset.OrigSetTag.Num == 0))
                return false;
            if (!ResolveFilesetTagExtents(SelectedFileset.OrigSetTag, out CloneFsTagExtents))
                return false;
            CloneFallbackReady = true;
            return true;
        }

        private bool DirResolveExtentsCloneAware(BfTag FsTag, List<Extent> FsExtentsIn,
            BfTag DirTag, out List<Extent> DirExtents, out bool OrigOk,
            out List<Extent> OrigDirExtents)
        {
            OrigOk = false;
            OrigDirExtents = null;
            if (!DirResolveExtents(FsExtentsIn, FsTag, DirTag, out DirExtents,
                out _, out _, out _))
                return false;
            if ((SelectedFileset != null) && (SelectedFileset.CloneId != 0) &&
                (SelectedFileset.OrigSetTag.Num != 0) && InitializeCloneFallback())
            {
                if (DirResolveExtents(CloneFsTagExtents, SelectedFileset.OrigSetTag, DirTag,
                    out List<Extent> Orig, out _, out _, out _))
                {
                    OrigDirExtents = Orig;
                    OrigOk = true;
                }
            }
            return true;
        }

        private bool ReadDirectoryEntries(BfTag DirTag, out List<DirEntryInfo> Entries)
        {
            Entries = new List<DirEntryInfo>();
            if (!DirResolveExtentsCloneAware(SelectedFileset.DirTag, FsTagExtents,
                DirTag, out List<Extent> DirExtents, out bool OrigOk,
                out List<Extent> OrigDirExtents))
                return false;

            uint MaxPage;
            uint ClonePages = ExtentsPageCount(DirExtents);
            if (OrigOk)
            {
                uint OrigPages = ExtentsPageCount(OrigDirExtents);
                if (ClonePages > MaxDirPages)
                    MaxPage = OrigPages;
                else
                    MaxPage = Math.Max(ClonePages, OrigPages);
            }
            else
            {
                MaxPage = ClonePages;
            }
            if (MaxPage > MaxDirPages)
                MaxPage = MaxDirPages;

            for (uint Pg = 0; Pg < MaxPage; Pg++)
            {
                bool HavePage = false;
                byte[] PageBuf = null;
                if (DirExtents.Count > 0)
                {
                    bool Ok = TryReadExtentsPageEx(DirExtents, Pg,
                        out PageBuf, out bool PermHole, out bool NotFound);
                    if (Ok && !PermHole)
                        HavePage = true;
                    else if (!Ok && !NotFound && !PermHole)
                        return false;
                    if (Ok && PermHole)
                        HavePage = false;
                }
                if (!HavePage && OrigOk)
                {
                    bool Ok = TryReadExtentsPageEx(OrigDirExtents, Pg,
                        out PageBuf, out bool PermHole, out bool NotFound);
                    if (Ok && !PermHole)
                        HavePage = true;
                    else if (!Ok && !NotFound && !PermHole)
                        return false;
                }
                if (!HavePage || (PageBuf == null))
                    continue;

                for (int Blk = 0; Blk < BlocksPerPage; Blk++)
                {
                    int BaseOff = Blk * BlockSize;
                    int Off = 0;
                    while (Off + 8 <= BlockSize)
                    {
                        int P = BaseOff + Off;
                        uint TagNum = ReadU32(PageBuf, P);
                        ushort EntrySize = ReadU16(PageBuf, P + 4);
                        ushort NameCount = ReadU16(PageBuf, P + 6);
                        if (EntrySize == 0)
                            break;
                        if (EntrySize < 8)
                            break;
                        if (Off + EntrySize > BlockSize)
                            break;
                        if (TagNum != 0)
                        {
                            if ((NameCount > 0) && (EntrySize >= 20) &&
                                (8 + NameCount + 8 <= EntrySize))
                            {
                                BfTag Trailing = ReadTag(PageBuf, P + EntrySize - 8);
                                if (Trailing.Num != 0)
                                {
                                    int CopyLen = Math.Min((int)NameCount, 255);
                                    string Name = DecodeCString(PageBuf, P + 8, CopyLen);
                                    if ((Name.Length > 0) && (Name != ".") && (Name != ".."))
                                        Entries.Add(new DirEntryInfo { Name = Name, Tag = Trailing });
                                }
                            }
                        }
                        Off += EntrySize;
                    }
                }
            }
            return true;
        }

        private static string DecodeCString(byte[] B, int O, int MaxLen)
        {
            int Len = 0;
            while ((Len < MaxLen) && (B[O + Len] != 0))
                Len++;
            if (Len == 0)
                return "";
            try
            {
                return Encoding.UTF8.GetString(B, O, Len);
            }
            catch
            {
                var Sb = new StringBuilder(Len);
                for (int I = 0; I < Len; I++)
                    Sb.Append((char)B[O + I]);
                return Sb.ToString();
            }
        }

        private static string ReadCString(byte[] B, int O, int MaxLen) =>
            DecodeCString(B, O, MaxLen);

        private static string NormalizePath(string Path)
        {
            if (String.IsNullOrEmpty(Path) || (Path == "/"))
                return "";
            return Path.Replace('\\', '/').Trim('/');
        }

        private bool ResolvePath(string Path, out BfTag Tag)
        {
            Tag = RootTag;
            string Norm = NormalizePath(Path);
            if (Norm.Length == 0)
                return true;
            string[] Parts = Norm.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            BfTag Cur = RootTag;
            for (int I = 0; I < Parts.Length; I++)
            {
                if (!ReadDirectoryEntries(Cur, out List<DirEntryInfo> Entries))
                    return false;
                DirEntryInfo Found = null;
                foreach (var E in Entries)
                    if (String.Equals(E.Name, Parts[I], StringComparison.Ordinal))
                    {
                        Found = E;
                        break;
                    }
                if (Found == null)
                    return false;
                Cur = Found.Tag;
                if (I + 1 < Parts.Length)
                {
                    StatInfo St = ReadStat(Cur);
                    if ((St == null) || ((St.Mode & ModeMask) != ModeDir))
                        return false;
                }
            }
            Tag = Cur;
            return true;
        }

        private bool CopyBitfileBytes(List<Extent> Extents, long ByteOff,
            byte[] Dst, int DstOff, long Len)
        {
            byte[] PageBuf = new byte[PageSize];
            while (Len > 0)
            {
                uint Pg = (uint)(ByteOff / PageSize);
                int InPg = (int)(ByteOff % PageSize);
                int Chunk = (int)Math.Min(PageSize - InPg, Len);
                Array.Clear(PageBuf, 0, PageSize);
                bool Ok = TryReadExtentsPageEx(Extents, Pg, out byte[] ReadBuf,
                    out bool PermHole, out bool NotFound);
                if (Ok && !PermHole && (ReadBuf != null))
                    Buffer.BlockCopy(ReadBuf, 0, PageBuf, 0, PageSize);
                else if (!Ok && !NotFound && !PermHole)
                    return false;
                Buffer.BlockCopy(PageBuf, InPg, Dst, DstOff, Chunk);
                ByteOff += Chunk;
                DstOff += Chunk;
                Len -= Chunk;
            }
            return true;
        }

        private bool ReadFragmentTail(StatInfo St, byte[] Dst, ulong Size)
        {
            ulong FragOff = (ulong)St.FragPageOffset * PageSize;
            if (FragOff >= Size)
            {
                IsComplete = false;
                return false;
            }
            ulong FragLen = Size - FragOff;
            if (FragLen > (ulong)St.FragType * MaxFragSlotSize)
            {
                IsComplete = false;
                return false;
            }
            BfTag FragTag = new BfTag { Num = FragFileTagNum, Seq = 0 };
            if (!ResolveTagMcell(FsTagExtents, SelectedFileset.DirTag, FragTag,
                out uint Vd, out uint Pg, out int Cell))
                return false;
            if (!FindXtnTsMcell(Vd, Pg, Cell, out uint XVd, out uint XPg, out int XCell))
                return false;
            var FragExtents = new List<Extent>();
            if (!ReadExtentsViaChainDom(XVd, XPg, XCell, FragExtents))
                return false;
            ulong SlotOff = (ulong)St.FragSlot * MaxFragSlotSize;
            if ((FragOff > int.MaxValue) || (FragLen > int.MaxValue))
                return false;
            return CopyBitfileBytes(FragExtents, (long)SlotOff, Dst,
                (int)FragOff, (long)FragLen);
        }

        private byte[] ReadFileData(BfTag FsTag, List<Extent> FsTagExtentsIn, BfTag FileTag,
            StatInfo St, bool AllowCloneFallback)
        {
            if (St == null)
                return null;
            if (St.Size > int.MaxValue)
            {
                IsComplete = false;
                return null;
            }
            int Size = (int)St.Size;
            byte[] Buf = new byte[Size];
            if (Size == 0)
                return Buf;

            if (!ResolveTagMcell(FsTagExtentsIn, FsTag, FileTag,
                out uint Vd, out uint Pg, out int Cell))
                return null;

            if (St.FragType == 0)
            {
                if (FindRecordInTagChain(FsTagExtentsIn, FsTag, FileTag,
                    BmtrFsData, out byte[] Inline, out int InlineLen))
                {
                    int Copy = Math.Min(InlineLen, Size);
                    if (Copy > 0)
                        Buffer.BlockCopy(Inline, 0, Buf, 0, Copy);
                    return Buf;
                }
            }

            var Extents = new List<Extent>();
            bool HasExtents = FindXtnTsMcell(Vd, Pg, Cell,
                out uint XVd, out uint XPg, out int XCell);
            if (HasExtents)
            {
                if (!ReadExtentsViaChainDom(XVd, XPg, XCell, Extents))
                    return null;
            }

            if (HasExtents && Extents.Count > 0)
            {
                ulong MappedLen = (ulong)ExtentsPageCount(Extents) * PageSize;
                if (MappedLen > St.Size)
                    MappedLen = St.Size;
                uint Pages = (uint)((MappedLen + PageSize - 1) / PageSize);
                for (uint Page = 0; Page < Pages; Page++)
                {
                    byte[] PageBuf = new byte[PageSize];
                    bool PermHole = false;
                    bool Ok = TryReadExtentsPageEx(Extents, Page,
                        out byte[] ReadBuf, out PermHole, out bool NotFound);
                    if (Ok && !PermHole && (ReadBuf != null))
                    {
                        Buffer.BlockCopy(ReadBuf, 0, PageBuf, 0, PageSize);
                    }
                    else if (!Ok && !NotFound && !PermHole)
                    {
                        return null;
                    }
                    else if (PermHole)
                    {
                        if (AllowCloneFallback && (SelectedFileset.CloneId != 0) &&
                            InitializeCloneFallback())
                        {
                            if (!ReadCloneFallbackPage(FsTag, FileTag, Page, PageBuf))
                            {
                                // best effort: leave zero-filled
                                Array.Clear(PageBuf, 0, PageSize);
                            }
                        }
                    }

                    long Off = (long)Page * PageSize;
                    if (Off >= (long)St.Size)
                        break;
                    int Copy = (int)Math.Min((ulong)PageSize, St.Size - (ulong)Off);
                    Buffer.BlockCopy(PageBuf, 0, Buf, (int)Off, Copy);
                }
            }

            if (St.FragType != 0)
            {
                if (!ReadFragmentTail(St, Buf, St.Size))
                    return null;
            }
            return Buf;
        }

        private readonly Dictionary<uint, List<Extent>> CloneFileExtentCache = new Dictionary<uint, List<Extent>>();

        private bool ReadCloneFallbackPage(BfTag FsTag, BfTag FileTag, uint Page, byte[] PageBuf)
        {
            if (!CloneFallbackInitialized)
                InitializeCloneFallback();
            if (!CloneFallbackReady || (CloneFsTagExtents == null))
                return false;

            List<Extent> OrigExtents = null;
            if (!CloneFileExtentCache.TryGetValue(FileTag.Num, out OrigExtents))
            {
                if (!ResolveTagMcell(CloneFsTagExtents, SelectedFileset.OrigSetTag, FileTag,
                    out uint Vd, out uint Pg, out int Cell))
                    return false;
                if (!FindXtnTsMcell(Vd, Pg, Cell, out uint XVd, out uint XPg, out int XCell))
                    return false;
                var Ex = new List<Extent>();
                if (!ReadExtentsViaChainDom(XVd, XPg, XCell, Ex))
                    return false;
                OrigExtents = Ex;
                CloneFileExtentCache[FileTag.Num] = OrigExtents;
            }
            bool Ok = TryReadExtentsPageEx(OrigExtents, Page,
                out byte[] ReadBuf, out bool OrigHole, out bool NotFound);
            if (!Ok || OrigHole || (ReadBuf == null))
                return false;
            Buffer.BlockCopy(ReadBuf, 0, PageBuf, 0, PageSize);
            return true;
        }

        private static FilesystemItemType ModeToType(uint Mode)
        {
            switch (Mode & ModeMask)
            {
                case ModeDir: return FilesystemItemType.Directory;
                case ModeReg: return FilesystemItemType.File;
                case ModeLink: return FilesystemItemType.SymLink;
                case ModeChar: return FilesystemItemType.Character;
                case ModeBlock: return FilesystemItemType.Block;
                case ModeFifo: return FilesystemItemType.Fifo;
                case ModeSocket: return FilesystemItemType.Socket;
                default: return FilesystemItemType.File;
            }
        }

        private static DateTime UnixTime(int Sec, int Usec)
        {
            if (Sec <= 0)
                return DateTime.MinValue;
            try
            {
                DateTime BaseTime = DateTimeOffset.FromUnixTimeSeconds(Sec).UtcDateTime;
                long Us = Usec;
                if (Us < 0)
                    Us = 0;
                return BaseTime.AddTicks((Us % 1000000) * 10);
            }
            catch
            {
                return DateTime.MinValue;
            }
        }

        public byte[] Read(string Path)
        {
            if (!ResolvePath(Path, out BfTag Tag))
                return null;
            StatInfo St = ReadStat(Tag);
            if (St == null)
                return null;
            if ((St.Mode & ModeMask) == ModeDir)
                return null;
            return ReadFileData(SelectedFileset.DirTag, FsTagExtents, Tag, St, true);
        }

        public string ReadLink(string Path)
        {
            if (!ResolvePath(Path, out BfTag Tag))
                return null;
            StatInfo St = ReadStat(Tag);
            if ((St == null) || ((St.Mode & ModeMask) != ModeLink))
                return null;
            byte[] Data = ReadFileData(SelectedFileset.DirTag, FsTagExtents, Tag, St, true);
            if (Data == null)
                return null;
            int Len = Data.Length;
            while ((Len > 0) && (Data[Len - 1] == 0))
                Len--;
            return Encoding.UTF8.GetString(Data, 0, Len);
        }

        public DeviceInfo ReadDevice(string Path)
        {
            if (!ResolvePath(Path, out BfTag Tag))
                return null;
            StatInfo St = ReadStat(Tag);
            if (St == null)
                return null;
            uint Type = St.Mode & ModeMask;
            if ((Type != ModeChar) && (Type != ModeBlock))
                return null;
            uint Rdev = St.Dev;
            return new DeviceInfo((Rdev >> 8) & 0xFFFFFFu, Rdev & 0xFFu);
        }

        private List<FileRange> GetSparseRanges(BfTag FileTag, ulong Size)
        {
            var Result = new List<FileRange>();
            if (Size == 0)
                return Result;
            if (!ResolveTagMcell(FsTagExtents, SelectedFileset.DirTag, FileTag,
                out uint Vd, out uint Pg, out int Cell))
                return Result;
            if (!FindXtnTsMcell(Vd, Pg, Cell, out uint XVd, out uint XPg, out int XCell))
                return Result;
            var Ext = new List<Extent>();
            if (!ReadExtentsViaChainDom(XVd, XPg, XCell, Ext))
                return Result;
            for (int I = 0; (I + 1) < Ext.Count; I++)
            {
                if ((Ext[I].VdBlk != XtntTerm) && (Ext[I].VdBlk != PermHole))
                    continue;
                long Start = (long)Ext[I].BsPage * PageSize;
                long End = Math.Min((long)Ext[I + 1].BsPage * PageSize, (long)Size);
                if (End > Start)
                    FileRangeUtil.AddRange(Result, Start, End, FileRangeKind.Hole, (long)Size);
            }
            return Result;
        }

        public FilesystemEntry[] ReadDir(string Path)
        {
            if (!ResolvePath(Path, out BfTag Tag))
                return Array.Empty<FilesystemEntry>();
            StatInfo DirSt = ReadStat(Tag);
            if ((DirSt != null) && ((DirSt.Mode & ModeMask) != ModeDir))
                return Array.Empty<FilesystemEntry>();
            if (!ReadDirectoryEntries(Tag, out List<DirEntryInfo> Entries))
                return Array.Empty<FilesystemEntry>();

            string NormPath = NormalizePath(Path);
            var Result = new List<FilesystemEntry>(Entries.Count);
            foreach (var E in Entries)
            {
                StatInfo St = ReadStat(E.Tag);
                uint TypeBits;
                uint Mode;
                uint Uid = 0;
                uint Gid = 0;
                ulong Size = 0;
                uint Nlink = 1;
                DateTime Modified = DateTime.MinValue;
                if (St != null)
                {
                    TypeBits = St.Mode & ModeMask;
                    Mode = St.Mode & 0xFFF;
                    Uid = St.Uid;
                    Gid = St.Gid;
                    Size = St.Size;
                    Nlink = St.Nlink;
                    Modified = UnixTime(St.MtimeSec, St.Umtime);
                }
                else
                {
                    if ((E.Tag.Num == RootTagNum) || DirectoryHasEntries(E.Tag))
                    {
                        TypeBits = ModeDir;
                        Mode = 0x1ED;
                        Nlink = 2;
                    }
                    else
                    {
                        TypeBits = ModeReg;
                        Mode = 0x1A4;
                        Nlink = 1;
                    }
                }
                FilesystemItemType Type;
                switch (TypeBits)
                {
                    case ModeDir: Type = FilesystemItemType.Directory; break;
                    case ModeReg: Type = FilesystemItemType.File; break;
                    case ModeLink: Type = FilesystemItemType.SymLink; break;
                    case ModeChar: Type = FilesystemItemType.Character; break;
                    case ModeBlock: Type = FilesystemItemType.Block; break;
                    case ModeFifo: Type = FilesystemItemType.Fifo; break;
                    case ModeSocket: Type = FilesystemItemType.Socket; break;
                    default: Type = FilesystemItemType.File; break;
                }
                string Full = (NormPath.Length == 0) ? E.Name : NormPath + "/" + E.Name;
                uint EntrySize = (Type == FilesystemItemType.Directory)
                    ? 0u : (uint)Math.Min(Size, uint.MaxValue);
                var Entry = new FilesystemEntry(Type, Full, Uid, Gid, Mode, EntrySize)
                {
                    Modified = Modified,
                    Created = DateTime.MinValue,
                    InodeId = E.Tag.Num,
                    LinkCount = (Nlink == 0) ? 1u : Nlink
                };
                if (Type == FilesystemItemType.File)
                {
                    var Ranges = GetSparseRanges(E.Tag, Size);
                    if (Ranges.Count > 0)
                        Entry.FileRanges.AddRange(Ranges);
                }
                Result.Add(Entry);
            }
            return Result.ToArray();
        }

        private bool DirectoryHasEntries(BfTag Tag)
        {
            if (!ReadDirectoryEntries(Tag, out List<DirEntryInfo> Entries))
                return false;
            return Entries.Count > 0;
        }

        public bool HasInlineData(string Path)
        {
            if (!ResolvePath(Path, out BfTag Tag))
                return false;
            return FindRecordInTagChain(FsTagExtents, SelectedFileset.DirTag, Tag,
                BmtrFsData, out _, out _);
        }

        public bool TryGetFragInfo(string Path, out uint Slot, out uint Type, out uint PageOffset)
        {
            Slot = 0;
            Type = 0;
            PageOffset = 0;
            if (!ResolvePath(Path, out BfTag Tag))
                return false;
            if (!FindRecordInTagChain(FsTagExtents, SelectedFileset.DirTag, Tag,
                BmtrFsStat, out byte[] Rec, out int RecLen) || (RecLen < 84))
                return false;
            Slot = ReadU32(Rec, 68);
            Type = ReadU32(Rec, 72);
            PageOffset = ReadU32(Rec, 80);
            return true;
        }

        public bool TryGetRootFsItem(out uint User, out uint Group, out uint Mode)
        {
            User = RootStat?.Uid ?? 0;
            Group = RootStat?.Gid ?? 0;
            Mode = (RootStat != null) ? (RootStat.Mode & 0xFFF) : 0x1EDu;
            return true;
        }

        public string GetDirectoryIdentity(string Path)
        {
            if (!ResolvePath(Path, out BfTag Tag))
                return null;
            StatInfo St = ReadStat(Tag);
            if ((St != null) && ((St.Mode & ModeMask) != ModeDir))
                return null;
            if ((St == null) && !DirectoryHasEntries(Tag) && (Tag.Num != RootTagNum))
                return null;
            return "advfs:" + SelectedFileset.DirTag.Num + ":" + Tag.Num + ":" + Tag.Seq;
        }
    }
}
