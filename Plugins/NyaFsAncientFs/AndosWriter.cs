using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Items;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Elements.Fs.Writer;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Builds a fresh ANDOS volume (Elektronika BK-0010/0011): an 800 KiB
    /// FAT12 disk with a BK-specific flat root directory.  Subdirectories are
    /// marker entries (attribute 0x10, zero first cluster) with a number; files
    /// point to their parent directory number in byte 21.
    /// </summary>
    public sealed class AndosWriter : Writer
    {
        private const int SectorSize = 512;
        private const int SectorsPerCluster = 4;
        private const int ClusterSize = SectorsPerCluster * SectorSize;
        private const int ReservedSectors = 1;
        private const int FatCount = 2;
        private const int RootEntries = 112;
        private const int TotalSectors = 1600;
        private const int SectorsPerFat = 2;
        private const int SectorsPerTrack = 10;
        private const int Heads = 2;

        private const int RootOffset = (ReservedSectors + FatCount * SectorsPerFat) * SectorSize;
        private const int DataOffset = RootOffset + RootEntries * 32;
        private const int TotalClusters = ((TotalSectors * SectorSize - DataOffset) / ClusterSize) + 2;
        private const int MaxImageSize = TotalSectors * SectorSize;

        private const byte AttrReadOnly = 0x01;
        private const byte AttrDirectory = 0x10;
        private const int FatEnd = 0xFFF;

        private sealed class Node
        {
            public string Base;
            public string Ext;
            public bool Directory;
            public uint Mode;
            public byte[] Content;
            public Node Parent;
            public readonly List<Node> Children = new List<Node>();
            public int Number;
            public int FirstCluster;
            public int ClusterCount;
        }

        private readonly List<Node> Order = new List<Node>();
        private byte[] FsData;

        public override bool HasRawStreamData => FsData != null;
        public override byte[] RawStream => FsData;

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            if ((Fs == null) || (Fs.Fs?.Root == null))
                return false;

            var Root = new Node { Directory = true, Number = 0 };
            Order.Clear();
            if (!Collect(Root, Fs.Fs.Root))
                return false;
            return Order.Count <= RootEntries;
        }

        public override void WriteFs(LinuxFilesystem Fs)
        {
            if (!CheckFilesystem(Fs))
                throw new InvalidOperationException(
                    "ANDOS supports one flat 112-entry directory, 8.3 names and subdirectories stored as markers");

            long Size = Fs.FsSize;
            if ((Size != 0) && (Size != MaxImageSize))
                throw new InvalidOperationException("ANDOS images must be 819200 bytes (800 KiB)");

            string Label = Fs.GetFilesystemOption("andos", "label", "NYAFS") ?? "";
            if (Label.Length > 11)
                throw new InvalidOperationException("ANDOS label is limited to 11 characters");
            int Address = GetIntOption(Fs, "address", 0x1000);
            int SysAddress = GetIntOption(Fs, "sys-address", 0xFFFF);
            if ((Address < 0) || (Address > 0xFFFF) || (SysAddress < 0) || (SysAddress > 0xFFFF))
                throw new InvalidOperationException("ANDOS load address must be 0..65535");

            var Root = new Node { Directory = true, Number = 0 };
            Order.Clear();
            if (!Collect(Root, Fs.Fs.Root))
                throw new InvalidOperationException("Invalid ANDOS name or duplicate directory entry");

            int NextNumber = 1;
            NumberDirectories(Root, ref NextNumber);

            FsData = new byte[MaxImageSize];
            var Fat = new byte[SectorsPerFat * SectorSize];
            Fat[0] = 0xF9;
            Fat[1] = 0xFF;
            Fat[2] = 0xFF;

            WriteBootSector(Label);

            int NextCluster = 2;
            foreach (var Node in Order)
            {
                if (Node.Directory)
                    continue;

                int Clusters = (Node.Content.Length + ClusterSize - 1) / ClusterSize;
                Node.ClusterCount = Clusters;
                if (Clusters == 0)
                {
                    Node.FirstCluster = 0;
                    continue;
                }

                if (NextCluster + Clusters > TotalClusters)
                    throw new InvalidOperationException("ANDOS image is full");

                Node.FirstCluster = NextCluster;
                for (int I = 0; I < Clusters; I++)
                {
                    int Cluster = NextCluster + I;
                    SetFat(Fat, Cluster, (I + 1 < Clusters) ? Cluster + 1 : FatEnd);
                    int Offset = DataOffset + (Cluster - 2) * ClusterSize;
                    int Copy = Math.Min(ClusterSize, Node.Content.Length - I * ClusterSize);
                    Array.Copy(Node.Content, I * ClusterSize, FsData, Offset, Copy);
                }
                NextCluster += Clusters;
            }

            Array.Copy(Fat, 0, FsData, ReservedSectors * SectorSize, Fat.Length);
            for (int I = 1; I < FatCount; I++)
                Array.Copy(Fat, 0, FsData,
                    (ReservedSectors + I * SectorsPerFat) * SectorSize, Fat.Length);

            WriteDirectory(Address, SysAddress, DateTime.UtcNow);
        }

        private bool Collect(Node Parent, Dir Directory)
        {
            var Names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var Item in Directory.Items)
            {
                if (Item is Dir DirItem)
                {
                    if (!TryParseName(DirItem.ShortFilename, out string Base, out string Ext) ||
                        !Names.Add(Base + "." + Ext))
                        return false;

                    var Child = new Node
                    {
                        Base = Base,
                        Ext = Ext,
                        Directory = true,
                        Mode = DirItem.Mode,
                        Parent = Parent
                    };
                    Parent.Children.Add(Child);
                    Order.Add(Child);

                    if (!Collect(Child, DirItem))
                        return false;
                }
                else
                {
                    byte[] Content;
                    if (Item is File FileItem)
                        Content = FileItem.Content ?? Array.Empty<byte>();
                    else if (Item is SymLink Link)
                        Content = Encoding.ASCII.GetBytes(Link.Target ?? "");
                    else
                        return false;

                    if (!TryParseName(Item.ShortFilename, out string Base, out string Ext) ||
                        !Names.Add(Base + "." + Ext))
                        return false;

                    var Child = new Node
                    {
                        Base = Base,
                        Ext = Ext,
                        Directory = false,
                        Mode = Item.Mode,
                        Content = Content,
                        Parent = Parent
                    };
                    Parent.Children.Add(Child);
                    Order.Add(Child);
                }
            }
            return true;
        }

        private static void NumberDirectories(Node Parent, ref int Next)
        {
            foreach (var Child in Parent.Children)
            {
                if (!Child.Directory)
                    continue;
                Child.Number = Next++;
                NumberDirectories(Child, ref Next);
            }
        }

        private void WriteBootSector(string Label)
        {
            for (int I = 0; I < 8; I++)
                FsData[4 + I] = 0;
            Buffer.BlockCopy(Encoding.ASCII.GetBytes("ANDOS  "), 0, FsData, 4, 7);

            WriteU16(11, SectorSize);
            FsData[13] = SectorsPerCluster;
            WriteU16(14, ReservedSectors);
            FsData[16] = FatCount;
            WriteU16(17, RootEntries);
            WriteU16(19, TotalSectors);
            FsData[21] = 0xF9;
            WriteU16(22, SectorsPerFat);
            WriteU16(24, SectorsPerTrack);
            WriteU16(26, Heads);
            WriteU32(28, 0);
            WriteU32(32, 0);

            for (int I = 0; I < 11; I++)
                FsData[43 + I] = (I < Label.Length) ? (byte)Label[I] : (byte)' ';
            Buffer.BlockCopy(Encoding.ASCII.GetBytes("FAT12   "), 0, FsData, 54, 8);
        }

        private void WriteDirectory(int Address, int SysAddress, DateTime Time)
        {
            ushort Date = EncodeDate(Time);
            int Index = 0;

            foreach (var Node in Order)
            {
                int Offset = RootOffset + Index * 32;
                WriteName(Offset, Node.Base, Node.Ext);

                if (Node.Directory)
                {
                    FsData[Offset + 11] = AttrDirectory;
                    FsData[Offset + 20] = (byte)Node.Number;
                    FsData[Offset + 21] = (byte)(Node.Parent?.Number ?? 0);
                }
                else
                {
                    FsData[Offset + 11] = (byte)(((Node.Mode & 0x92) == 0) ? AttrReadOnly : 0);
                    FsData[Offset + 21] = (byte)(Node.Parent?.Number ?? 0);
                    int Load = (Node.Ext == "SYS") ? SysAddress : Address;
                    WriteU16(Offset + 22, Load);
                    WriteU16(Offset + 24, Date);
                    WriteU16(Offset + 26, Node.FirstCluster);
                    WriteU32(Offset + 28, (uint)Node.Content.Length);
                }
                Index++;
            }
        }

        private void WriteName(int Offset, string Base, string Ext)
        {
            for (int I = 0; I < 8; I++)
                FsData[Offset + I] = (I < Base.Length) ? (byte)Base[I] : (byte)' ';
            for (int I = 0; I < 3; I++)
                FsData[Offset + 8 + I] = (I < Ext.Length) ? (byte)Ext[I] : (byte)' ';
        }

        private static bool TryParseName(string Name, out string Base, out string Ext)
        {
            Base = null;
            Ext = null;
            if (String.IsNullOrEmpty(Name))
                return false;

            string Upper = Name.ToUpperInvariant();
            int Dot = Upper.IndexOf('.');
            if (Dot >= 0)
            {
                if (Upper.IndexOf('.', Dot + 1) >= 0)
                    return false;
                Base = Upper.Substring(0, Dot);
                Ext = Upper.Substring(Dot + 1);
            }
            else
            {
                Base = Upper;
                Ext = "";
            }

            if ((Base.Length < 1) || (Base.Length > 8) || (Ext.Length > 3))
                return false;
            foreach (char C in Base)
                if (!IsNameChar(C))
                    return false;
            foreach (char C in Ext)
                if (!IsNameChar(C))
                    return false;
            return true;
        }

        private static bool IsNameChar(char C) =>
            (C >= 0x21) && (C <= 0x7E) && (C != '/') && (C != '\\') && (C != '*') && (C != '?');

        private static void SetFat(byte[] Fat, int Cluster, int Value)
        {
            int Offset = Cluster * 3 / 2;
            int Word = Fat[Offset] | (Fat[Offset + 1] << 8);
            if ((Cluster & 1) != 0)
                Word = (Word & 0x000F) | ((Value & 0x0FFF) << 4);
            else
                Word = (Word & 0xF000) | (Value & 0x0FFF);
            Fat[Offset] = (byte)(Word & 0xFF);
            Fat[Offset + 1] = (byte)((Word >> 8) & 0xFF);
        }

        private static ushort EncodeDate(DateTime Time)
        {
            int Year = Math.Min(Math.Max(Time.Year, 1980), 2107) - 1980;
            return (ushort)((Year << 9) | ((Time.Month & 0x0F) << 5) | (Time.Day & 0x1F));
        }

        private static int GetIntOption(LinuxFilesystem Fs, string Name, int Default)
        {
            string Text = Fs.GetFilesystemOption("andos", Name, null);
            if (String.IsNullOrEmpty(Text))
                return Default;
            if (!int.TryParse(Text, out int Value))
                throw new InvalidOperationException("Invalid ANDOS option " + Name + ": " + Text);
            return Value;
        }

        private void WriteU16(int Offset, int Value)
        {
            FsData[Offset + 0] = (byte)(Value & 0xFF);
            FsData[Offset + 1] = (byte)((Value >> 8) & 0xFF);
        }

        private void WriteU32(int Offset, uint Value)
        {
            FsData[Offset + 0] = (byte)(Value & 0xFF);
            FsData[Offset + 1] = (byte)((Value >> 8) & 0xFF);
            FsData[Offset + 2] = (byte)((Value >> 16) & 0xFF);
            FsData[Offset + 3] = (byte)((Value >> 24) & 0xFF);
        }
    }
}
