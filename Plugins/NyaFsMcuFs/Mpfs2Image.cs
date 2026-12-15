using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace NyaFsMcuFs
{
    /// <summary>
    /// Microchip MPFS2 (Microchip Proprietary File System), used by the MLA /
    /// Harmony TCP/IP stack for web content on PIC/ARM MCUs.
    ///
    ///   [M][P][F][S] [ver_hi][ver_lo][u16 file count]
    ///   [u16 name hash] * count
    ///   [22-byte file record] * count
    ///   [NUL-terminated path strings] [file data]
    ///
    /// File record: StringPtr, DataPtr, Len, Timestamp, Microtime, Flags (all
    /// little-endian; pointers are absolute). Flags: 0x1 = gzip, 0x2 = index.
    /// A record with StringPtr == 0 is the index table of the previous file and
    /// is exposed as "&lt;name&gt;-index". Reference: rene-d/mpfs2 (MIT).
    /// </summary>
    public sealed class Mpfs2Image
    {
        public const string Magic = "MPFS";
        public const long MaxSize = 64L * 1024 * 1024;
        public const int RecordSize = 22;
        public const ushort FlagGzip = 0x0001;
        public const ushort FlagHasIndex = 0x0002;

        public sealed class Entry
        {
            public string Name;
            public byte[] Content;
            public uint Timestamp;
            public ushort Flags;
            public bool IsIndex;
            public uint RawOffset;
            public int RawLength;
        }

        public readonly byte[] Data;
        public readonly int VersionMajor;
        public readonly int VersionMinor;
        public readonly int Count;
        public readonly Entry[] Files;
        public readonly bool Complete;

        private Mpfs2Image(byte[] Data, int Major, int Minor, int Count, Entry[] Files, bool Complete)
        {
            this.Data = Data;
            VersionMajor = Major;
            VersionMinor = Minor;
            this.Count = Count;
            this.Files = Files;
            this.Complete = Complete;
        }

        public long TotalSize => Data.Length;

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static Mpfs2Image TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < 8) || (Data.Length > MaxSize))
                return null;

            if (Encoding.ASCII.GetString(Data, 0, Magic.Length) != Magic)
                return null;

            var Major = Data[4];
            var Minor = Data[5];
            if ((Major != 2) || (Minor > 1))
                return null;

            var Count = ReadU16(Data, 6);
            if (Count > 4096)
                return null;

            var HeaderSize = 8 + (Count * 2) + (Count * RecordSize);
            if (HeaderSize > Data.Length)
                return null;

            var Hashes = new ushort[Count];
            var Pos = 8;
            for (var I = 0; I < Count; I++)
            {
                Hashes[I] = ReadU16(Data, Pos);
                Pos += 2;
            }

            var Records = new Record[Count];
            for (var I = 0; I < Count; I++)
            {
                Records[I] = new Record
                {
                    StringPtr = ReadU32(Data, Pos),
                    DataPtr = ReadU32(Data, Pos + 4),
                    Length = ReadU32(Data, Pos + 8),
                    Timestamp = ReadU32(Data, Pos + 12),
                    Microtime = ReadU32(Data, Pos + 16),
                    Flags = ReadU16(Data, Pos + 20)
                };
                Pos += RecordSize;
            }

            var Complete = true;
            var Files = new List<Entry>();
            string PreviousName = null;
            var PreviousHasIndex = false;

            for (var I = 0; I < Count; I++)
            {
                var Record = Records[I];
                if ((Record.DataPtr > Data.Length) ||
                    (Record.Length > Data.Length - Record.DataPtr))
                    return null;

                string Name;
                if (Record.StringPtr >= Data.Length)
                    return null;

                // An index record has a StringPtr that points at a zero byte
                // (it has no name of its own).
                var IsIndex = Data[Record.StringPtr] == 0;
                if (IsIndex)
                {
                    if (!PreviousHasIndex || (PreviousName == null))
                    {
                        Complete = false;
                        continue;
                    }

                    Name = PreviousName + "-index";
                }
                else
                {
                    Name = ReadString(Data, (int)Record.StringPtr);
                    if (Name == null)
                        return null;

                    var Hash = NameHash(Name);
                    if (Hash != Hashes[I])
                        Complete = false;
                }

                var Raw = new byte[Record.Length];
                if (Record.Length > 0)
                    Buffer.BlockCopy(Data, (int)Record.DataPtr, Raw, 0, (int)Record.Length);

                byte[] Content = Raw;
                if (!IsIndex && ((Record.Flags & FlagGzip) != 0))
                {
                    try
                    {
                        using (var Input = new MemoryStream(Raw))
                        using (var Gzip = new GZipStream(Input, CompressionMode.Decompress))
                        using (var Output = new MemoryStream())
                        {
                            Gzip.CopyTo(Output);
                            Content = Output.ToArray();
                        }
                    }
                    catch
                    {
                        Complete = false;
                        Content = Raw;
                    }
                }

                Files.Add(new Entry
                {
                    Name = Name,
                    Content = Content,
                    Timestamp = Record.Timestamp,
                    Flags = Record.Flags,
                    IsIndex = IsIndex,
                    RawOffset = Record.DataPtr,
                    RawLength = (int)Record.Length
                });

                if (!IsIndex)
                {
                    PreviousName = Name;
                    PreviousHasIndex = (Record.Flags & FlagHasIndex) != 0;
                }
                else
                {
                    PreviousName = null;
                    PreviousHasIndex = false;
                }
            }

            return new Mpfs2Image(Data, Major, Minor, Count, Files.ToArray(), Complete);
        }

        public static ushort NameHash(string Name)
        {
            uint Hash = 0;
            foreach (var Ch in Encoding.ASCII.GetBytes(Name))
            {
                Hash = (Hash + Ch) & 0xFFFF;
                Hash = (Hash << 1) & 0xFFFF;
            }
            return (ushort)Hash;
        }

        private static string ReadString(byte[] Data, int Offset)
        {
            var End = Offset;
            var Max = Math.Min(Data.Length, Offset + 64);
            while ((End < Max) && (Data[End] != 0))
            {
                if ((Data[End] < 0x20) || (Data[End] == 0x7F))
                    return null;
                End++;
            }

            if ((End >= Max) || (End == Offset))
                return null;

            return Encoding.UTF8.GetString(Data, Offset, End - Offset);
        }

        private static ushort ReadU16(byte[] Data, int Offset) =>
            (ushort)(Data[Offset] | (Data[Offset + 1] << 8));

        private static uint ReadU32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) |
                (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));

        private sealed class Record
        {
            public uint StringPtr;
            public uint DataPtr;
            public uint Length;
            public uint Timestamp;
            public uint Microtime;
            public ushort Flags;
        }
    }
}
