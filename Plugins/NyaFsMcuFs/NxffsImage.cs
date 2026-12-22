using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsMcuFs
{
    /// <summary>
    /// NuttX NXFFS flash file system.
    ///
    /// NXFFS has no superblock; geometry (read/write block size and erased
    /// state) comes from the MTD driver. Each logical block starts with a
    /// 5-byte header: magic "Blck", state (erased ^ 0x44 = good,
    /// erased ^ 0x55 = bad). Data follows in the remaining block bytes;
    /// bad blocks and block headers are skipped when scanning.
    ///
    /// File inode header (26 bytes, little-endian):
    ///   0x00 magic "Inod"
    ///   0x04 state (erased ^ 0x22 = file, erased ^ 0xAA = deleted)
    ///   0x05 u8  namlen
    ///   0x06 u32 noffs  - FLASH offset to the file name
    ///   0x0A u32 doffs  - FLASH offset to the first data block header
    ///   0x0E u32 utc    - creation time (Unix seconds)
    ///   0x12 u32 crc    - CRC32 over the header (state=erased, crc=0) + name
    ///   0x16 u32 datlen - file length
    ///
    /// Data block header (10 bytes):
    ///   0x00 magic "Data"
    ///   0x04 u32 crc    - CRC32 over the header (crc=0) + data
    ///   0x08 u16 datlen - payload length within this block
    ///
    /// CRC32 is the reflected IEEE polynomial with initial value 0 and no
    /// final XOR (NuttX libc crc32/crc32part).
    ///
    /// Reference: apache/nuttx fs/nxffs (Apache-2.0).
    /// </summary>
    public sealed class NxffsImage
    {
        public const int BlockHeaderSize = 5;
        public const int InodeHeaderSize = 26;
        public const int DataHeaderSize = 10;
        public const int MinData = 16;
        public const int ErasedRun = 128;
        public const int MaxNameLength = 255;
        public const int MinBlockSize = 64;
        public const int MaxBlockSize = 65536;
        public const long MaxSize = 64L * 1024 * 1024;

        public const byte DefaultBlockSizeCode = 0;
        public const byte ErasedFF = 0xFF;
        public const byte Erased00 = 0x00;

        public static readonly byte[] BlockMagic = { (byte)'B', (byte)'l', (byte)'c', (byte)'k' };
        public static readonly byte[] InodeMagic = { (byte)'I', (byte)'n', (byte)'o', (byte)'d' };
        public static readonly byte[] DataMagic = { (byte)'D', (byte)'a', (byte)'t', (byte)'a' };

        private static readonly uint[] CrcTable = BuildCrcTable();

        public sealed class Entry
        {
            public string Name;
            public byte[] NameBytes;
            public byte[] Content;
            public uint Utc;
            public int HeaderOffset;
            public int NameOffset;
            public int DataOffset;
            public uint DataLength;
        }

        private sealed class Inode
        {
            public int HeaderOffset;
            public uint NameOffset;
            public uint DataOffset;
            public uint Utc;
            public uint DataLength;
            public string Name;
            public byte[] NameBytes;
        }

        public readonly byte[] Data;
        public readonly int BlockSize;
        public readonly int BlockCount;
        public readonly byte ErasedState;
        public readonly bool[] BlockGood;
        public readonly bool Complete;
        public readonly Entry[] Entries;
        public readonly int ActiveInodes;
        public readonly int DeletedInodes;

        public long TotalSize => Data.Length;

        private NxffsImage(byte[] Data, int BlockSize, byte ErasedState, bool[] BlockGood,
            bool Complete, Entry[] Entries, int ActiveInodes, int DeletedInodes)
        {
            this.Data = Data;
            this.BlockSize = BlockSize;
            this.BlockCount = Data.Length / BlockSize;
            this.ErasedState = ErasedState;
            this.BlockGood = BlockGood;
            this.Complete = Complete;
            this.Entries = Entries;
            this.ActiveInodes = ActiveInodes;
            this.DeletedInodes = DeletedInodes;
        }

        public static bool Detect(byte[] Raw, int ForcedBlockSize = 0) =>
            TryParse(Raw, ForcedBlockSize) != null;

        private static uint[] BuildCrcTable()
        {
            var Table = new uint[256];
            for (uint I = 0; I < 256; I++)
            {
                uint C = I;
                for (int B = 0; B < 8; B++)
                    C = ((C & 1) != 0) ? ((C >> 1) ^ 0xEDB88320u) : (C >> 1);
                Table[I] = C;
            }
            return Table;
        }

        public static uint Crc32Part(byte[] Data, int Offset, int Length, uint Crc = 0)
        {
            for (int I = 0; I < Length; I++)
                Crc = CrcTable[(Crc ^ Data[Offset + I]) & 0xFF] ^ (Crc >> 8);
            return Crc;
        }

        public static ushort ReadU16(byte[] Data, int Offset) =>
            (ushort)(Data[Offset] | (Data[Offset + 1] << 8));

        public static uint ReadU32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) |
                   (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));

        public static void WriteU16(byte[] Data, int Offset, ushort Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
        }

        public static void WriteU32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
            Data[Offset + 2] = (byte)(Value >> 16);
            Data[Offset + 3] = (byte)(Value >> 24);
        }

        public static string NormalizePath(string Path)
        {
            if (string.IsNullOrEmpty(Path))
                return "";
            Path = Path.Replace('\\', '/');
            while (Path.StartsWith("./"))
                Path = Path.Substring(2);
            while (Path.Contains("//"))
                Path = Path.Replace("//", "/");
            if (Path.StartsWith("/"))
                Path = Path.Substring(1);
            return Path.Trim('/');
        }

        public static string Normalize(string Path) => NormalizePath(Path);

        private static bool IsPowerOfTwo(int Value) =>
            (Value >= MinBlockSize) && (Value <= MaxBlockSize) && ((Value & (Value - 1)) == 0);

        private static bool BlockHeaderMatches(byte[] Raw, int Offset, byte Erased, out bool Good)
        {
            Good = false;
            if ((Offset + BlockHeaderSize) > Raw.Length)
                return false;
            for (int I = 0; I < 4; I++)
                if (Raw[Offset + I] != BlockMagic[I])
                    return false;
            byte State = Raw[Offset + 4];
            if (State == (byte)(Erased ^ 0x44))
            {
                Good = true;
                return true;
            }
            if (State == (byte)(Erased ^ 0x55))
            {
                Good = false;
                return true;
            }
            return false;
        }

        private static bool TryDetectGeometry(byte[] Raw, int BlockSize, out byte Erased)
        {
            Erased = ErasedFF;
            if ((BlockSize < MinBlockSize) || (BlockSize > MaxBlockSize) || !IsPowerOfTwo(BlockSize))
                return false;
            if ((Raw.Length < BlockSize) || (Raw.Length % BlockSize != 0))
                return false;

            if (!BlockHeaderMatches(Raw, 0, ErasedFF, out _) &&
                !BlockHeaderMatches(Raw, 0, Erased00, out _))
                return false;
            Erased = BlockHeaderMatches(Raw, 0, ErasedFF, out _) ? ErasedFF : Erased00;

            for (int Off = 0; Off < Raw.Length; Off += BlockSize)
                if (!BlockHeaderMatches(Raw, Off, Erased, out _))
                    return false;
            return true;
        }

        private static int DetectBlockSize(byte[] Raw)
        {
            for (int Bs = MinBlockSize; Bs <= MaxBlockSize; Bs <<= 1)
            {
                if ((Raw.Length % Bs != 0) || (Raw.Length < Bs))
                    continue;
                if (TryDetectGeometry(Raw, Bs, out _))
                    return Bs;
            }
            return 0;
        }

        private static bool ByteAt(byte[] Raw, int Offset, byte[] Pattern)
        {
            if ((Offset < 0) || (Offset + Pattern.Length > Raw.Length))
                return false;
            for (int I = 0; I < Pattern.Length; I++)
                if (Raw[Offset + I] != Pattern[I])
                    return false;
            return true;
        }

        private static bool TryParseInode(byte[] Raw, int BlockSize, byte Erased, int Offset,
            out Inode Entry, out bool Deleted)
        {
            Entry = null;
            Deleted = false;
            if ((Offset + InodeHeaderSize) > Raw.Length)
                return false;

            byte State = Raw[Offset + 4];
            byte FileState = (byte)(Erased ^ 0x22);
            byte DeletedState = (byte)(Erased ^ 0xAA);
            if ((State != FileState) && (State != DeletedState))
                return false;

            int NameLen = Raw[Offset + 5];
            uint NameOffset = ReadU32(Raw, Offset + 6);
            uint DataOffset = ReadU32(Raw, Offset + 10);
            uint Utc = ReadU32(Raw, Offset + 14);
            uint ExpectedCrc = ReadU32(Raw, Offset + 18);
            uint DataLength = ReadU32(Raw, Offset + 22);

            if ((NameLen == 0) || (NameLen > MaxNameLength))
                return false;
            if ((NameOffset > int.MaxValue) || (DataOffset > int.MaxValue))
                return false;
            if (NameOffset + (uint)NameLen > (uint)Raw.Length)
                return false;
            // A real NXFFS name is always stored contiguously inside one
            // logical block (never across a block header).
            if (!((NameOffset >= BlockHeaderSize) &&
                  ((NameOffset % (uint)BlockSize) + (uint)NameLen <= (uint)BlockSize)))
                return false;

            int NameStart = (int)NameOffset;
            // Header CRC is computed with state = erased state and crc = 0.
            byte[] Header = new byte[InodeHeaderSize];
            Buffer.BlockCopy(Raw, Offset, Header, 0, InodeHeaderSize);
            Header[4] = Erased;
            Header[18] = 0; Header[19] = 0; Header[20] = 0; Header[21] = 0;
            uint Crc = Crc32Part(Header, 0, InodeHeaderSize, 0);
            Crc = Crc32Part(Raw, NameStart, NameLen, Crc);
            if (Crc != ExpectedCrc)
                return false;

            if (State == DeletedState)
            {
                Deleted = true;
                return true;
            }

            string Name;
            try
            {
                Name = new UTF8Encoding(false, true).GetString(Raw, NameStart, NameLen);
            }
            catch
            {
                return false;
            }
            if (Name.IndexOf('\0') >= 0 || Name.IndexOf('/') >= 0 || Name.IndexOf('\\') >= 0)
                return false;

            Entry = new Inode
            {
                HeaderOffset = Offset,
                NameOffset = NameOffset,
                DataOffset = DataOffset,
                Utc = Utc,
                DataLength = DataLength,
                Name = Name,
                NameBytes = new byte[NameLen]
            };
            Buffer.BlockCopy(Raw, NameStart, Entry.NameBytes, 0, NameLen);
            return true;
        }

        private static bool TryFindDataHeader(byte[] Raw, int BlockSize, bool[] BlockGood,
            int StartOffset, out int HeaderOffset, out int DataLength)
        {
            HeaderOffset = 0;
            DataLength = 0;
            int BlockCount = Raw.Length / BlockSize;
            if (StartOffset < 0)
                return false;
            int Block = StartOffset / BlockSize;
            int Pos = StartOffset % BlockSize;
            if (Pos < BlockHeaderSize)
                Pos = BlockHeaderSize;

            while (Block < BlockCount)
            {
                if (!BlockGood[Block])
                {
                    Block++;
                    Pos = BlockHeaderSize;
                    continue;
                }
                int Base = Block * BlockSize;
                int Last = BlockSize - DataHeaderSize;
                for (; Pos <= Last; Pos++)
                {
                    int Abs = Base + Pos;
                    if (!ByteAt(Raw, Abs, DataMagic))
                        continue;
                    int DLen = ReadU16(Raw, Abs + 8);
                    if ((Pos + DataHeaderSize + DLen) > BlockSize)
                        continue;
                    uint Expected = ReadU32(Raw, Abs + 4);
                    byte[] Header = new byte[DataHeaderSize];
                    Buffer.BlockCopy(Raw, Abs, Header, 0, DataHeaderSize);
                    Header[4] = 0; Header[5] = 0; Header[6] = 0; Header[7] = 0;
                    uint Crc = Crc32Part(Header, 0, DataHeaderSize, 0);
                    Crc = Crc32Part(Raw, Abs + DataHeaderSize, DLen, Crc);
                    if (Crc != Expected)
                        continue;
                    HeaderOffset = Abs;
                    DataLength = DLen;
                    return true;
                }
                Block++;
                Pos = BlockHeaderSize;
            }
            return false;
        }

        private static byte[] ReadContent(byte[] Raw, int BlockSize, bool[] BlockGood,
            Inode Inode, ref bool Complete)
        {
            if (Inode.DataLength == 0)
                return Array.Empty<byte>();
            if (Inode.DataLength > int.MaxValue || Inode.DataOffset == 0 ||
                Inode.DataOffset >= (uint)Raw.Length)
            {
                Complete = false;
                return Array.Empty<byte>();
            }

            byte[] Content = new byte[(int)Inode.DataLength];
            int Filled = 0;
            int SearchOffset = (int)Inode.DataOffset;
            while (Filled < Content.Length)
            {
                if (!TryFindDataHeader(Raw, BlockSize, BlockGood, SearchOffset,
                        out int HeaderOffset, out int DataLength))
                {
                    Complete = false;
                    break;
                }
                int Take = Math.Min(DataLength, Content.Length - Filled);
                if (Take > 0)
                {
                    Buffer.BlockCopy(Raw, HeaderOffset + DataHeaderSize, Content, Filled, Take);
                    Filled += Take;
                }
                if (HeaderOffset + DataHeaderSize + DataLength <= SearchOffset)
                {
                    Complete = false;
                    break;
                }
                SearchOffset = HeaderOffset + DataHeaderSize + DataLength;
                if ((DataLength == 0) && (Filled < Content.Length))
                {
                    Complete = false;
                    break;
                }
            }
            if (Filled < Content.Length)
            {
                Array.Resize(ref Content, Filled);
                Complete = false;
            }
            return Content;
        }

        public static NxffsImage TryParse(byte[] Raw, int ForcedBlockSize = 0)
        {
            if ((Raw == null) || (Raw.Length < MinBlockSize) || (Raw.Length > MaxSize))
                return null;

            int BlockSize;
            byte Erased;
            if (ForcedBlockSize > 0)
            {
                BlockSize = ForcedBlockSize;
                if (!TryDetectGeometry(Raw, BlockSize, out Erased))
                    return null;
            }
            else
            {
                BlockSize = DetectBlockSize(Raw);
                if (BlockSize == 0)
                    return null;
                if (!TryDetectGeometry(Raw, BlockSize, out Erased))
                    return null;
            }

            int BlockCount = Raw.Length / BlockSize;
            bool[] BlockGood = new bool[BlockCount];
            for (int B = 0; B < BlockCount; B++)
                BlockHeaderMatches(Raw, B * BlockSize, Erased, out BlockGood[B]);

            bool Complete = true;
            var Inodes = new List<Inode>();
            var SeenNames = new HashSet<string>(StringComparer.Ordinal);
            int DeletedCount = 0;

            // Scan every good block for inode headers. The header must lie
            // completely inside one block; CRC validates against false magic.
            for (int B = 0; B < BlockCount; B++)
            {
                if (!BlockGood[B])
                    continue;
                int Base = B * BlockSize;
                int Last = BlockSize - InodeHeaderSize;
                for (int Pos = BlockHeaderSize; Pos <= Last; Pos++)
                {
                    int Abs = Base + Pos;
                    if (!ByteAt(Raw, Abs, InodeMagic))
                        continue;
                    if (!TryParseInode(Raw, BlockSize, Erased, Abs, out Inode Inode, out bool Deleted))
                        continue;
                    if (Deleted)
                    {
                        DeletedCount++;
                        continue;
                    }
                    if (!SeenNames.Add(Inode.Name))
                    {
                        Complete = false;
                        continue;
                    }
                    Inodes.Add(Inode);
                }
            }

            var Entries = new List<Entry>();
            foreach (var Inode in Inodes)
            {
                byte[] Content = ReadContent(Raw, BlockSize, BlockGood, Inode, ref Complete);
                Entries.Add(new Entry
                {
                    Name = Inode.Name,
                    NameBytes = Inode.NameBytes,
                    Content = Content,
                    Utc = Inode.Utc,
                    HeaderOffset = Inode.HeaderOffset,
                    NameOffset = (int)Inode.NameOffset,
                    DataOffset = (int)Inode.DataOffset,
                    DataLength = Inode.DataLength
                });
            }

            return new NxffsImage(Raw, BlockSize, Erased, BlockGood, Complete,
                Entries.ToArray(), Inodes.Count, DeletedCount);
        }
    }
}
