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
    /// Builds a fresh RT-11 image (PDP-11 / DVK / UKNC): 512-byte blocks, a
    /// home block at block 1 and a directory of 2-block segments from block 6.
    /// Files are contiguous; every directory entry advances the data cursor by
    /// its block count.
    /// </summary>
    public sealed class Rt11Writer : Writer
    {
        private const int BlockSize = 512;
        private const int FirstSegmentBlock = 6;
        private const int BlocksPerSegment = 2;
        private const int SegmentBytes = BlocksPerSegment * BlockSize;
        private const int FirstEntryOffset = 10;
        private const int EntryLength = 14;
        private const int MaxSegments = 31;
        private const int EntriesPerSegment = (SegmentBytes - FirstEntryOffset) / EntryLength;
        private const int MaxBlocks = 65535;

        private const ushort E_Perm = 0x0400;
        private const ushort E_Eos = 0x0800;
        private const ushort E_Prot = 0x8000;

        private const string Rad50Chars = " ABCDEFGHIJKLMNOPQRSTUVWXYZ$.%0123456789";

        private sealed class Entry
        {
            public string Base;
            public string Ext;
            public byte[] Content;
            public ushort Status;
            public int StartBlock;
            public int Blocks;
        }

        private byte[] FsData;

        public override bool HasRawStreamData => FsData != null;
        public override byte[] RawStream => FsData;

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            if ((Fs == null) || (Fs.Fs?.Root == null))
                return false;

            var Names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var Item in Fs.Fs.Root.Items)
            {
                if ((Item.ItemType != FilesystemItemType.File) &&
                    (Item.ItemType != FilesystemItemType.SymLink))
                    return false;

                if (!TryParseName(Item.ShortFilename, out string Base, out string Ext))
                    return false;
                if (!Names.Add(Base + "." + Ext))
                    return false;
            }

            return Fs.Fs.Root.Items.Count <= MaxSegments * EntriesPerSegment;
        }

        public override void WriteFs(LinuxFilesystem Fs)
        {
            if (!CheckFilesystem(Fs))
                throw new InvalidOperationException(
                    "RT-11 supports a flat directory, RADIX-50 6.3 names and uppercase letters/digits/$/%");

            int Blocks = GetBlocks(Fs);
            string Label = Fs.GetFilesystemOption("rt11", "label", "NYAFS") ?? "";
            if (Label.Length > 12)
                throw new InvalidOperationException("RT-11 label is limited to 12 characters");

            var Entries = new List<Entry>();
            foreach (var Item in Fs.Fs.Root.Items)
            {
                TryParseName(Item.ShortFilename, out string Base, out string Ext);
                var Content = GetContent(Item);
                Entries.Add(new Entry
                {
                    Base = Base,
                    Ext = Ext,
                    Content = Content,
                    Status = (ushort)(E_Perm | (((Item.Mode & 0x92) == 0) ? E_Prot : 0))
                });
            }

            int UsedSegments = Math.Max(1, (Entries.Count + EntriesPerSegment - 1) /
                EntriesPerSegment);
            int TotalSegments = GetSegments(Fs, UsedSegments);
            int DataStart = FirstSegmentBlock + TotalSegments * BlocksPerSegment;

            if (DataStart >= Blocks)
                throw new InvalidOperationException("RT-11 image is too small for the directory");

            FsData = new byte[(long)Blocks * BlockSize];

            int Cursor = DataStart;
            int Next = 0;
            for (int Segment = 1; Segment <= UsedSegments; Segment++)
            {
                int First = (Segment - 1) * EntriesPerSegment;
                int Last = Math.Min(Entries.Count, First + EntriesPerSegment);
                int SegmentData = Cursor;

                for (int I = First; I < Last; I++)
                {
                    var Entry = Entries[I];
                    Entry.StartBlock = Cursor;
                    Entry.Blocks = (Entry.Content.Length + BlockSize - 1) / BlockSize;
                    Cursor += Entry.Blocks;
                }

                if ((Cursor < 0) || (Cursor > Blocks))
                    throw new InvalidOperationException("RT-11 image is full");

                Next = (Segment < UsedSegments) ? Segment + 1 : 0;
                WriteSegment(Segment, TotalSegments, Next,
                    Segment == 1 ? UsedSegments : 1, SegmentData,
                    Entries, First, Last);
            }

            foreach (var Entry in Entries)
                if (Entry.Blocks > 0)
                    Array.Copy(Entry.Content, 0, FsData,
                        (long)Entry.StartBlock * BlockSize, Entry.Content.Length);

            WriteHomeBlock(Label);
        }

        private static byte[] GetContent(FilesystemItem Item)
        {
            if (Item is File File)
                return File.Content ?? Array.Empty<byte>();
            if (Item is SymLink Link)
                return Encoding.ASCII.GetBytes(Link.Target ?? "");
            throw new InvalidOperationException("Unsupported RT-11 item: " + Item.ItemType);
        }

        private void WriteSegment(int Segment, int Total, int Next, int High,
            int DataBlock, List<Entry> Entries, int First, int Last)
        {
            int Base = (FirstSegmentBlock + (Segment - 1) * BlocksPerSegment) * BlockSize;

            WriteU16(Base + 0, Total);
            WriteU16(Base + 2, Next);
            WriteU16(Base + 4, High);
            WriteU16(Base + 6, 0);
            WriteU16(Base + 8, DataBlock);

            for (int I = First; I < Last; I++)
            {
                int Offset = Base + FirstEntryOffset + (I - First) * EntryLength;
                var Entry = Entries[I];

                WriteU16(Offset + 0, Entry.Status);
                var Name = EncodeName(Entry.Base, Entry.Ext);
                WriteU16(Offset + 2, Name[0]);
                WriteU16(Offset + 4, Name[1]);
                WriteU16(Offset + 6, Name[2]);
                WriteU16(Offset + 8, Entry.Blocks);
                WriteU16(Offset + 10, 0);
                WriteU16(Offset + 12, EncodeDate(DateTime.UtcNow));
            }

            int Count = Last - First;
            if (Count < EntriesPerSegment)
            {
                int Offset = Base + FirstEntryOffset + Count * EntryLength;
                WriteU16(Offset + 0, E_Eos);
            }
        }

        private void WriteHomeBlock(string Label)
        {
            int Base = BlockSize;
            WriteU16(Base + 466, 1);
            WriteU16(Base + 468, FirstSegmentBlock);
            WriteText(Base + 472, 12, Label);
            WriteText(Base + 484, 12, "RT11");
            WriteText(Base + 496, 12, "DECRT11A");

            uint Sum = 0;
            for (int I = 0; I < 255; I++)
                Sum += ReadU16(Base + I * 2);
            WriteU16(Base + 510, (int)(Sum & 0xFFFF));
        }

        private static int GetBlocks(LinuxFilesystem Fs)
        {
            long Size = Fs.FsSize;
            int Blocks;
            if ((Size > 0) && ((Size % BlockSize) == 0))
            {
                if (Size > (long)MaxBlocks * BlockSize)
                    throw new InvalidOperationException("RT-11 image is limited to 65535 blocks");
                Blocks = (int)(Size / BlockSize);
            }
            else
            {
                Blocks = GetIntOption(Fs, "blocks", 20460);
            }

            if ((Blocks < 12) || (Blocks > MaxBlocks))
                throw new InvalidOperationException("RT-11 blocks must be 12..65535");
            return Blocks;
        }

        private static int GetSegments(LinuxFilesystem Fs, int Used)
        {
            string Text = Fs.GetFilesystemOption("rt11", "segments", null);
            int Total;
            if (!String.IsNullOrEmpty(Text) && int.TryParse(Text, out int Value) && (Value > 0))
                Total = Value;
            else
                Total = Math.Max(Used, 4);

            if ((Total < Used) || (Total > MaxSegments))
                throw new InvalidOperationException(
                    "RT-11 directory segments must cover the files and be 1..31");
            return Total;
        }

        private static int GetIntOption(LinuxFilesystem Fs, string Name, int Default)
        {
            string Text = Fs.GetFilesystemOption("rt11", Name, null);
            if (String.IsNullOrEmpty(Text))
                return Default;
            if (!int.TryParse(Text, out int Value))
                throw new InvalidOperationException("Invalid RT-11 option " + Name + ": " + Text);
            return Value;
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

            if ((Base.Length < 1) || (Base.Length > 6) || (Ext.Length > 3))
                return false;
            foreach (char C in Base)
                if (Rad50Chars.IndexOf(C) <= 0)
                    return false;
            foreach (char C in Ext)
                if (Rad50Chars.IndexOf(C) <= 0)
                    return false;
            return true;
        }

        private static ushort[] EncodeName(string Base, string Ext)
        {
            string Text = Base.PadRight(6, ' ') + Ext.PadRight(3, ' ');
            var Result = new ushort[3];
            for (int I = 0; I < 3; I++)
                Result[I] = (ushort)(Rad50Chars.IndexOf(Text[I * 3]) * 1600 +
                    Rad50Chars.IndexOf(Text[I * 3 + 1]) * 40 +
                    Rad50Chars.IndexOf(Text[I * 3 + 2]));
            return Result;
        }

        private static ushort EncodeDate(DateTime Time)
        {
            int Year = Math.Max(0, Time.Year - 1972);
            if (Year > 127)
                Year = 127;
            return (ushort)(((Time.Month & 0x0F) << 10) |
                ((Time.Day & 0x1F) << 5) |
                (Year & 0x1F) |
                ((Year & 0x60) << 9));
        }

        private void WriteText(int Offset, int Length, string Text)
        {
            for (int I = 0; I < Length; I++)
                FsData[Offset + I] = (I < Text.Length) ? (byte)Text[I] : (byte)' ';
        }

        private void WriteU16(int Offset, int Value)
        {
            FsData[Offset + 0] = (byte)(Value & 0xFF);
            FsData[Offset + 1] = (byte)((Value >> 8) & 0xFF);
        }

        private ushort ReadU16(int Offset) =>
            (ushort)(FsData[Offset] | (FsData[Offset + 1] << 8));
    }
}
