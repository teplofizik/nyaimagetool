using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsMcuFs
{
    /// <summary>
    /// OSFS (Overly Simplified File System) — a small EEPROM filesystem for
    /// Arduino/AVR from charlesbaynham/OSFS.
    ///
    ///   0x00  'O','S','F','S', u16 version (2, little-endian)
    ///   0x06  file header:
    ///           char name[11] (space padded, not NUL terminated)
    ///           u16 size (little-endian)
    ///           u16 nextFile (absolute address of the next header, 0 = end)
    ///           u8  flags (bit 7 = deleted)
    ///         file data follows the header
    ///         next header ... (linked list)
    ///
    /// A freshly formatted image holds a dummy header at 0x06 (blank name,
    /// zero size, next = 0). No directories, no timestamps.
    /// </summary>
    public sealed class OsfsImage
    {
        public const int MagicSize = 4;
        public const int FsInfoSize = 6;
        public const int HeaderSize = 16;
        public const int NameLength = 11;
        public const int FirstHeader = FsInfoSize;
        public const byte DeletedFlag = 0x80;
        public const int MaxSize = 65535;

        private const string Magic = "OSFS";
        private const ushort Version = 2;

        public sealed class FileEntry
        {
            public string Name;
            public byte[] Content;
            public int HeaderOffset;
            public int DataOffset;
            public byte Flags;
        }

        public readonly byte[] Data;
        public readonly int VersionNumber;
        public readonly FileEntry[] Files;
        public readonly int DeletedFiles;
        public readonly bool Complete;

        private OsfsImage(byte[] Data, int VersionNumber, FileEntry[] Files, int DeletedFiles, bool Complete)
        {
            this.Data = Data;
            this.VersionNumber = VersionNumber;
            this.Files = Files;
            this.DeletedFiles = DeletedFiles;
            this.Complete = Complete;
        }

        public long TotalSize => Data.Length;

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static OsfsImage TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < FsInfoSize + HeaderSize) || (Data.Length > MaxSize))
                return null;

            for (var I = 0; I < MagicSize; I++)
                if (Data[I] != (byte)Magic[I])
                    return null;

            var VersionNumber = Data[4] | (Data[5] << 8);
            if (VersionNumber != Version)
                return null;

            var Files = new List<FileEntry>();
            var Deleted = 0;
            var Complete = true;
            var Address = FirstHeader;
            var Steps = 0;

            while (true)
            {
                if ((Address < FsInfoSize) || (Address + HeaderSize > Data.Length))
                {
                    Complete = false;
                    break;
                }

                if (++Steps > (Data.Length / HeaderSize) + 1)
                {
                    Complete = false;
                    break;
                }

                var NameBytes = new byte[NameLength];
                Buffer.BlockCopy(Data, Address, NameBytes, 0, NameLength);
                var Name = DecodeName(NameBytes);
                if (Name == null)
                {
                    Complete = false;
                    break;
                }

                var Size = Data[Address + 11] | (Data[Address + 12] << 8);
                var Next = Data[Address + 13] | (Data[Address + 14] << 8);
                var Flags = Data[Address + 15];
                var DataOffset = Address + HeaderSize;

                // The blank dummy header written by format().
                if ((Name.Length == 0) && (Size == 0) && (Next == 0))
                    break;

                if ((Size < 0) || (DataOffset + Size > Data.Length))
                {
                    Complete = false;
                    break;
                }

                if ((Flags & DeletedFlag) != 0)
                    Deleted++;
                else if (Name.Length > 0)
                {
                    var Content = new byte[Size];
                    if (Size > 0)
                        Buffer.BlockCopy(Data, DataOffset, Content, 0, Size);
                    Files.Add(new FileEntry
                    {
                        Name = Name,
                        Content = Content,
                        HeaderOffset = Address,
                        DataOffset = DataOffset,
                        Flags = Flags
                    });
                }

                if (Next == 0)
                    break;

                if ((Next <= Address) || (Next + HeaderSize > Data.Length))
                {
                    Complete = false;
                    break;
                }

                Address = Next;
            }

            return new OsfsImage(Data, VersionNumber, Files.ToArray(), Deleted, Complete);
        }

        /// <summary>Decodes an 11-byte space-padded name; null if not printable.</summary>
        public static string DecodeName(byte[] Name)
        {
            var End = NameLength;
            while ((End > 0) && (Name[End - 1] == (byte)' '))
                End--;

            for (var I = 0; I < End; I++)
                if ((Name[I] < 0x20) || (Name[I] > 0x7E))
                    return null;

            return Encoding.ASCII.GetString(Name, 0, End);
        }

        public static void EncodeName(string Name, byte[] Dst, int Offset)
        {
            for (var I = 0; I < NameLength; I++)
                Dst[Offset + I] = (byte)' ';

            var Bytes = Encoding.ASCII.GetBytes(Name);
            Buffer.BlockCopy(Bytes, 0, Dst, Offset, Bytes.Length);
        }
    }
}
