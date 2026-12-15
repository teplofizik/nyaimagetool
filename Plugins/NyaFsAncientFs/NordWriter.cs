using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Items;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Elements.Fs.Writer;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Builds a fresh NORD volume (Elektronika BK-0010/0011): MicroDOS-style
    /// block catalog in sectors 0-9 with a copy in 10-19, NORD header fields,
    /// NORD 2.x/3.5 end-of-catalog markers and logical-disk names.
    /// </summary>
    public sealed class NordWriter : Writer
    {
        private const int BlockSize = 512;
        private const int CatalogSectors = 10;
        private const int CatalogBytes = CatalogSectors * BlockSize;
        private const int CatalogOffset = 0x140;
        private const int EntrySize = 24;
        private const int MaxEntries = 157;
        private const int MaxDirectories = 127;
        private const int DataStart = 20;
        private const ushort Signature = 0xA72E;

        private sealed class Node
        {
            public string Name;
            public bool Directory;
            public uint Mode;
            public byte[] Content;
            public Node Parent;
            public readonly List<Node> Children = new List<Node>();
            public int Number;
            public int StartBlock;
            public int Blocks;
        }

        private readonly List<Node> Order = new List<Node>();
        private Node RootNode;
        private byte[] FsData;

        public override bool HasRawStreamData => FsData != null;
        public override byte[] RawStream => FsData;

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            if ((Fs == null) || (Fs.Fs?.Root == null))
                return false;

            Order.Clear();
            RootNode = new Node { Directory = true, Number = 0 };
            if (!Collect(RootNode, Fs.Fs.Root))
                return false;

            int Directories = Order.Count(N => N.Directory);
            return (Order.Count <= MaxEntries) && (Directories <= MaxDirectories);
        }

        public override void WriteFs(LinuxFilesystem Fs)
        {
            if (!CheckFilesystem(Fs))
                throw new InvalidOperationException(
                    "NORD supports a flat 157-record catalog, KOI8-R names up to 14 bytes and up to 127 directories");

            string Label = Fs.GetFilesystemOption("nord", "label", "NORD v3.5") ?? "";
            if (!Label.StartsWith("NORD ", StringComparison.Ordinal))
                throw new InvalidOperationException("NORD label must start with 'NORD ' for detection");
            byte[] LabelBytes = BkText.EncodeName(Label);
            if ((LabelBytes == null) || (LabelBytes.Length > 20))
                throw new InvalidOperationException("NORD label is limited to 20 KOI8-R characters");

            int Address = GetIntOption(Fs, "address", 0x200);
            if ((Address < 0) || (Address > 0xFFFF))
                throw new InvalidOperationException("NORD load address must be 0..65535");

            int Blocks = GetBlocks(Fs);
            int HeaderBlocks = Math.Min(Blocks, 1600);
            if (HeaderBlocks < DataStart + 1)
                throw new InvalidOperationException("NORD image is too small");

            FsData = new byte[(long)Blocks * BlockSize];
            var Catalog = new byte[CatalogBytes];

            int NextNumber = 1;
            NumberDirectories(RootNode, ref NextNumber);

            int Cursor = DataStart;
            foreach (var Node in Order)
            {
                if (Node.Directory)
                    continue;

                Node.Blocks = (Node.Content.Length + BlockSize - 1) / BlockSize;
                if (Node.Blocks > 0xFFFF)
                    throw new InvalidOperationException("NORD file is too large");
                Node.StartBlock = (Node.Blocks > 0) ? Cursor : 0;
                if (Node.Blocks > 0)
                {
                    if (Cursor + Node.Blocks > HeaderBlocks)
                        throw new InvalidOperationException("NORD image is full");
                    Array.Copy(Node.Content, 0, FsData,
                        (long)Cursor * BlockSize, Node.Content.Length);
                    Cursor += Node.Blocks;
                }
            }

            WriteHeader(Catalog, HeaderBlocks, LabelBytes, Cursor,
                Order.Count == MaxEntries ? 0xFFFF : Order.Count);

            bool Version35 = (LabelBytes.Length > 6) && (LabelBytes[6] == (byte)'3');
            WriteCatalog(Catalog, Address, Cursor, Version35);

            Array.Copy(Catalog, 0, FsData, 0, CatalogBytes);
            Array.Copy(Catalog, 0, FsData, CatalogBytes, CatalogBytes);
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

        private bool Collect(Node Parent, Dir Directory)
        {
            var Names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var Item in Directory.Items)
            {
                if (Item is Dir DirItem)
                {
                    if (!TryName(DirItem.ShortFilename, true, out string Name) ||
                        !Names.Add(Name))
                        return false;

                    var Child = new Node
                    {
                        Name = Name,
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

                    if (!TryName(Item.ShortFilename, false, out string Name) ||
                        !Names.Add(Name))
                        return false;

                    var Child = new Node
                    {
                        Name = Name,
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

        private static bool TryName(string Name, bool Directory, out string Valid)
        {
            Valid = null;
            if (String.IsNullOrEmpty(Name) || (Name[0] == ' ') ||
                (Name[Name.Length - 1] == ' '))
                return false;

            if (Directory && Name.EndsWith(".F_", StringComparison.OrdinalIgnoreCase))
                Name = Name.Substring(0, Name.Length - 1) + ":";
            else if (Directory && Name.EndsWith(".N_", StringComparison.OrdinalIgnoreCase))
                Name = Name.Substring(0, Name.Length - 1) + ":";

            foreach (char C in Name)
                if ((C == '/') || (C == '\\'))
                    return false;

            byte[] Encoded = BkText.EncodeName(Name);
            if ((Encoded == null) || (Encoded.Length < 1) ||
                (Encoded.Length > (Directory ? 13 : 14)))
                return false;

            Valid = Name;
            return true;
        }

        private void WriteHeader(byte[] Catalog, int HeaderBlocks, byte[] Label,
            int FirstFree, int RecordCount)
        {
            for (int I = 0; I < 20; I++)
                Catalog[4 + I] = (I < Label.Length) ? Label[I] : (byte)' ';

            WriteU16(Catalog, 0x016, 0);
            WriteU16(Catalog, 0x018, RecordCount);
            WriteU16(Catalog, 0x01A, FirstFree);
            WriteU16(Catalog, 0x01C, 0);
            WriteU16(Catalog, 0x024, 3);
            WriteU16(Catalog, 0x026, 0);
            Catalog[0x040] = 0;
            WriteU16(Catalog, 0x100, Signature);
            WriteU16(Catalog, 0x136, HeaderBlocks);
            WriteU16(Catalog, 0x138, DataStart);
        }

        private void WriteCatalog(byte[] Catalog, int Address, int FirstFree, bool Version35)
        {
            int Index = 0;
            foreach (var Node in Order)
            {
                int Offset = CatalogOffset + Index * EntrySize;

                if (Node.Directory)
                {
                    Catalog[Offset + 0] = (byte)Node.Number;
                    Catalog[Offset + 1] = (byte)(Node.Parent?.Number ?? 0);
                    WriteName(Catalog, Offset, Node.Name, true);
                    WriteU16(Catalog, Offset + 16, DataStart);
                    WriteU16(Catalog, Offset + 18, 0);
                    WriteU16(Catalog, Offset + 20, 0);
                    WriteU16(Catalog, Offset + 22, 0);
                }
                else
                {
                    Catalog[Offset + 0] = (byte)(((Node.Mode & 0x92) == 0) ? 4 : 0);
                    Catalog[Offset + 1] = (byte)(Node.Parent?.Number ?? 0);
                    WriteName(Catalog, Offset, Node.Name, false);
                    WriteU16(Catalog, Offset + 16, Node.StartBlock);
                    WriteU16(Catalog, Offset + 18, Node.Blocks);
                    WriteU16(Catalog, Offset + 20, Address);
                    WriteU16(Catalog, Offset + 22, Node.Content.Length & 0xFFFF);
                }
                Index++;
            }

            if (Order.Count < MaxEntries)
            {
                int Offset = CatalogOffset + Order.Count * EntrySize;
                if (Version35)
                {
                    for (int I = 0; I < 14; I++)
                        Catalog[Offset + 2 + I] = 0xFF;
                    Catalog[Offset + 0] = 0xFF;
                    Catalog[Offset + 1] = 0xFF;
                    WriteU16(Catalog, Offset + 16, FirstFree);
                    WriteU16(Catalog, Offset + 18, 0xFFFF);
                    WriteU16(Catalog, Offset + 20, 0xFFFF);
                    WriteU16(Catalog, Offset + 22, 0xFFFF);
                }
                else
                {
                    Catalog[Offset + 0] = 0xFF;
                    Catalog[Offset + 1] = 0xFF;
                    for (int I = 0; I < 7; I++)
                    {
                        Catalog[Offset + 2 + I * 2] = (byte)'-';
                        Catalog[Offset + 3 + I * 2] = (byte)'?';
                    }
                    WriteU16(Catalog, Offset + 16, FirstFree);
                }
            }
        }

        private void WriteName(byte[] Catalog, int Offset, string Name, bool Directory)
        {
            byte[] Encoded = BkText.EncodeName(Name);
            int Position = 0;
            if (Directory)
                Catalog[Offset + 2 + Position++] = BkText.DirectoryPrefix;
            for (int I = 0; I < Encoded.Length; I++)
                Catalog[Offset + 2 + Position++] = Encoded[I];
            for (; Position < 14; Position++)
                Catalog[Offset + 2 + Position] = (byte)' ';
        }

        private static int GetBlocks(LinuxFilesystem Fs)
        {
            long Size = Fs.FsSize;
            int Blocks;
            if ((Size > 0) && ((Size % BlockSize) == 0))
            {
                if (Size > (long)0xFFFF * BlockSize)
                    throw new InvalidOperationException("NORD image is limited to 65535 blocks");
                Blocks = (int)(Size / BlockSize);
            }
            else
            {
                Blocks = GetIntOption(Fs, "blocks", 1600);
            }

            if ((Blocks < DataStart + 1) || (Blocks > 0xFFFF))
                throw new InvalidOperationException("NORD blocks must be 21..65535");
            return Blocks;
        }

        private static int GetIntOption(LinuxFilesystem Fs, string Name, int Default)
        {
            string Text = Fs.GetFilesystemOption("nord", Name, null);
            if (String.IsNullOrEmpty(Text))
                return Default;
            if (!int.TryParse(Text, out int Value))
                throw new InvalidOperationException("Invalid NORD option " + Name + ": " + Text);
            return Value;
        }

        private static void WriteU16(byte[] Data, int Offset, int Value)
        {
            Data[Offset + 0] = (byte)(Value & 0xFF);
            Data[Offset + 1] = (byte)((Value >> 8) & 0xFF);
        }
    }
}
