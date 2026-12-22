using System;
using System.Collections.Generic;
using System.Text;
using NyaFs.Filesystem.Universal;

namespace NyaFsMcuFs
{
    /// <summary>
    /// Apache Mynewt NFFS builder. Creates a fresh version-1 NFFS volume with
    /// the same layout as nffs_format/nffs_write: contiguous equal areas (the
    /// scratch area is the first area when all are equal), 24-byte area
    /// headers, sequential inode/block records with CRC-16/CCITT-FALSE, and
    /// per-file inode sequence updates after each appended block.
    /// </summary>
    public sealed class NffsBuilder : IFilesystemBuilder
    {
        private const int DefaultAreaSizeStep = 4096;
        private const int MinimumAutoAreaSize = 8192;
        private const int MinimumAreaSize = 256;
        public const int MinAreas = 2;
        public const int MaxAreas = 64;

        private sealed class Node
        {
            public string Name;
            public byte[] NameBytes;
            public bool IsDirectory;
            public byte[] Content = Array.Empty<byte>();
            public uint Id;
            public bool IdAssigned;
            public List<Node> Children = new List<Node>();
        }

        private sealed class Placement
        {
            public int Offset;
            public byte[] Record;
        }

        private readonly long TargetSize;
        private readonly int AreaCount;
        private readonly Node Root = new Node { Name = "", IsDirectory = true };
        private readonly Node LostFound = new Node { Name = "lost+found", IsDirectory = true };
        private string Error;

        public NffsBuilder(long Size = 0, int Areas = 4)
        {
            TargetSize = Size;
            AreaCount = Areas;
            LostFound.NameBytes = Encoding.UTF8.GetBytes("lost+found");
            Root.Children.Add(LostFound);
        }

        private void Fail(string Message)
        {
            if (Error == null)
                Error = Message;
        }

        private static string Normalize(string Path)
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

        public static string[] SplitPath(string Path)
        {
            string P = Normalize(Path);
            if (P.Length == 0)
                return Array.Empty<string>();
            return P.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
        }

        public static bool TryEncodeName(string Name, out byte[] Bytes, out string Error)
        {
            Bytes = null;
            Error = null;
            if (string.IsNullOrEmpty(Name))
            {
                Error = "empty NFFS name";
                return false;
            }
            if ((Name == ".") || (Name == ".."))
            {
                Error = $"invalid NFFS name '{Name}'";
                return false;
            }
            if (Name.IndexOf('\0') >= 0 || Name.IndexOf('/') >= 0)
            {
                Error = $"NFFS name '{Name}' contains a forbidden character";
                return false;
            }
            Bytes = Encoding.UTF8.GetBytes(Name);
            if ((Bytes.Length == 0) || (Bytes.Length > NffsImage.MaxNameLength))
            {
                Error = $"NFFS name '{Name}' is too long (max {NffsImage.MaxNameLength} bytes)";
                return false;
            }
            return true;
        }

        public static bool ValidatePath(string Path, out string Error)
        {
            Error = null;
            foreach (var Part in SplitPath(Path))
            {
                if (!TryEncodeName(Part, out _, out Error))
                    return false;
            }
            return true;
        }

        public void Directory(string Path, uint User, uint Group, uint Mode)
        {
            var Parts = SplitPath(Path);
            if (Parts.Length == 0)
                return;
            Node Parent = Root;
            foreach (var Part in Parts)
            {
                if (!TryEncodeName(Part, out byte[] Bytes, out string Err))
                {
                    Fail(Err);
                    return;
                }
                Node Child = Find(Parent, Part);
                if (Child == null)
                {
                    Child = new Node { Name = Part, NameBytes = Bytes, IsDirectory = true };
                    Parent.Children.Add(Child);
                }
                else if (!Child.IsDirectory)
                {
                    Fail($"path '{Path}' conflicts with a file");
                    return;
                }
                Parent = Child;
            }
        }

        public void File(string Path, byte[] Content, uint User, uint Group, uint Mode)
        {
            var Parts = SplitPath(Path);
            if (Parts.Length == 0)
                return;
            Node Parent = Root;
            for (int I = 0; I < Parts.Length - 1; I++)
            {
                var Part = Parts[I];
                if (!TryEncodeName(Part, out byte[] Bytes, out string Err))
                {
                    Fail(Err);
                    return;
                }
                Node Child = Find(Parent, Part);
                if (Child == null)
                {
                    Child = new Node { Name = Part, NameBytes = Bytes, IsDirectory = true };
                    Parent.Children.Add(Child);
                }
                else if (!Child.IsDirectory)
                {
                    Fail($"path '{Path}' conflicts with a file");
                    return;
                }
                Parent = Child;
            }

            string Name = Parts[Parts.Length - 1];
            if (!TryEncodeName(Name, out byte[] NameBytes, out string NameError))
            {
                Fail(NameError);
                return;
            }
            if (Find(Parent, Name) != null)
            {
                Fail($"duplicate NFFS path '{Normalize(Path)}'");
                return;
            }
            Parent.Children.Add(new Node
            {
                Name = Name,
                NameBytes = NameBytes,
                IsDirectory = false,
                Content = Content ?? Array.Empty<byte>()
            });
        }

        public void SymLink(string Path, string Target, uint User, uint Group, uint Mode) =>
            Fail("nffs does not support symlinks");
        public void Block(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) =>
            Fail("nffs does not support block devices");
        public void Char(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) =>
            Fail("nffs does not support character devices");
        public void Fifo(string Path, uint User, uint Group, uint Mode) =>
            Fail("nffs does not support fifos");
        public void Socket(string Path, uint User, uint Group, uint Mode) =>
            Fail("nffs does not support sockets");

        private static Node Find(Node Parent, string Name)
        {
            foreach (var Child in Parent.Children)
                if (Child.Name == Name)
                    return Child;
            return null;
        }

        private static int CompareNames(Node A, Node B)
        {
            byte[] X = A.NameBytes, Y = B.NameBytes;
            int Len = Math.Min(X.Length, Y.Length);
            for (int I = 0; I < Len; I++)
                if (X[I] != Y[I])
                    return X[I] < Y[I] ? -1 : 1;
            return X.Length.CompareTo(Y.Length);
        }

        private void AssignIds()
        {
            Root.Id = 0;
            Root.IdAssigned = true;
            LostFound.Id = 1;
            LostFound.IdAssigned = true;
            uint NextDir = 2;
            uint NextFile = NffsImage.DirIdLimit;

            void Visit(Node Dir)
            {
                Dir.Children.Sort(CompareNames);
                foreach (var Child in Dir.Children)
                {
                    if (Child == LostFound)
                    {
                        Visit(Child);
                        continue;
                    }
                    if (Child.IsDirectory)
                    {
                        if (NextDir >= NffsImage.DirIdLimit)
                            throw new InvalidOperationException("too many directories for NFFS ID space");
                        Child.Id = NextDir++;
                        Child.IdAssigned = true;
                        Visit(Child);
                    }
                    else
                    {
                        if (NextFile >= NffsImage.FileIdLimit)
                            throw new InvalidOperationException("too many files for NFFS ID space");
                        Child.Id = NextFile++;
                        Child.IdAssigned = true;
                    }
                }
            }

            Visit(Root);
        }

        private static byte[] BuildInodeRecord(uint Id, uint ParentId, uint LastBlockId,
            ushort Seq, byte Flags, byte[] NameBytes)
        {
            byte[] Record = new byte[NffsImage.InodeHeaderSize + NameBytes.Length];
            NffsImage.WriteU32(Record, 0, Id);
            NffsImage.WriteU32(Record, 4, ParentId);
            NffsImage.WriteU32(Record, 8, LastBlockId);
            NffsImage.WriteU16(Record, 12, Seq);
            NffsImage.WriteU16(Record, 14, 0);
            Record[16] = Flags;
            Record[17] = (byte)NameBytes.Length;
            ushort Crc = NffsImage.Crc16(Record, 0, 18);
            Crc = NffsImage.Crc16(NameBytes, 0, NameBytes.Length, Crc);
            NffsImage.WriteU16(Record, 18, Crc);
            if (NameBytes.Length > 0)
                Buffer.BlockCopy(NameBytes, 0, Record, 20, NameBytes.Length);
            return Record;
        }

        private static byte[] BuildBlockRecord(uint Id, uint InodeId, uint PrevId, byte[] Data)
        {
            byte[] Record = new byte[NffsImage.BlockHeaderSize + Data.Length];
            NffsImage.WriteU32(Record, 0, Id);
            NffsImage.WriteU32(Record, 4, InodeId);
            NffsImage.WriteU32(Record, 8, PrevId);
            NffsImage.WriteU16(Record, 12, 0);
            NffsImage.WriteU16(Record, 14, 0);
            NffsImage.WriteU16(Record, 16, (ushort)Data.Length);
            ushort Crc = NffsImage.Crc16(Record, 0, 18);
            Crc = NffsImage.Crc16(Data, 0, Data.Length, Crc);
            NffsImage.WriteU16(Record, 18, Crc);
            if (Data.Length > 0)
                Buffer.BlockCopy(Data, 0, Record, 20, Data.Length);
            return Record;
        }

        private List<byte[]> BuildRecords(int MaxBlockData)
        {
            var Records = new List<byte[]>();
            uint NextBlock = NffsImage.FileIdLimit;

            Records.Add(BuildInodeRecord(0, NffsImage.IdNone, NffsImage.IdNone, 0, 0, Array.Empty<byte>()));
            Records.Add(BuildInodeRecord(1, 0, NffsImage.IdNone, 0, 0, LostFound.NameBytes));

            void EmitChildren(Node Dir)
            {
                foreach (var Child in Dir.Children)
                {
                    if (Child == LostFound)
                    {
                        EmitChildren(Child);
                        continue;
                    }
                    if (Child.IsDirectory)
                    {
                        Records.Add(BuildInodeRecord(Child.Id, Dir.Id, NffsImage.IdNone,
                            0, 0, Child.NameBytes));
                        EmitChildren(Child);
                    }
                    else
                    {
                        Records.Add(BuildInodeRecord(Child.Id, Dir.Id, NffsImage.IdNone,
                            0, 0, Child.NameBytes));
                        if (Child.Content.Length == 0)
                            continue;

                        uint Prev = NffsImage.IdNone;
                        ushort Seq = 0;
                        for (int Offset = 0; Offset < Child.Content.Length; Offset += MaxBlockData)
                        {
                            if (NextBlock >= NffsImage.IdNone)
                                throw new InvalidOperationException("too many data blocks for NFFS ID space");
                            if (Seq == UInt16.MaxValue)
                                throw new InvalidOperationException(
                                    $"file '{Child.Name}' has too many NFFS blocks (max 65535)");
                            int Take = Math.Min(MaxBlockData, Child.Content.Length - Offset);
                            byte[] Chunk = new byte[Take];
                            Buffer.BlockCopy(Child.Content, Offset, Chunk, 0, Take);
                            uint BlockId = NextBlock++;
                            Records.Add(BuildBlockRecord(BlockId, Child.Id, Prev, Chunk));
                            Prev = BlockId;
                            Seq++;
                            Records.Add(BuildInodeRecord(Child.Id, Dir.Id, Prev, Seq, 0, Child.NameBytes));
                        }
                    }
                }
            }

            EmitChildren(Root);
            return Records;
        }

        private bool TryPlace(List<byte[]> Records, int AreaSize, List<Placement> Placements = null)
        {
            int AreaSizeMinusHeader = AreaSize - NffsImage.AreaHeaderSize;
            if (AreaSizeMinusHeader <= 0)
                return false;
            int AreaIndex = 1; // area 0 is the scratch area for equal-sized areas
            int Cursor = NffsImage.AreaHeaderSize;
            foreach (var Record in Records)
            {
                while (AreaIndex < AreaCount && (AreaSize - Cursor) < Record.Length)
                {
                    AreaIndex++;
                    Cursor = NffsImage.AreaHeaderSize;
                }
                if (AreaIndex >= AreaCount)
                    return false;
                if (Placements != null)
                {
                    Placements.Add(new Placement
                    {
                        Offset = AreaIndex * AreaSize + Cursor,
                        Record = Record
                    });
                }
                Cursor += Record.Length;
            }
            return true;
        }

        public byte[] GetFilesystemImage()
        {
            if (Error != null)
                throw new InvalidOperationException(Error);
            if ((AreaCount < MinAreas) || (AreaCount > MaxAreas))
                throw new InvalidOperationException(
                    $"NFFS area count must be {MinAreas}..{MaxAreas} (got {AreaCount})");
            if ((TargetSize > NffsImage.MaxSize) || (TargetSize < 0))
                throw new InvalidOperationException(
                    $"NFFS image size must be at most {NffsImage.MaxSize} bytes");

            AssignIds();

            int AreaSize;
            List<byte[]> Records;
            if (TargetSize > 0)
            {
                if ((TargetSize % AreaCount) != 0)
                    throw new InvalidOperationException(
                        $"NFFS size {TargetSize} must be a multiple of the area count {AreaCount}");
                long AS = TargetSize / AreaCount;
                if ((AS < MinimumAreaSize) || (AS > Int32.MaxValue))
                    throw new InvalidOperationException(
                        $"NFFS area size must be at least {MinimumAreaSize} bytes (got {AS})");
                AreaSize = (int)AS;
                int MaxBlock = Math.Min(NffsImage.MaxBlockData,
                    (AreaSize - NffsImage.AreaHeaderSize) / 2 - NffsImage.BlockHeaderSize);
                if (MaxBlock <= 0)
                    throw new InvalidOperationException(
                        $"NFFS area size {AreaSize} is too small for data blocks");
                Records = BuildRecords(MaxBlock);
                if (!TryPlace(Records, AreaSize))
                    throw new InvalidOperationException(
                        $"filesystem contents do not fit in the NFFS image ({TargetSize} bytes, {AreaCount} areas)");
            }
            else
            {
                Records = BuildRecords(NffsImage.MaxBlockData);
                long TotalRecordBytes = 0;
                foreach (var R in Records)
                    TotalRecordBytes += R.Length;
                long PerArea = (TotalRecordBytes + (AreaCount - 2)) / (AreaCount - 1);
                long Start = Math.Max(MinimumAutoAreaSize,
                    ((PerArea + (NffsImage.AreaHeaderSize * (AreaCount - 1)) +
                      DefaultAreaSizeStep - 1) / DefaultAreaSizeStep) * DefaultAreaSizeStep);
                int Low = (int)((Start / DefaultAreaSizeStep));
                long MaxArea = (NffsImage.MaxSize / AreaCount) / DefaultAreaSizeStep * DefaultAreaSizeStep;
                int High = (int)(MaxArea / DefaultAreaSizeStep);
                if (High < Low)
                    throw new InvalidOperationException(
                        "filesystem contents are too large for the maximum NFFS image size");
                int Best = -1;
                while (Low <= High)
                {
                    int Mid = Low + (High - Low) / 2;
                    int Candidate = Mid * DefaultAreaSizeStep;
                    if (TryPlace(Records, Candidate))
                    {
                        Best = Candidate;
                        High = Mid - 1;
                    }
                    else
                    {
                        Low = Mid + 1;
                    }
                }
                if (Best < 0)
                    throw new InvalidOperationException(
                        "filesystem contents are too large for the maximum NFFS image size");
                AreaSize = Best;
            }

            long TotalSizeLong = (long)AreaSize * AreaCount;
            if (TotalSizeLong > Int32.MaxValue)
                throw new InvalidOperationException("NFFS image is too large");
            int TotalSize = (int)TotalSizeLong;

            var Placements = new List<Placement>();
            if (!TryPlace(Records, AreaSize, Placements))
                throw new InvalidOperationException("NFFS record placement failed");

            byte[] Image = new byte[TotalSize];
            for (int I = 0; I < Image.Length; I++)
                Image[I] = 0xFF;

            for (int I = 0; I < AreaCount; I++)
            {
                int At = I * AreaSize;
                NffsImage.WriteU32(Image, At + 0, NffsImage.AreaMagic0);
                NffsImage.WriteU32(Image, At + 4, NffsImage.AreaMagic1);
                NffsImage.WriteU32(Image, At + 8, NffsImage.AreaMagic2);
                NffsImage.WriteU32(Image, At + 12, NffsImage.AreaMagic3);
                NffsImage.WriteU32(Image, At + 16, (uint)AreaSize);
                Image[At + 20] = NffsImage.AreaVersion;
                Image[At + 21] = 0; // gc_seq
                Image[At + 22] = 0; // reserved
                Image[At + 23] = (I == 0) ? NffsImage.AreaIdScratch : (byte)I;
            }

            foreach (var P in Placements)
                Buffer.BlockCopy(P.Record, 0, Image, P.Offset, P.Record.Length);

            return Image;
        }
    }
}
