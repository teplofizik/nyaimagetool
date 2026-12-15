using System;
using System.Collections.Generic;

namespace NyaFsSonyEricsson
{
    /// <summary>
    /// Sony Ericsson "BABE" firmware container (A1/A2 platforms, `.mbn`/`.fbn`).
    ///
    /// Little-endian header (0x380 bytes for version 3/4):
    ///   u16 sig = 0xBEBA ("BA BE"), u8 unk, u8 version (2..4)
    ///   u32 color (0 = red, 0x60 = brown), u32 platform, u32 z1, u32 cid, u32 clr
    ///   u32 f0[9], u8 certplace[488], prologue fields, hash1[128], flags,
    ///   payloadstart, payloadsize1 (block count), payloadsize2, flags2, hash2[128]
    ///
    /// After the header there is a per-block hash table (1 byte for version <= 3,
    /// 20 bytes of SHA-1 for version 4); blocks follow:
    ///   u32 load address, u32 size, data
    ///
    /// `version <= 2` uses a fixed 0x480-byte header. DB3150 (A2, K850/W910) uses
    /// `version 0`, platform `0x200` and a **0x2880-byte header**; its block table
    /// is followed until EOF (there is no block count field). The blocks are
    /// code/data segments for the phone flash (e.g. `0x44020000` code,
    /// `0x45400000` semcfs, `0x63340000` DB3150 FS).
    ///
    /// Reference: farid1991/seftool `src/emp/v3/babe.{c,h}` (GPL-2.0).
    /// </summary>
    public sealed class BabeImage
    {
        public const ushort Magic = 0xBEBA;
        public const uint PlatformDb3150 = 0x00000200;
        public const long Db3150HeaderSize = 0x2880;
        public const int MaxBlocks = 8192;
        public const long MaxSize = 512L * 1024 * 1024;
        public const long MaxSegmentSize = 512L * 1024 * 1024;

        public sealed class Block
        {
            public uint Address;
            public long Offset;
            public uint Size;
        }

        public readonly byte Version;
        public readonly byte Unknown;
        public readonly uint Color;
        public readonly uint Platform;
        public readonly uint Cid;
        public readonly uint BlocksCount;
        public readonly long HeaderSize;
        public readonly Block[] Blocks;
        public readonly byte[] Raw;

        private BabeImage(byte[] Raw, byte Version, byte Unknown, uint Color, uint Platform, uint Cid,
            uint BlocksCount, long HeaderSize, Block[] Blocks)
        {
            this.Raw = Raw;
            this.Version = Version;
            this.Unknown = Unknown;
            this.Color = Color;
            this.Platform = Platform;
            this.Cid = Cid;
            this.BlocksCount = BlocksCount;
            this.HeaderSize = HeaderSize;
            this.Blocks = Blocks;
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static BabeImage TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < 0x380) || (Data.Length > MaxSize))
                return null;

            if (ReadU16(Data, 0) != Magic)
                return null;

            var Unknown = Data[2];
            var Version = Data[3];
            if (((Version < 2) || (Version > 4)) && (Version != 0))
                return null;

            var Color = ReadU32(Data, 4);
            var Platform = ReadU32(Data, 8);
            var Cid = ReadU32(Data, 16);

            // DB3150 (A2, K850/W910) keeps the signature but uses version 0 and a
            // much larger 0x2880-byte header. The block count is not stored in the
            // header, so the table is followed until EOF.
            if ((Version == 0) && (Platform == PlatformDb3150))
                return ParseDb3150(Data, Unknown, Color, Platform, Cid);

            var Count = ReadU32(Data, 0x2E8);
            if ((Count == 0) || (Count > MaxBlocks))
                return null;

            var HashSize = (Version >= 4) ? 20 : 1;
            var HeaderSize = (Version <= 2) ? 0x480L : 0x380L + (long)Count * HashSize;
            if ((HeaderSize >= Data.Length) || (HeaderSize > Int32.MaxValue))
                return null;

            var Blocks = new List<Block>();
            var Position = HeaderSize;

            for (var I = 0; I < Count; I++)
            {
                if (Position + 8 > Data.Length)
                    return null;

                var Address = ReadU32(Data, (int)Position);
                var Size = ReadU32(Data, (int)Position + 4);
                Position += 8;

                if ((Size == 0) || (Size > Int32.MaxValue) || (Position + Size > Data.Length))
                    return null;

                Blocks.Add(new Block { Address = Address, Offset = Position, Size = Size });
                Position += Size;
            }

            // The samples end exactly at EOF; tolerate a small trailer only.
            if (Data.Length - Position > 16)
                return null;

            return new BabeImage(Data, Version, Unknown, Color, Platform, Cid, Count, HeaderSize, Blocks.ToArray());
        }

        private static BabeImage ParseDb3150(byte[] Data, byte Unknown, uint Color, uint Platform, uint Cid)
        {
            if (Data.Length <= Db3150HeaderSize)
                return null;

            var Blocks = new List<Block>();
            long Position = Db3150HeaderSize;

            while (Position + 8 <= Data.Length)
            {
                var Address = ReadU32(Data, (int)Position);
                var Size = ReadU32(Data, (int)Position + 4);
                Position += 8;

                if ((Size == 0) || (Size > Int32.MaxValue) || (Position + Size > Data.Length))
                    return null;

                Blocks.Add(new Block { Address = Address, Offset = Position, Size = Size });
                Position += Size;
            }

            if ((Blocks.Count == 0) || (Blocks.Count > MaxBlocks))
                return null;

            if (Data.Length - Position > 16)
                return null;

            return new BabeImage(Data, 0, Unknown, Color, Platform, Cid, (uint)Blocks.Count,
                Db3150HeaderSize, Blocks.ToArray());
        }

        /// <summary>
        /// Rebuilds the dense semcfs segment image from the
        /// BABE blocks. The first (lowest-address) block carries the FS header with
        /// the segment start/end; every block is placed at its load address.
        /// Returns null when the payload is not a supported semcfs image.
        /// </summary>
        public byte[] TryBuildSemcfsSegment()
        {
            if ((Blocks == null) || (Blocks.Length == 0))
                return null;

            // DB3150 has no separate FS header inside the payload: the flash image
            // itself is the filesystem, with the block map table at its end.
            if ((Version == 0) && (Platform == PlatformDb3150))
            {
                long DenseFirst = long.MaxValue;
                long DenseLast = 0;
                foreach (var B in Blocks)
                {
                    var BlockStart = (long)B.Address;
                    var BlockEnd = BlockStart + B.Size;
                    if (BlockStart < DenseFirst) DenseFirst = BlockStart;
                    if (BlockEnd > DenseLast) DenseLast = BlockEnd;
                }

                var DenseLength = DenseLast - DenseFirst;
                if ((DenseLength <= 0) || (DenseLength > MaxSegmentSize))
                    return null;

                var Dense = new byte[DenseLength];
                foreach (var B in Blocks)
                {
                    var Offset = (long)B.Address - DenseFirst;
                    if ((Offset < 0) || (Offset + B.Size > DenseLength))
                        continue;

                    Buffer.BlockCopy(Raw, (int)B.Offset, Dense, (int)Offset, (int)B.Size);
                }

                return Dense;
            }

            // The FS payload may be combined with code blocks (a full MBN), so find
            // the block that carries a semcfs header instead of assuming the lowest
            // address is the filesystem. DB2020 uses v26 (0x1000 blocks), DB2010
            // uses v23 (0x400 blocks).
            Block First = null;
            ushort SemcfsVersion = 0;
            foreach (var B in Blocks)
            {
                if ((B.Offset < 0) || (B.Offset + 0x200 > Raw.Length))
                    continue;

                if (ReadU16(Raw, (int)B.Offset) != SemcfsImage.HeaderMagic)
                    continue;

                var Version = ReadU16(Raw, (int)B.Offset + 2);
                if ((Version == SemcfsImage.Version26) || (Version == SemcfsImage.Version23))
                {
                    First = B;
                    SemcfsVersion = Version;
                    break;
                }
            }

            if (First == null)
                return null;

            uint Start;
            uint End;
            ushort BlockSize;
            if (SemcfsVersion == SemcfsImage.Version26)
            {
                Start = ReadU32(Raw, (int)First.Offset + 0x10);
                End = ReadU32(Raw, (int)First.Offset + 0x18);
                BlockSize = ReadU16(Raw, (int)First.Offset + 0x24);
            }
            else
            {
                Start = ReadU32(Raw, (int)First.Offset + 0x08);
                End = ReadU32(Raw, (int)First.Offset + 0x0C);
                BlockSize = 0x400;
            }

            if (((BlockSize != 0x1000) && (BlockSize != 0x400)) || (End < Start))
                return null;

            var Length = (long)End - Start + 1;
            if ((Length <= 0) || (Length > MaxSegmentSize))
                return null;

            var Segment = new byte[Length];
            foreach (var B in Blocks)
            {
                if (B.Address < Start)
                    continue;

                var Relative = (long)B.Address - Start;
                if ((Relative < 0) || (Relative + B.Size > Length))
                    continue;

                Buffer.BlockCopy(Raw, (int)B.Offset, Segment, (int)Relative, (int)B.Size);
            }

            return Segment;
        }

        private static ushort ReadU16(byte[] Data, int Offset) =>
            (ushort)(Data[Offset] | (Data[Offset + 1] << 8));

        private static uint ReadU32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));
    }
}
