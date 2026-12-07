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
    /// Builds a fresh single-sided Acorn DFS image (.ssd, 40 or 80 tracks).
    /// DFS has no nested directories: every file belongs to a one-character
    /// directory, so the NyaFS tree must be one level deep (or the files must
    /// live directly in the root, which maps to the `$` directory).
    /// </summary>
    public sealed class AcornDfsWriter : Writer
    {
        private const int SectorSize = 256;
        private const int SectorsPerTrack = 10;
        private const int MaxFiles = 31;

        private sealed class Entry
        {
            public string Name;
            public char Directory;
            public bool Locked;
            public uint Load;
            public uint Exec;
            public byte[] Content;
            public int Start;
        }

        private byte[] FsData;

        public override bool HasRawStreamData => FsData != null;
        public override byte[] RawStream => FsData;

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            if ((Fs == null) || (Fs.Fs?.Root == null))
                return false;

            foreach (var Item in Fs.Fs.Root.Items)
            {
                if (Item.ItemType == FilesystemItemType.Directory)
                {
                    if (!IsDirectoryChar(Item.ShortFilename))
                        return false;
                    foreach (var Child in ((Dir)Item).Items)
                        if ((Child.ItemType != FilesystemItemType.File) &&
                            (Child.ItemType != FilesystemItemType.SymLink))
                            return false;
                }
                else if ((Item.ItemType != FilesystemItemType.File) &&
                         (Item.ItemType != FilesystemItemType.SymLink))
                {
                    return false;
                }
            }
            return true;
        }

        public override void WriteFs(LinuxFilesystem Fs)
        {
            if (!CheckFilesystem(Fs))
                throw new InvalidOperationException(
                    "Acorn DFS supports one level of one-character directories and plain files");

            int Tracks = GetTracks(Fs);
            int DiscSize = Tracks * SectorsPerTrack;
            string Title = Fs.GetFilesystemOption("dfs", "title", "NYAFS");
            if (Title == null)
                Title = "";
            if (Title.Length > 12)
                throw new InvalidOperationException("DFS disc title is limited to 12 characters");

            var Entries = Collect(Fs);
            if (Entries.Count > MaxFiles)
                throw new InvalidOperationException($"Acorn DFS supports at most {MaxFiles} files");

            var Image = new byte[DiscSize * SectorSize];
            int NextFree = DiscSize;
            var Order = new List<Entry>();

            // Real files are allocated contiguously from the end of the disc;
            // the catalogue requires descending start sectors.
            foreach (var Entry in Entries)
            {
                int Needed = (Entry.Content.Length + SectorSize - 1) / SectorSize;
                if (Entry.Content.Length == 0)
                {
                    Entry.Start = 2;
                    continue;
                }

                Entry.Start = NextFree - Needed;
                if (Entry.Start <= 1)
                    throw new InvalidOperationException("Acorn DFS disc is full");
                NextFree = Entry.Start;

                Array.Copy(Entry.Content, 0, Image, (long)Entry.Start * SectorSize, Entry.Content.Length);
                Order.Add(Entry);
            }

            // Zero-length files use start sector 2 and belong at the end of the
            // descending-start catalogue.
            foreach (var Entry in Entries)
                if (Entry.Content.Length == 0)
                    Order.Add(Entry);

            WriteCatalogue(Image, Order, Title, DiscSize);
            FsData = Image;
        }

        private static int GetTracks(LinuxFilesystem Fs)
        {
            long Size = Fs.FsSize;
            if (Size == 0)
            {
                string Text = Fs.GetFilesystemOption("dfs", "tracks", "80");
                if (Text == "40")
                    Size = 40L * SectorsPerTrack * SectorSize;
                else
                    Size = 80L * SectorsPerTrack * SectorSize;
            }

            if (Size == 40L * SectorsPerTrack * SectorSize)
                return 40;
            if (Size == 80L * SectorsPerTrack * SectorSize)
                return 80;
            throw new InvalidOperationException(
                "Acorn DFS supports 40-track (102400) or 80-track (204800) single-sided images");
        }

        private static List<Entry> Collect(LinuxFilesystem Fs)
        {
            var Result = new List<Entry>();
            foreach (var Item in Fs.Fs.Root.Items)
            {
                if (Item.ItemType == FilesystemItemType.Directory)
                {
                    char Directory = char.ToUpperInvariant(Item.ShortFilename[0]);
                    foreach (var Child in ((Dir)Item).Items)
                        Result.Add(CreateEntry(Child, Directory));
                }
                else
                {
                    Result.Add(CreateEntry(Item, '$'));
                }
            }
            return Result;
        }

        private static Entry CreateEntry(FilesystemItem Item, char Directory)
        {
            string Name = Item.ShortFilename;
            if (!IsValidName(Name))
                throw new InvalidOperationException("Invalid Acorn DFS file name: " + Name);

            byte[] Content;
            if (Item is File File)
                Content = File.Content ?? Array.Empty<byte>();
            else if (Item is SymLink Link)
                Content = Encoding.ASCII.GetBytes(Link.Target ?? "");
            else
                throw new InvalidOperationException("Unsupported Acorn DFS item: " + Item.ItemType);

            if (Content.Length > 0x3FFFF)
                throw new InvalidOperationException("Acorn DFS file is longer than 18 bits: " + Name);

            return new Entry
            {
                Name = Name,
                Directory = Directory,
                Locked = (Item.Mode & 0x92) == 0, // no write permission
                Load = 0x3FFFF,
                Exec = 0x3FFFF,
                Content = Content
            };
        }

        private static void WriteCatalogue(byte[] Image, List<Entry> Entries, string Title, int DiscSize)
        {
            var S0 = new byte[SectorSize];
            var S1 = new byte[SectorSize];

            var TitleBytes = Encoding.ASCII.GetBytes(Title);
            for (int I = 0; I < 12; I++)
            {
                byte B = (I < TitleBytes.Length) ? TitleBytes[I] : (byte)0;
                if (I < 8)
                    S0[I] = B;
                else
                    S1[I - 8] = B;
            }

            S1[4] = 0; // cycle
            S1[5] = (byte)(Entries.Count * 8);
            S1[6] = (byte)((DiscSize >> 8) & 0x03);
            S1[7] = (byte)(DiscSize & 0xFF);

            for (int I = 0; I < Entries.Count; I++)
            {
                var Entry = Entries[I];
                int Offset = 8 + I * 8;

                var Name = Encoding.ASCII.GetBytes(Entry.Name);
                for (int C = 0; C < 7; C++)
                    S0[Offset + C] = (C < Name.Length) ? Name[C] : (byte)0x20;
                S0[Offset + 7] = (byte)((byte)Entry.Directory | (Entry.Locked ? 0x80 : 0));

                uint Length = (uint)Entry.Content.Length;
                S1[Offset] = (byte)(Entry.Load & 0xFF);
                S1[Offset + 1] = (byte)((Entry.Load >> 8) & 0xFF);
                S1[Offset + 2] = (byte)(Entry.Exec & 0xFF);
                S1[Offset + 3] = (byte)((Entry.Exec >> 8) & 0xFF);
                S1[Offset + 4] = (byte)(Length & 0xFF);
                S1[Offset + 5] = (byte)((Length >> 8) & 0xFF);
                uint Bits = (((Entry.Load >> 16) & 3) << 2) |
                            (((Length >> 16) & 3) << 4) |
                            (((Entry.Exec >> 16) & 3) << 6) |
                            (((uint)Entry.Start >> 8) & 3);
                S1[Offset + 6] = (byte)Bits;
                S1[Offset + 7] = (byte)(Entry.Start & 0xFF);
            }

            Array.Copy(S0, 0, Image, 0, SectorSize);
            Array.Copy(S1, 0, Image, SectorSize, SectorSize);
        }

        private static bool IsDirectoryChar(string Name) =>
            (Name != null) && (Name.Length == 1) && IsValidName(Name);

        private static bool IsValidName(string Name)
        {
            if (String.IsNullOrEmpty(Name) || (Name.Length > 7))
                return false;
            foreach (char C in Name)
            {
                if ((C < 0x21) || (C > 0x7E))
                    return false;
                if ((C == '.') || (C == ':') || (C == '"') || (C == '#') ||
                    (C == '*') || (C == '/') || (C == '\\') || (C == ' '))
                    return false;
            }
            return true;
        }
    }
}
