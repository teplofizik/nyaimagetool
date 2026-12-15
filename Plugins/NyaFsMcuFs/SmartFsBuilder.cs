using System;
using System.Collections.Generic;
using System.Text;
using NyaFs.Filesystem.Universal;

namespace NyaFsMcuFs
{
    /// <summary>
    /// SMARTFS builder (format + write). Fresh images use logical sector ==
    /// physical sector, keep the root at logical 3, and allocate data from
    /// logical 12 (the NuttX/tools convention). Entries are written from a tree
    /// and file sectors are chained. CRC is not emitted (status CRC bit = 0).
    /// </summary>
    public sealed class SmartFsBuilder : IFilesystemBuilder
    {
        private sealed class Node
        {
            public string Name;
            public bool IsDirectory;
            public byte[] Content;
            public uint Mode = 0x1A4;
            public List<Node> Children = new List<Node>();
        }

        private readonly long TargetSize;
        private readonly int SectorSize;
        private readonly int EraseSize;
        private readonly int MaxNameLength;
        private readonly Node Root = new Node { IsDirectory = true, Name = "" };
        private string Error;

        public SmartFsBuilder(long Size = 0, int SectorSize = 1024, int EraseSize = 4096, int MaxNameLength = 32)
        {
            this.TargetSize = Size;
            this.SectorSize = SectorSize;
            this.EraseSize = EraseSize;
            this.MaxNameLength = MaxNameLength;
        }

        public void Directory(string Path, uint User, uint Group, uint Mode)
        {
            var Parts = Split(Path);
            if (Parts.Length == 0) return;

            var Parent = Root;
            for (var I = 0; I < Parts.Length; I++)
            {
                var Child = Find(Parent, Parts[I]);
                if (Child == null)
                {
                    Child = new Node { Name = Parts[I], IsDirectory = true, Mode = Mode & 0x1FF };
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
            var Parts = Split(Path);
            if (Parts.Length == 0) return;

            var Parent = Root;
            for (var I = 0; I < Parts.Length - 1; I++)
            {
                var Child = Find(Parent, Parts[I]);
                if (Child == null)
                {
                    Child = new Node { Name = Parts[I], IsDirectory = true, Mode = Mode & 0x1FF };
                    Parent.Children.Add(Child);
                }
                else if (!Child.IsDirectory)
                {
                    Fail($"path '{Path}' conflicts with a file");
                    return;
                }
                Parent = Child;
            }

            var Name = Parts[Parts.Length - 1];
            if (Name.Length > MaxNameLength)
            {
                Fail($"name '{Name}' is too long for SMARTFS (max {MaxNameLength})");
                return;
            }
            foreach (var Ch in Name)
                if ((Ch < 0x20) || (Ch > 0x7E))
                {
                    Fail($"name '{Name}' contains a non-printable character");
                    return;
                }

            var Existing = Find(Parent, Name);
            if (Existing != null)
            {
                if ((Existing.IsDirectory) || (Existing.Content != null))
                {
                    Fail($"duplicate path '{Path}'");
                    return;
                }

                Existing.IsDirectory = false;
                Existing.Content = Content ?? Array.Empty<byte>();
                Existing.Mode = Mode & 0x1FF;
                return;
            }

            Parent.Children.Add(new Node
            {
                Name = Name,
                IsDirectory = false,
                Content = Content ?? Array.Empty<byte>()
            });
        }

        public void SymLink(string Path, string Target, uint User, uint Group, uint Mode) =>
            Fail("smartfs does not support symlinks");
        public void Block(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) =>
            Fail("smartfs does not support block devices");
        public void Char(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) =>
            Fail("smartfs does not support character devices");
        public void Fifo(string Path, uint User, uint Group, uint Mode) =>
            Fail("smartfs does not support fifos");
        public void Socket(string Path, uint User, uint Group, uint Mode) =>
            Fail("smartfs does not support sockets");

        private void Fail(string Message) => Error = Error ?? Message;

        private static string[] Split(string Path)
        {
            if (string.IsNullOrEmpty(Path)) return Array.Empty<string>();
            Path = Path.Replace('\\', '/');
            while (Path.StartsWith("./")) Path = Path.Substring(2);
            while (Path.Contains("//")) Path = Path.Replace("//", "/");
            if (Path.StartsWith("/")) Path = Path.Substring(1);
            return Path.Trim('/').Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
        }

        private static Node Find(Node Parent, string Name)
        {
            foreach (var Child in Parent.Children)
                if (Child.Name == Name)
                    return Child;
            return null;
        }

        public byte[] GetFilesystemImage()
        {
            if (Error != null)
                throw new InvalidOperationException(Error);
            if ((SectorSize < 256) || (SectorSize > 32768) || ((SectorSize & (SectorSize - 1)) != 0))
                throw new InvalidOperationException("SMARTFS sector size must be a power of two from 256 to 32768");
            if ((EraseSize < SectorSize) || (EraseSize % SectorSize != 0))
                throw new InvalidOperationException("SMARTFS erase size must be a multiple of the sector size");
            if ((MaxNameLength < 1) || (MaxNameLength > 255))
                throw new InvalidOperationException("SMARTFS max name length must be 1..255");

            var SizeCode = 0;
            while ((1 << (8 + SizeCode)) < SectorSize)
                SizeCode++;
            if (SizeCode > 7)
                throw new InvalidOperationException("SMARTFS sector size is too large");

            var TargetSectors = 0;
            if (TargetSize > 0)
            {
                if ((TargetSize % SectorSize) != 0)
                    throw new InvalidOperationException("SMARTFS size must be a multiple of the sector size");
                TargetSectors = (int)(TargetSize / SectorSize);
                if ((TargetSectors > 65535) || (TargetSectors < 12))
                    throw new InvalidOperationException("SMARTFS size must be between 12 sectors and 65535 sectors");
            }

            var Sectors = new List<byte[]>();
            var NextLogical = 12;

            void Ensure(int Logical)
            {
                while (Sectors.Count <= Logical)
                    Sectors.Add(null);
            }

            int Alloc()
            {
                var Logical = NextLogical++;
                if ((TargetSectors > 0) && (Logical >= TargetSectors))
                    throw new InvalidOperationException("SMARTFS image is too small for the filesystem contents");
                Ensure(Logical);
                return Logical;
            }

            void WriteMeta(int Logical, byte Status)
            {
                Ensure(Logical);
                var Sector = new byte[SectorSize];
                for (var I = 0; I < SectorSize; I++) Sector[I] = 0xFF;
                WriteU16(Sector, 0, (ushort)Logical);
                WriteU16(Sector, 2, 0);
                Sector[4] = Status;
                Sectors[Logical] = Sector;
            }

            void WriteChain(int Logical, byte Type, int Next, int Used)
            {
                var Sector = Sectors[Logical];
                Sector[5] = Type;
                WriteU16(Sector, 6, (ushort)Next);
                WriteU16(Sector, 8, (ushort)Used);
            }

            var Status = (byte)(0x40 | (SizeCode << 2) | 1);

            // Format header in logical sector 0.
            WriteMeta(0, Status);
            Encoding.ASCII.GetBytes("SMRT").CopyTo(Sectors[0], 5);
            Sectors[0][9] = 1;
            Sectors[0][10] = (byte)MaxNameLength;
            Sectors[0][11] = 0;

            int WriteFile(byte[] Content)
            {
                var Data = Content ?? Array.Empty<byte>();
                var ChunkSize = SectorSize - SmartFsImage.DataOffset;
                if (Data.Length == 0)
                {
                    var First = Alloc();
                    WriteMeta(First, Status);
                    WriteChain(First, SmartFsImage.TypeFile, 0xFFFF, 0xFFFF);
                    return First;
                }

                var Count = (Data.Length + ChunkSize - 1) / ChunkSize;
                var Logicals = new List<int>();
                for (var I = 0; I < Count; I++)
                    Logicals.Add(Alloc());

                for (var I = 0; I < Count; I++)
                {
                    var Logical = Logicals[I];
                    WriteMeta(Logical, Status);
                    var Offset = I * ChunkSize;
                    var Length = Math.Min(ChunkSize, Data.Length - Offset);
                    WriteChain(Logical, SmartFsImage.TypeFile,
                        (I + 1 < Count) ? Logicals[I + 1] : 0xFFFF, Length);
                    Buffer.BlockCopy(Data, Offset, Sectors[Logical], SmartFsImage.DataOffset, Length);
                }

                return Logicals[0];
            }

            var EntrySize = 8 + MaxNameLength;

            int WriteDirectoryEntries(int FirstLogical, List<Node> Children)
            {
                var Entries = new List<Tuple<Node, int, bool>>();
                foreach (var Child in Children)
                {
                    if (Child.IsDirectory)
                    {
                        var First = Alloc();
                        WriteDirectoryEntries(First, Child.Children);
                        Entries.Add(Tuple.Create(Child, First, true));
                    }
                    else
                    {
                        Entries.Add(Tuple.Create(Child, WriteFile(Child.Content), false));
                    }
                }

                var Current = FirstLogical;
                WriteMeta(Current, Status);
                WriteChain(Current, SmartFsImage.TypeDirectory, 0xFFFF, 0xFFFF);
                var Offset = SmartFsImage.DataOffset;

                foreach (var Entry in Entries)
                {
                    if (Offset + EntrySize > SectorSize)
                    {
                        var Next = Alloc();
                        WriteChain(Current, SmartFsImage.TypeDirectory, Next, 0xFFFF);
                        Current = Next;
                        WriteMeta(Current, Status);
                        WriteChain(Current, SmartFsImage.TypeDirectory, 0xFFFF, 0xFFFF);
                        Offset = SmartFsImage.DataOffset;
                    }

                    var Flags = (ushort)((1 << 14) | (1 << 12) | (0x7 << 9) | (Entry.Item1.Mode & 0x1FF));
                    if (Entry.Item3)
                        Flags |= 0x2000;
                    WriteU16(Sectors[Current], Offset, Flags);
                    WriteU16(Sectors[Current], Offset + 2, (ushort)Entry.Item2);
                    WriteU32(Sectors[Current], Offset + 4, 0);

                    var Name = Encoding.ASCII.GetBytes(Entry.Item1.Name);
                    for (var I = 0; I < MaxNameLength; I++)
                        Sectors[Current][Offset + 8 + I] = 0;
                    Buffer.BlockCopy(Name, 0, Sectors[Current], Offset + 8, Math.Min(Name.Length, MaxNameLength));
                    Offset += EntrySize;
                }

                return FirstLogical;
            }

            WriteMeta(3, Status);
            WriteDirectoryEntries(3, Root.Children);

            var SectorCount = Sectors.Count;
            if (TargetSectors > 0)
            {
                if (SectorCount > TargetSectors)
                    throw new InvalidOperationException("SMARTFS image is too small for the filesystem contents");
                SectorCount = TargetSectors;
            }
            else
            {
                var PerBlock = EraseSize / SectorSize;
                SectorCount = Math.Max(12, ((SectorCount + PerBlock - 1) / PerBlock) * PerBlock);
            }

            var Image = new byte[SectorCount * SectorSize];
            for (var I = 0; I < Image.Length; I++) Image[I] = 0xFF;
            for (var I = 0; I < Sectors.Count; I++)
                if (Sectors[I] != null)
                    Buffer.BlockCopy(Sectors[I], 0, Image, I * SectorSize, SectorSize);

            return Image;
        }

        private static void WriteU16(byte[] Data, int Offset, ushort Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
        }

        private static void WriteU32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
            Data[Offset + 2] = (byte)(Value >> 16);
            Data[Offset + 3] = (byte)(Value >> 24);
        }
    }
}
