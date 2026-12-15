using System;
using System.Collections.Generic;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Read-only RT-11 (PDP-11 / DVK / UKNC) filesystem.
    ///
    /// RT-11 stores a 512-byte home block, then a directory of 2-sector
    /// segments starting at block 6. A segment starts with a five-word header:
    /// total allocated segments, next segment (1-based, 0 = end), highest used
    /// segment, extra bytes per entry, and the first data block of the segment.
    /// Entries are 14 + extra bytes:
    ///
    ///   0   status word (E_TENT/E_MPTY/E_PERM/E_EOS/E_PROT/E_READ/...)
    ///   2   3 RADIX-50 words with the 6.3 filename
    ///   8   file length in 512-byte blocks
    ///   10  job byte, 11 channel byte (tentative files)
    ///   12  creation date word
    ///
    /// Files are contiguous. The data block of the first entry comes from the
    /// segment header; every entry advances the block cursor by its length
    /// (free-space entries included).
    /// </summary>
    public sealed class Rt11Reader : IFilesystemReader, IReadCompleteness
    {
        private const int BlockSize = 512;
        private const int FirstSegmentSector = 6;
        private const int SectorsPerSegment = 2;
        private const int SegmentBytes = SectorsPerSegment * BlockSize;
        private const int FirstEntryOffset = 10;
        private const int EntryLength = 14;
        private const int MaxSegments = 31;

        private const ushort E_Tent = 0x0100;
        private const ushort E_Mpty = 0x0200;
        private const ushort E_Perm = 0x0400;
        private const ushort E_Eos = 0x0800;
        private const ushort E_Read = 0x4000;
        private const ushort E_Prot = 0x8000;

        private const string Radix50Chars = " ABCDEFGHIJKLMNOPQRSTUVWXYZ$.%0123456789";

        private sealed class Rt11File
        {
            public string Name;
            public byte[] Content;
            public uint Mode;
            public int StartBlock;
            public int LengthBlocks;
        }

        private readonly byte[] Data;
        private readonly List<Rt11File> Files = new List<Rt11File>();
        private readonly Dictionary<string, Rt11File> ByName =
            new Dictionary<string, Rt11File>(StringComparer.Ordinal);

        public bool IsComplete { get; private set; } = true;
        public long VolumeBytes => Data.Length;

        public Rt11Reader(byte[] Data)
        {
            this.Data = Data ?? throw new ArgumentNullException(nameof(Data));
            if (!IsRt11(Data))
                throw new InvalidOperationException("Not an RT-11 filesystem");

            ParseDirectory();
        }

        public static bool IsRt11(byte[] Data)
        {
            if ((Data == null) || (Data.Length < (FirstSegmentSector + SectorsPerSegment) * BlockSize))
                return false;
            if ((Data.Length % BlockSize) != 0)
                return false;

            int Blocks = Data.Length / BlockSize;
            int Segment = 1;
            int Files = 0;
            bool SawEos = false;
            var Seen = new HashSet<int>();

            while (Segment != 0)
            {
                if ((Segment < 1) || (Segment > MaxSegments) || !Seen.Add(Segment))
                    return false;

                int Seg = (FirstSegmentSector + (Segment - 1) * SectorsPerSegment) * BlockSize;
                if (Seg + SegmentBytes > Data.Length)
                    return false;

                int Total = ReadU16(Data, Seg);
                int Next = ReadU16(Data, Seg + 2);
                int High = ReadU16(Data, Seg + 4);
                int Extra = ReadU16(Data, Seg + 6);
                int DataBlock = ReadU16(Data, Seg + 8);

                if ((Total < 1) || (Total > MaxSegments) || (Next > Total) ||
                    (High < 1) || (High > Total) || (Extra > 64) || ((Extra % 2) != 0))
                    return false;

                // The whole directory area is reserved before the first file.
                if ((DataBlock < FirstSegmentSector + Total * SectorsPerSegment) || (DataBlock >= Blocks))
                    return false;

                int EntrySize = EntryLength + Extra;
                int Pos = DataBlock;

                for (var I = 0; ; I++)
                {
                    int Off = Seg + FirstEntryOffset + I * EntrySize;
                    if (Off + EntryLength > Seg + SegmentBytes)
                        break;

                    ushort Status = ReadU16(Data, Off);
                    ushort Length = ReadU16(Data, Off + 8);

                    if ((Status & E_Eos) != 0)
                    {
                        SawEos = true;
                        break;
                    }

                    if ((Status & (E_Perm | E_Tent | E_Mpty)) == 0)
                        return false;

                    if ((Status & E_Perm) != 0)
                    {
                        string Name = DecodeName(Data, Off);
                        if ((Name == null) || (Name.Length == 0))
                            return false;
                        if ((Pos + Length) > Blocks)
                            return false;
                        Files++;
                    }

                    Pos += Length;
                    if (Pos > Blocks)
                        return false;
                }

                Segment = Next;
            }

            return (Files > 0) || SawEos;
        }

        private void ParseDirectory()
        {
            int Blocks = Data.Length / BlockSize;
            int Segment = 1;
            var Seen = new HashSet<int>();

            while (Segment != 0)
            {
                if ((Segment < 1) || (Segment > MaxSegments) || !Seen.Add(Segment))
                {
                    IsComplete = false;
                    break;
                }

                int Seg = (FirstSegmentSector + (Segment - 1) * SectorsPerSegment) * BlockSize;
                if (Seg + SegmentBytes > Data.Length)
                {
                    IsComplete = false;
                    break;
                }

                int Total = ReadU16(Data, Seg);
                int Next = ReadU16(Data, Seg + 2);
                int Extra = ReadU16(Data, Seg + 6);
                int DataBlock = ReadU16(Data, Seg + 8);

                if ((Total < Segment) || (Next > Total) || (Extra > 64) || ((Extra % 2) != 0))
                {
                    IsComplete = false;
                    break;
                }

                int EntrySize = EntryLength + Extra;
                int Pos = DataBlock;

                for (var I = 0; ; I++)
                {
                    int Off = Seg + FirstEntryOffset + I * EntrySize;
                    if (Off + EntryLength > Seg + SegmentBytes)
                        break;

                    ushort Status = ReadU16(Data, Off);
                    ushort Length = ReadU16(Data, Off + 8);

                    if ((Status & E_Eos) != 0)
                        break;

                    if ((Status & (E_Perm | E_Tent | E_Mpty)) == 0)
                    {
                        IsComplete = false;
                        break;
                    }

                    if ((Status & E_Perm) != 0)
                    {
                        string Name = DecodeName(Data, Off);
                        long Start = (long)Pos * BlockSize;
                        long Size = (long)Length * BlockSize;

                        if ((Name == null) || (Name.Length == 0) || (Start + Size > Data.Length))
                        {
                            IsComplete = false;
                        }
                        else if (!ByName.ContainsKey(Name))
                        {
                            var Content = new byte[Size];
                            if (Size > 0)
                                Buffer.BlockCopy(Data, (int)Start, Content, 0, (int)Size);

                            var File = new Rt11File
                            {
                                Name = Name,
                                Content = Content,
                                Mode = ((Status & (E_Prot | E_Read)) != 0) ? 0x124u : 0x1A4u,
                                StartBlock = Pos,
                                LengthBlocks = Length
                            };

                            Files.Add(File);
                            ByName[Name] = File;
                        }
                    }

                    Pos += Length;
                    if (Pos > Blocks)
                    {
                        IsComplete = false;
                        break;
                    }
                }

                Segment = Next;
            }
        }

        public byte[] Read(string Path)
        {
            var P = Normalize(Path);
            return ByName.TryGetValue(P, out var File) ? File.Content : null;
        }

        public string ReadLink(string Path) => null;
        public DeviceInfo ReadDevice(string Path) => null;

        public FilesystemEntry[] ReadDir(string Path)
        {
            if (Normalize(Path).Length != 0)
                return Array.Empty<FilesystemEntry>();

            var Result = new List<FilesystemEntry>();
            foreach (var File in Files)
                Result.Add(new FilesystemEntry(FilesystemItemType.File, File.Name,
                    0, 0, File.Mode, (uint)File.Content.Length));
            return Result.ToArray();
        }

        public static string Normalize(string Path)
        {
            if (string.IsNullOrEmpty(Path)) return "";
            Path = Path.Replace('\\', '/');
            while (Path.StartsWith("./")) Path = Path.Substring(2);
            while (Path.Contains("//")) Path = Path.Replace("//", "/");
            if (Path.StartsWith("/")) Path = Path.Substring(1);
            return Path.TrimEnd('/');
        }

        private static string DecodeName(byte[] Data, int Offset)
        {
            var Text = new char[9];
            for (var I = 0; I < 3; I++)
            {
                ushort Word = ReadU16(Data, Offset + 2 + I * 2);
                int C0 = Word / 1600;
                int C1 = (Word / 40) % 40;
                int C2 = Word % 40;
                if ((C0 >= 40) || (C1 >= 40) || (C2 >= 40))
                    return null;
                Text[I * 3] = Radix50Chars[C0];
                Text[I * 3 + 1] = Radix50Chars[C1];
                Text[I * 3 + 2] = Radix50Chars[C2];
            }

            var Base = new string(Text, 0, 6).TrimEnd(' ');
            var Ext = new string(Text, 6, 3).TrimEnd(' ');
            if (Base.Length == 0)
                return null;
            return (Ext.Length > 0) ? (Base + "." + Ext) : Base;
        }

        private static ushort ReadU16(byte[] Data, int Offset) =>
            (ushort)(Data[Offset] | (Data[Offset + 1] << 8));
    }
}
