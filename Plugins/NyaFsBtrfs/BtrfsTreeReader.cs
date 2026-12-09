using System;
using System.Collections.Generic;
using System.Security.Cryptography;

namespace NyaFsBtrfs
{
    internal struct BtrfsKey
    {
        public ulong ObjectId;
        public byte Type;
        public ulong Offset;

        public override string ToString() => $"({ObjectId},{Type},{Offset})";
    }

    internal sealed class BtrfsItem
    {
        public BtrfsKey Key;
        public byte[] Data;
    }

    /// <summary>
    /// Reads Btrfs tree blocks through the chunk map, verifies their checksums
    /// and enumerates the key/item pairs of a tree.
    /// </summary>
    internal sealed class BtrfsTreeReader
    {
        private readonly BtrfsChunkMap Map;
        private readonly int NodeSize;
        private readonly int CsumType;
        private readonly byte[] FsId;
        private readonly byte[] MetadataUuid;
        private readonly bool UseMetadataUuid;

        private static readonly uint[] Crc32cTable = BuildCrc32cTable();

        public bool Corrupt { get; private set; }
        public bool IsComplete => !Corrupt && Map.IsComplete;

        public BtrfsTreeReader(BtrfsChunkMap Map, int NodeSize, int CsumType,
            byte[] FsId, byte[] MetadataUuid, bool UseMetadataUuid)
        {
            this.Map = Map;
            this.NodeSize = NodeSize;
            this.CsumType = CsumType;
            this.FsId = FsId;
            this.MetadataUuid = MetadataUuid;
            this.UseMetadataUuid = UseMetadataUuid;
        }

        public byte[] ReadNode(ulong Logical)
        {
            var Raw = Map.Read(Logical, NodeSize);
            if (Raw.Length < NodeSize)
                throw new InvalidOperationException(
                    $"Btrfs: tree block {Logical} is beyond the end of the image");

            if (!VerifyChecksum(Raw))
                Corrupt = true;

            var ExpectedFsid = UseMetadataUuid ? MetadataUuid : FsId;
            if (!SameBytes(Raw, 32, ExpectedFsid))
                Corrupt = true;

            ulong Bytenr = BtrfsFormat.U64(Raw, 48);
            if (Bytenr != Logical)
                throw new InvalidOperationException(
                    $"Btrfs: tree block at {Logical} reports address {Bytenr}");

            return Raw;
        }

        public int LevelOf(byte[] Raw) => Raw[100];

        public IEnumerable<BtrfsItem> Enumerate(ulong Bytenr)
        {
            var Raw = ReadNode(Bytenr);
            int Level = Raw[100];
            int Count = (int)BtrfsFormat.U32(Raw, 96);

            if ((Level < 0) || (Level > BtrfsFormat.MaxTreeLevel))
                throw new InvalidOperationException($"Btrfs: invalid tree level {Level}");
            if ((Count < 0) || ((long)BtrfsFormat.HeaderSize + (long)Count * BtrfsFormat.ItemSize >
                NodeSize))
                throw new InvalidOperationException("Btrfs: invalid item count in a tree block");

            if (Level == 0)
            {
                int DataStart = BtrfsFormat.HeaderSize + Count * BtrfsFormat.ItemSize;
                for (int I = 0; I < Count; I++)
                {
                    long Pos = BtrfsFormat.HeaderSize + I * BtrfsFormat.ItemSize;
                    var Key = new BtrfsKey
                    {
                        ObjectId = BtrfsFormat.U64(Raw, Pos),
                        Type = Raw[Pos + 8],
                        Offset = BtrfsFormat.U64(Raw, Pos + 9)
                    };

                    long Offset = BtrfsFormat.HeaderSize + BtrfsFormat.U32(Raw, Pos + 17);
                    long Size = BtrfsFormat.U32(Raw, Pos + 21);
                    if ((Offset < DataStart) || (Size < 0) || (Offset + Size > NodeSize))
                        throw new InvalidOperationException("Btrfs: invalid leaf item range");

                    var Data = new byte[Size];
                    Array.Copy(Raw, Offset, Data, 0, Size);
                    yield return new BtrfsItem { Key = Key, Data = Data };
                }
            }
            else
            {
                for (int I = 0; I < Count; I++)
                {
                    long Pos = BtrfsFormat.HeaderSize + I * BtrfsFormat.NodePtrSize;
                    ulong Child = BtrfsFormat.U64(Raw, Pos + 17);
                    foreach (var Item in Enumerate(Child))
                        yield return Item;
                }
            }
        }

        private bool VerifyChecksum(byte[] Raw)
        {
            switch (CsumType)
            {
                case 0:
                    {
                        uint Stored = BtrfsFormat.U32(Raw, 0);
                        uint Calc = Crc32c(Raw, 32, Raw.Length - 32);
                        return Stored == Calc;
                    }
                case 2:
                    {
                        using var Sha = SHA256.Create();
                        var Hash = Sha.ComputeHash(Raw, 32, Raw.Length - 32);
                        return SameBytes(Raw, 0, Hash);
                    }
                default:
                    // xxhash64 and blake2b are not verified yet.
                    return true;
            }
        }

        public static uint Crc32c(byte[] Data, int Offset, int Count)
        {
            return Crc32cRaw(0xFFFFFFFF, Data, Offset, Count) ^ 0xFFFFFFFF;
        }

        /// <summary>Running CRC32C without the final xor (Btrfs name hashes).</summary>
        public static uint Crc32cRaw(uint Seed, byte[] Data, int Offset, int Count)
        {
            uint Crc = Seed;
            for (int I = 0; I < Count; I++)
                Crc = Crc32cTable[(Crc ^ Data[Offset + I]) & 0xFF] ^ (Crc >> 8);
            return Crc;
        }

        private static uint[] BuildCrc32cTable()
        {
            var Table = new uint[256];
            for (uint I = 0; I < 256; I++)
            {
                uint C = I;
                for (int B = 0; B < 8; B++)
                    C = (C >> 1) ^ ((C & 1) != 0 ? 0x82F63B78u : 0u);
                Table[I] = C;
            }
            return Table;
        }

        private static bool SameBytes(byte[] Data, int Offset, byte[] Expected)
        {
            if (Expected == null)
                return true;
            for (int I = 0; I < Expected.Length; I++)
                if (Data[Offset + I] != Expected[I])
                    return false;
            return true;
        }
    }
}
