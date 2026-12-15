using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsMcuFs
{
    /// <summary>A file stored in a JEEFS image (flat namespace, linked list).</summary>
    public sealed class JeefsFile
    {
        /// <summary>File name as stored on the medium (printable ASCII, up to 15 bytes).</summary>
        public readonly string Name;

        /// <summary>Absolute offset of the 28-byte file header.</summary>
        public readonly int HeaderOffset;

        /// <summary>Absolute offset of the file data.</summary>
        public readonly int DataOffset;

        /// <summary>File size in bytes.</summary>
        public readonly int Size;

        /// <summary>Stored CRC32 of the file data.</summary>
        public readonly uint Crc32;

        /// <summary>Result of verifying the stored data CRC32.</summary>
        public readonly bool Crc32Ok;

        public JeefsFile(string Name, int HeaderOffset, int DataOffset, int Size, uint Crc32, bool Crc32Ok)
        {
            this.Name = Name;
            this.HeaderOffset = HeaderOffset;
            this.DataOffset = DataOffset;
            this.Size = Size;
            this.Crc32 = Crc32;
            this.Crc32Ok = Crc32Ok;
        }
    }

    /// <summary>
    /// JEEFS (JetHome EEPROM filesystem) image.
    ///
    /// A board identity header (v1: 512 bytes, v2/v3/v4: 256 bytes, magic "JETHOME\0")
    /// is followed by a singly-linked list of files. Every file is a 28-byte header
    /// (name[16], uint16 dataSize, uint32 crc32 of data, uint16 nextFileAddress,
    /// uint32 headerCrc32 over bytes 0-23) followed by the data. The chain ends at
    /// nextFileAddress = 0 (an erased 0xFFFF link also terminates it).
    ///
    /// The filesystem version is the fs_version byte at offset 10 of the board header:
    /// 0 = no filesystem, 1 = the layout above. All multi-byte fields are little-endian.
    /// Reference: https://github.com/jethome-iot/jeefs (docs/format/filesystem-v1.md).
    /// </summary>
    public sealed class JeefsImage
    {
        public const int MagicSize = 8;
        public const string Magic = "JETHOME";
        public const byte MagicTerminator = 0x00;
        public const int FsVersionOffset = 10;
        public const byte FsVersionCurrent = 1;
        public const int FileHeaderSize = 28;
        public const int FileNameSize = 16;
        public const int MaxNameLength = 15;
        public const int MaxFileSize = 32767;
        public const int HeaderV1Size = 512;
        public const int HeaderCompactSize = 256;
        public const int MaxImageSize = 0xFFFF;

        public const int OffBoardname = 12;
        public const int OffBoardversion = 44;
        public const int OffSerial = 76;
        public const int OffUsid = 108;
        public const int OffCpuid = 140;
        public const int OffMac = 172;
        public const int FieldSize = 32;
        public const int MacSize = 6;

        private static readonly uint[] CrcTable = BuildCrcTable();

        /// <summary>Raw image bytes (the whole EEPROM dump or partition).</summary>
        public readonly byte[] Data;

        /// <summary>Board header size: 512 for v1, 256 for v2/v3/v4.</summary>
        public readonly int BoardHeaderSize;

        /// <summary>Board header version (1..4).</summary>
        public readonly int HeaderVersion;

        /// <summary>Signature algorithm id from the header (0 = none).</summary>
        public readonly byte SignatureVersion;

        /// <summary>Filesystem version byte (offset 10 of the board header).</summary>
        public readonly byte FsVersion;

        /// <summary>True when the board header CRC32 matches.</summary>
        public readonly bool HeaderCrcOk;

        /// <summary>Raw board header bytes (BoardHeaderSize long).</summary>
        public readonly byte[] Header;

        /// <summary>Files in chain (creation) order.</summary>
        public readonly List<JeefsFile> Files = new List<JeefsFile>();

        /// <summary>False when the chain could not be read completely (corruption/truncation).</summary>
        public readonly bool Complete;

        public string BoardName => ReadString(OffBoardname);
        public string BoardVersion => ReadString(OffBoardversion);
        public string Serial => ReadString(OffSerial);
        public string Usid => ReadString(OffUsid);
        public string Cpuid => ReadString(OffCpuid);

        public string Mac
        {
            get
            {
                if ((Header == null) || (Header.Length < OffMac + MacSize)) return null;
                bool Any = false;
                for (int i = 0; i < MacSize; i++)
                    if (Header[OffMac + i] != 0) Any = true;
                if (!Any) return null;

                var Text = new StringBuilder(MacSize * 3);
                for (int i = 0; i < MacSize; i++)
                {
                    if (i > 0) Text.Append(':');
                    Text.Append(Header[OffMac + i].ToString("X2"));
                }
                return Text.ToString();
            }
        }

        private JeefsImage(byte[] Data, int BoardHeaderSize, int HeaderVersion, byte SignatureVersion,
            byte FsVersion, bool HeaderCrcOk, byte[] Header, bool Complete)
        {
            this.Data = Data;
            this.BoardHeaderSize = BoardHeaderSize;
            this.HeaderVersion = HeaderVersion;
            this.SignatureVersion = SignatureVersion;
            this.FsVersion = FsVersion;
            this.HeaderCrcOk = HeaderCrcOk;
            this.Header = Header;
            this.Complete = Complete;
        }

        /// <summary>True when the image starts with the JEEFS board header magic.</summary>
        public static bool HasMagic(byte[] Data)
        {
            if ((Data == null) || (Data.Length < MagicSize)) return false;
            for (int i = 0; i < Magic.Length; i++)
                if (Data[i] != (byte)Magic[i]) return false;
            return Data[Magic.Length] == MagicTerminator;
        }

        public static int HeaderSizeForVersion(int Version) =>
            (Version == 1) ? HeaderV1Size : HeaderCompactSize;

        public static JeefsImage TryParse(byte[] Data)
        {
            if (!HasMagic(Data)) return null;

            int Version = Data[8];
            if ((Version < 1) || (Version > 4)) return null;

            int HeaderSize = HeaderSizeForVersion(Version);
            if (Data.Length < HeaderSize) return null;

            var Header = new byte[HeaderSize];
            Array.Copy(Data, Header, HeaderSize);

            uint StoredCrc = ReadLe32(Header, HeaderSize - 4);
            bool HeaderCrcOk = (Crc32(Header, 0, HeaderSize - 4) == StoredCrc);

            byte SignatureVersion = (Version >= 3) ? Header[9] : (byte)0;
            byte FsVersion = Header[FsVersionOffset];

            bool Complete = true;
            var Files = new List<JeefsFile>();

            if (FsVersion == FsVersionCurrent)
                Complete = WalkChain(Data, HeaderSize, Files);
            else if (FsVersion != 0)
                Complete = false; // unsupported filesystem version

            var Result = new JeefsImage(Data, HeaderSize, Version, SignatureVersion, FsVersion, HeaderCrcOk, Header, Complete);
            Result.Files.AddRange(Files);
            return Result;
        }

        /// <summary>
        /// Walk the singly-linked file list. Returns false when the chain is corrupt or
        /// truncated (already parsed files are kept).
        /// </summary>
        private static bool WalkChain(byte[] Data, int Start, List<JeefsFile> Files)
        {
            var Names = new HashSet<string>(StringComparer.Ordinal);
            int Pos = Start;
            int Guard = 0;

            while (Pos != 0)
            {
                // A chain longer than the number of possible headers is a loop.
                if (++Guard > Data.Length / (FileHeaderSize + 1))
                    return false;
                if ((Pos < Start) || (Pos + FileHeaderSize > Data.Length))
                    return false;

                // An unwritten slot (0x00 or 0xFF first byte) ends the chain.
                if (IsEmptyByte(Data[Pos]))
                    break;

                int NameLen = 0;
                while ((NameLen < FileNameSize) && (Data[Pos + NameLen] != 0)) NameLen++;
                if (NameLen == 0) break;
                if (NameLen == FileNameSize) return false; // no NUL terminator

                string Name = Encoding.UTF8.GetString(Data, Pos, NameLen);

                ushort DataSize = ReadLe16(Data, Pos + 16);
                if (IsEmptyWord(DataSize)) return false; // written name + empty size = corruption

                uint StoredDataCrc = ReadLe32(Data, Pos + 18);
                ushort Next = ReadLe16(Data, Pos + 22);
                uint StoredHeaderCrc = ReadLe32(Data, Pos + 24);

                if (Crc32(Data, Pos, 24) != StoredHeaderCrc)
                    return false;

                int DataOffset = Pos + FileHeaderSize;
                if (DataOffset + DataSize > Data.Length)
                    return false;

                bool DataCrcOk = (Crc32(Data, DataOffset, DataSize) == StoredDataCrc);
                if (Names.Add(Name))
                    Files.Add(new JeefsFile(Name, Pos, DataOffset, DataSize, StoredDataCrc, DataCrcOk));

                if ((Next == 0) || (Next == 0xFFFF))
                    break;

                Pos = Next;
            }

            return true;
        }

        /// <summary>Read a zero-terminated / zero-padded string field of the board header.</summary>
        public string ReadString(int Offset, int Size = FieldSize)
        {
            if ((Header == null) || (Offset < 0) || (Offset + Size > Header.Length))
                return null;

            int Len = 0;
            while ((Len < Size) && (Header[Offset + Len] != 0)) Len++;
            return Encoding.UTF8.GetString(Header, Offset, Len);
        }

        public static bool IsEmptyByte(byte Value) => (Value == 0x00) || (Value == 0xFF);
        public static bool IsEmptyWord(ushort Value) => (Value == 0x0000) || (Value == 0xFFFF);

        public static ushort ReadLe16(byte[] Data, int Offset) =>
            (ushort)(Data[Offset] | (Data[Offset + 1] << 8));

        public static uint ReadLe32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));

        public static void WriteLe16(byte[] Data, int Offset, ushort Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
        }

        public static void WriteLe32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
            Data[Offset + 2] = (byte)(Value >> 16);
            Data[Offset + 3] = (byte)(Value >> 24);
        }

        /// <summary>CRC32 (IEEE 802.3 / zlib, reflected) over a byte range.</summary>
        public static uint Crc32(byte[] Data, int Offset, int Count)
        {
            uint Crc = 0xFFFFFFFF;
            for (int i = 0; i < Count; i++)
                Crc = CrcTable[(Crc ^ Data[Offset + i]) & 0xFF] ^ (Crc >> 8);
            return ~Crc;
        }

        private static uint[] BuildCrcTable()
        {
            var Table = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                uint Crc = i;
                for (int Bit = 0; Bit < 8; Bit++)
                    Crc = ((Crc & 1) != 0) ? (0xEDB88320u ^ (Crc >> 1)) : (Crc >> 1);
                Table[i] = Crc;
            }
            return Table;
        }
    }
}
