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
    /// Builds a fresh MicroDOS volume (Elektronika BK-0010/0011): the flat
    /// block catalog starts at 0x140, data blocks start at block 20, and files
    /// are contiguous.  Subdirectories are 0x7F-prefixed records with a number
    /// in the status byte; files point to their parent number in byte 1.
    /// </summary>
    public sealed class MicrodosWriter : Writer
    {
        private const int BlockSize = 512;
        private const int RecordCountOffset = 0x18;
        private const int UsedBlocksOffset = 0x1A;
        private const int SignatureOffset = 0x100;
        private const int DiskSizeOffset = 0x136;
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
            public int FirstDirectoryBlock;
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
            var Root = new Node { Directory = true, Number = 0 };
            RootNode = Root;
            if (!Collect(Root, Fs.Fs.Root))
                return false;

            int Directories = Order.Count(N => N.Directory);
            return (Order.Count <= MaxEntries) && (Directories <= MaxDirectories);
        }

        public override void WriteFs(LinuxFilesystem Fs)
        {
            if (!CheckFilesystem(Fs))
                throw new InvalidOperationException(
                    "MicroDOS supports a flat 157-record catalog, KOI8-R names up to 14 bytes and up to 127 directories");

            string Label = Fs.GetFilesystemOption("microdos", "label", "NYAFS") ?? "";
            byte[] LabelBytes = BkText.EncodeName(Label);
            if ((LabelBytes == null) || (LabelBytes.Length > 20))
                throw new InvalidOperationException("MicroDOS label is limited to 20 KOI8-R characters");
            if (Label.StartsWith("NORD", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("MicroDOS label must not start with NORD (NORD detection)");

            int Address = GetIntOption(Fs, "address", 0x01F0);
            if ((Address < 0) || (Address > 0xFFFF))
                throw new InvalidOperationException("MicroDOS load address must be 0..65535");

            int Blocks = GetBlocks(Fs);
            if (Blocks < DataStart + 1)
                throw new InvalidOperationException("MicroDOS image is too small");

            FsData = new byte[(long)Blocks * BlockSize];

            int NextNumber = 1;
            NumberDirectories(RootNode, ref NextNumber);

            int Cursor = DataStart;
            foreach (var Node in Order)
            {
                if (Node.Directory)
                    continue;

                Node.Blocks = (Node.Content.Length + BlockSize - 1) / BlockSize;
                if (Node.Blocks > 0xFFFF)
                    throw new InvalidOperationException("MicroDOS file is too large");
                Node.StartBlock = (Node.Blocks > 0) ? Cursor : 0;
                if (Node.Blocks > 0)
                {
                    if (Cursor + Node.Blocks > Blocks)
                        throw new InvalidOperationException("MicroDOS image is full");
                    Array.Copy(Node.Content, 0, FsData,
                        (long)Cursor * BlockSize, Node.Content.Length);
                    Cursor += Node.Blocks;
                }
            }

            foreach (var Child in RootNode.Children)
                ComputeDirectoryStart(Child);

            WriteHeader(Blocks, LabelBytes, (Cursor - DataStart),
                Order.Count == MaxEntries ? 0xFFFF : Order.Count);
            WriteCatalog(Address);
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

        private static int ComputeDirectoryStart(Node Directory)
        {
            int First = 0;
            foreach (var Child in Directory.Children)
            {
                if (Child.Directory || (Child.Blocks == 0))
                    continue;
                if ((First == 0) || (Child.StartBlock < First))
                    First = Child.StartBlock;
            }

            foreach (var Child in Directory.Children)
            {
                if (!Child.Directory)
                    continue;
                int Nested = ComputeDirectoryStart(Child);
                if ((Nested != 0) && ((First == 0) || (Nested < First)))
                    First = Nested;
            }

            Directory.FirstDirectoryBlock = First;
            return First;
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

            foreach (char C in Name)
                if ((C == '/') || (C == '\\') || (C == ':'))
                    return false;

            byte[] Encoded = BkText.EncodeName(Name);
            if ((Encoded == null) || (Encoded.Length < 1) ||
                (Encoded.Length > (Directory ? 13 : 14)))
                return false;

            Valid = Name;
            return true;
        }

        private void WriteHeader(int Blocks, byte[] Label, int UsedBlocks, int RecordCount)
        {
            for (int I = 0; I < 20; I++)
                FsData[4 + I] = (I < Label.Length) ? Label[I] : (byte)' ';

            WriteU16(RecordCountOffset, RecordCount);
            WriteU16(UsedBlocksOffset, DataStart + UsedBlocks);
            WriteU16(SignatureOffset, Signature);
            WriteU16(DiskSizeOffset, Blocks);
        }

        private void WriteCatalog(int Address)
        {
            int Index = 0;
            foreach (var Node in Order)
            {
                int Offset = CatalogOffset + Index * EntrySize;

                if (Node.Directory)
                {
                    FsData[Offset + 0] = (byte)Node.Number;
                    FsData[Offset + 1] = (byte)(Node.Parent?.Number ?? 0);
                    WriteName(Offset, Node.Name, true);
                    WriteU16(Offset + 16, Node.FirstDirectoryBlock);
                    WriteU16(Offset + 18, 0);
                    WriteU16(Offset + 20, 0);
                    WriteU16(Offset + 22, 0);
                }
                else
                {
                    FsData[Offset + 0] = (byte)(((Node.Mode & 0x92) == 0) ? 1 : 0);
                    FsData[Offset + 1] = (byte)(Node.Parent?.Number ?? 0);
                    WriteName(Offset, Node.Name, false);
                    WriteU16(Offset + 16, Node.StartBlock);
                    WriteU16(Offset + 18, Node.Blocks);
                    WriteU16(Offset + 20, Address);
                    WriteU16(Offset + 22, Node.Content.Length & 0xFFFF);
                }
                Index++;
            }
        }

        private void WriteName(int Offset, string Name, bool Directory)
        {
            byte[] Encoded = BkText.EncodeName(Name);
            int Position = 0;
            if (Directory)
                FsData[Offset + 2 + Position++] = BkText.DirectoryPrefix;
            for (int I = 0; I < Encoded.Length; I++)
                FsData[Offset + 2 + Position++] = Encoded[I];
            for (; Position < 14; Position++)
                FsData[Offset + 2 + Position] = (byte)' ';
        }

        private static int GetBlocks(LinuxFilesystem Fs)
        {
            long Size = Fs.FsSize;
            int Blocks;
            if ((Size > 0) && ((Size % BlockSize) == 0))
            {
                if (Size > (long)0xFFFF * BlockSize)
                    throw new InvalidOperationException("MicroDOS image is limited to 65535 blocks");
                Blocks = (int)(Size / BlockSize);
            }
            else
            {
                Blocks = GetIntOption(Fs, "blocks", 1600);
            }

            if ((Blocks < DataStart + 1) || (Blocks > 0xFFFF))
                throw new InvalidOperationException("MicroDOS blocks must be 21..65535");
            return Blocks;
        }

        private static int GetIntOption(LinuxFilesystem Fs, string Name, int Default)
        {
            string Text = Fs.GetFilesystemOption("microdos", Name, null);
            if (String.IsNullOrEmpty(Text))
                return Default;
            if (!int.TryParse(Text, out int Value))
                throw new InvalidOperationException("Invalid MicroDOS option " + Name + ": " + Text);
            return Value;
        }

        private void WriteU16(int Offset, int Value)
        {
            FsData[Offset + 0] = (byte)(Value & 0xFF);
            FsData[Offset + 1] = (byte)((Value >> 8) & 0xFF);
        }
    }
}
