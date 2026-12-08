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
    /// Builds a fresh TRS-80 Model 4 DMK image with a CP/M 2.2 filesystem:
    /// 40 tracks x 18 sectors of 256 bytes, two reserved boot tracks, 2 KiB
    /// CP/M blocks, 128 directory entries and the standard TRS-80 skew.
    /// </summary>
    public sealed class DmkCpmWriter : Writer
    {
        private const int SectorSize = 256;
        private const int Tracks = 40;
        private const int SectorsPerTrack = 18;
        private const int ReservedTracks = 2;
        private const int BlockSize = 2048;
        private const int DirectoryEntries = 128;
        private const int SectorsPerBlock = BlockSize / SectorSize;
        private const int TotalBytes = Tracks * SectorsPerTrack * SectorSize;
        private const int BlockCount = (TotalBytes - ReservedTracks * SectorsPerTrack * SectorSize) / BlockSize;
        private const int MaxDataBlocks = BlockCount - 2;

        private const int DmkHeaderSize = 16;
        private const int DmkTrackLength = 0x1900;
        private const int DmkFirstIdam = 0xBC;
        private const int DmkIdamSpacing = 0x151;

        private static readonly int[] SkewTable =
        {
            0, 2, 4, 6, 8, 10, 12, 14, 16,
            1, 3, 5, 7, 9, 11, 13, 15, 17
        };

        private sealed class Entry
        {
            public int User;
            public string Base;
            public string Ext;
            public bool ReadOnly;
            public byte[] Content;
        }

        private byte[] FsData;

        public override bool HasRawStreamData => FsData != null;
        public override byte[] RawStream => FsData;

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            if ((Fs == null) || (Fs.Fs?.Root == null))
                return false;

            var Names = new HashSet<string>(StringComparer.Ordinal);
            int Entries = 0;
            int Blocks = 0;
            if (!Collect(Fs, Names, ref Entries, ref Blocks, false))
                return false;

            return (Entries <= DirectoryEntries) && (Blocks <= MaxDataBlocks);
        }

        public override void WriteFs(LinuxFilesystem Fs)
        {
            if (!CheckFilesystem(Fs))
                throw new InvalidOperationException(
                    "CP/M DMK supports flat 8.3 names, user areas u00-u31 and 128 directory entries");

            var Names = new HashSet<string>(StringComparer.Ordinal);
            int EntryCount = 0;
            int BlocksNeeded = 0;
            var Entries = new List<Entry>();
            Collect(Fs, Names, ref EntryCount, ref BlocksNeeded, false, Entries);

            var Raw = new byte[TotalBytes];
            Array.Fill(Raw, (byte)0xE5);

            var Directory = new byte[DirectoryEntries * 32];
            Array.Fill(Directory, (byte)0xE5);

            int DirectoryIndex = 0;
            int NextBlock = 2;

            foreach (var Entry in Entries)
            {
                int Records = (Entry.Content.Length + 127) / 128;
                int Extents = Math.Max(1, (Records + 127) / 128);

                for (int Pair = 0; Pair * 2 < Extents; Pair++)
                {
                    int FirstExtent = Pair * 2;
                    int LastExtent = Math.Min(FirstExtent + 1, Extents - 1);
                    int LastRecords = (Records == 0)
                        ? 0
                        : Math.Min(128, Records - LastExtent * 128);

                    int Offset = DirectoryIndex * 32;
                    Array.Clear(Directory, Offset, 32);
                    Directory[Offset + 0] = (byte)Entry.User;
                    for (int I = 0; I < 8; I++)
                        Directory[Offset + 1 + I] = (I < Entry.Base.Length)
                            ? (byte)Entry.Base[I] : (byte)' ';
                    for (int I = 0; I < 3; I++)
                        Directory[Offset + 9 + I] = (I < Entry.Ext.Length)
                            ? (byte)Entry.Ext[I] : (byte)' ';
                    if (Entry.ReadOnly)
                        Directory[Offset + 9] |= 0x80;
                    Directory[Offset + 12] = (byte)(LastExtent & 0x1F);
                    Directory[Offset + 13] = 0;
                    Directory[Offset + 14] = (byte)((LastExtent >> 5) & 0x3F);
                    Directory[Offset + 15] = (byte)LastRecords;

                    for (int Extent = FirstExtent; Extent <= LastExtent; Extent++)
                    {
                        int RecordsHere = (Extent == LastExtent) ? LastRecords : 128;
                        int BlocksHere = (RecordsHere * 128 + BlockSize - 1) / BlockSize;
                        for (int B = 0; B < BlocksHere; B++)
                        {
                            if (NextBlock >= BlockCount)
                                throw new InvalidOperationException("CP/M disk is full");

                            Directory[Offset + 16 + (Extent - FirstExtent) * 8 + B] =
                                (byte)NextBlock;

                            var BlockData = new byte[BlockSize];
                            Array.Fill(BlockData, (byte)0x1A);
                            int Start = Extent * 16384 + B * BlockSize;
                            int Copy = Math.Min(BlockSize, Entry.Content.Length - Start);
                            if (Copy > 0)
                                Array.Copy(Entry.Content, Start, BlockData, 0, Copy);
                            WriteBlock(Raw, NextBlock, BlockData);
                            NextBlock++;
                        }
                    }

                    DirectoryIndex++;
                }
            }

            WriteBlock(Raw, 0, Slice(Directory, 0, BlockSize));
            WriteBlock(Raw, 1, Slice(Directory, BlockSize, BlockSize));
            FsData = WrapDmk(Raw);
        }

        private static bool Collect(LinuxFilesystem Fs, HashSet<string> Names,
            ref int Entries, ref int Blocks, bool CountOnly)
        {
            return Collect(Fs, Names, ref Entries, ref Blocks, CountOnly, null);
        }

        private static bool Collect(LinuxFilesystem Fs, HashSet<string> Names,
            ref int Entries, ref int Blocks, bool CountOnly, List<Entry> Output)
        {
            foreach (var Item in Fs.Fs.Root.Items)
            {
                if (Item is Dir DirItem)
                {
                    if (!ParseUser(DirItem.ShortFilename, out int User))
                        return false;
                    var UserNames = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var Child in DirItem.Items)
                    {
                        if ((Child.ItemType != FilesystemItemType.File) &&
                            (Child.ItemType != FilesystemItemType.SymLink))
                            return false;
                        if (!AddEntry(Child, User, UserNames, ref Entries, ref Blocks,
                                CountOnly, Output))
                            return false;
                    }
                    continue;
                }

                if ((Item.ItemType != FilesystemItemType.File) &&
                    (Item.ItemType != FilesystemItemType.SymLink))
                    return false;
                if (!AddEntry(Item, 0, Names, ref Entries, ref Blocks, CountOnly, Output))
                    return false;
            }
            return true;
        }

        private static bool AddEntry(FilesystemItem Item, int User, HashSet<string> Names,
            ref int Entries, ref int Blocks, bool CountOnly, List<Entry> Output)
        {
            if (!EncodeName(Item.ShortFilename, out string Base, out string Ext))
                return false;
            if (!Names.Add(Base + "." + Ext))
                return false;

            byte[] Content;
            if (Item is File File)
                Content = File.Content ?? Array.Empty<byte>();
            else if (Item is SymLink Link)
                Content = Encoding.ASCII.GetBytes(Link.Target ?? "");
            else
                return false;

            int Records = (Content.Length + 127) / 128;
            int Extents = Math.Max(1, (Records + 127) / 128);
            Entries += (Extents + 1) / 2;
            Blocks += (Content.Length + BlockSize - 1) / BlockSize;

            if (!CountOnly && (Output != null))
                Output.Add(new Entry
                {
                    User = User,
                    Base = Base,
                    Ext = Ext,
                    ReadOnly = (Item.Mode & 0x92) == 0,
                    Content = Content
                });
            return true;
        }

        private static bool ParseUser(string Name, out int User)
        {
            User = 0;
            if ((Name == null) || (Name.Length != 3) ||
                ((Name[0] != 'u') && (Name[0] != 'U')) ||
                (Name[1] < '0') || (Name[1] > '9') ||
                (Name[2] < '0') || (Name[2] > '9'))
                return false;

            User = (Name[1] - '0') * 10 + (Name[2] - '0');
            return User <= 31;
        }

        private static bool EncodeName(string Name, out string Base, out string Ext)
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

            var BaseChars = new char[Base.Length];
            var ExtChars = new char[Ext.Length];
            for (int I = 0; I < Base.Length; I++)
                BaseChars[I] = IsNameChar(Base[I]) ? Base[I] : '_';
            for (int I = 0; I < Ext.Length; I++)
                ExtChars[I] = IsNameChar(Ext[I]) ? Ext[I] : '_';
            Base = new string(BaseChars);
            Ext = new string(ExtChars);
            return true;
        }

        private static bool IsNameChar(char C) =>
            ((C >= 'A') && (C <= 'Z')) ||
            ((C >= '0') && (C <= '9')) ||
            (C == '_') || (C == '-') || (C == '$');

        private static void WriteBlock(byte[] Image, int Block, byte[] Data)
        {
            int FirstSector = Block * SectorsPerBlock + ReservedTracks * SectorsPerTrack;
            int Track = FirstSector / SectorsPerTrack;
            int Sector = FirstSector % SectorsPerTrack;

            for (int I = 0; I < SectorsPerBlock; I++)
            {
                int Physical = SkewTable[Sector];
                long Offset = ((long)Track * SectorsPerTrack + Physical) * SectorSize;
                Array.Copy(Data, I * SectorSize, Image, Offset, SectorSize);
                Sector++;
                if (Sector >= SectorsPerTrack)
                {
                    Sector = 0;
                    Track++;
                }
            }
        }

        private static byte[] Slice(byte[] Data, int Offset, int Length)
        {
            var Result = new byte[Length];
            Array.Copy(Data, Offset, Result, 0, Length);
            return Result;
        }

        private static byte[] WrapDmk(byte[] Raw)
        {
            var Result = new byte[DmkHeaderSize + Tracks * DmkTrackLength];
            Result[0] = 0;
            Result[1] = Tracks;
            Result[2] = (byte)(DmkTrackLength & 0xFF);
            Result[3] = (byte)((DmkTrackLength >> 8) & 0xFF);
            Result[4] = 0x10; // double density
            Result[5] = 0;

            for (int Track = 0; Track < Tracks; Track++)
            {
                int Base = DmkHeaderSize + Track * DmkTrackLength;
                for (int I = 0; I < SectorsPerTrack; I++)
                {
                    int Idam = DmkFirstIdam + I * DmkIdamSpacing;
                    Result[Base + I * 2] = (byte)((0x8000 | Idam) & 0xFF);
                    Result[Base + I * 2 + 1] = (byte)(((0x8000 | Idam) >> 8) & 0xFF);

                    int Offset = Base + Idam;
                    Result[Offset + 0] = 0xFE;
                    Result[Offset + 1] = (byte)Track;
                    Result[Offset + 2] = 0;
                    Result[Offset + 3] = (byte)(I + 1);
                    Result[Offset + 4] = 1; // 256 bytes
                    Result[Offset + 5] = 0xFF;
                    Result[Offset + 6] = 0xFF;

                    int DataMark = Offset + 7 + 38;
                    Result[DataMark] = 0xFB;
                    Array.Copy(Raw, (Track * SectorsPerTrack + I) * SectorSize,
                        Result, DataMark + 1, SectorSize);
                    Result[DataMark + 1 + SectorSize] = 0xFF;
                    Result[DataMark + 2 + SectorSize] = 0xFF;
                }
            }
            return Result;
        }
    }
}
