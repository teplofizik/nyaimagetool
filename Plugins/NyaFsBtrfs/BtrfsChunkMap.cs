using System;
using System.Collections.Generic;

namespace NyaFsBtrfs
{
    /// <summary>
    /// Logical to physical mapping built from the superblock system chunk array
    /// and the chunk tree. Single, DUP, RAID1 and RAID0/RAID10 layouts are
    /// supported; RAID5/6 images are rejected.
    /// </summary>
    internal sealed class BtrfsChunkMap
    {
        internal sealed class Chunk
        {
            public ulong Start;
            public ulong Length;
            public ulong StripeLength;
            public ulong Type;
            public ushort SubStripes;
            public ulong[] DeviceIds = Array.Empty<ulong>();
            public ulong[] Offsets = Array.Empty<ulong>();

            public int DataStripes => SubStripes > 1
                ? Math.Max(1, DeviceIds.Length / SubStripes)
                : DeviceIds.Length;
        }

        private readonly byte[] Data;
        private readonly List<Chunk> Chunks = new List<Chunk>();

        public IReadOnlyList<Chunk> All => Chunks;

        public BtrfsChunkMap(byte[] Data)
        {
            this.Data = Data;
        }

        public void Add(ulong Start, byte[] Item)
        {
            if (Item.Length < 48)
                throw new InvalidOperationException("Btrfs: truncated chunk item");

            ushort Stripes = BtrfsFormat.U16(Item, 44);
            if ((Stripes == 0) || (Item.Length < 48 + Stripes * 32))
                throw new InvalidOperationException("Btrfs: invalid chunk stripe count");

            var C = new Chunk
            {
                Start = Start,
                Length = BtrfsFormat.U64(Item, 0),
                StripeLength = BtrfsFormat.U64(Item, 16),
                Type = BtrfsFormat.U64(Item, 24),
                SubStripes = BtrfsFormat.U16(Item, 46),
                DeviceIds = new ulong[Stripes],
                Offsets = new ulong[Stripes]
            };

            for (int I = 0; I < Stripes; I++)
            {
                C.DeviceIds[I] = BtrfsFormat.U64(Item, 48 + I * 32);
                C.Offsets[I] = BtrfsFormat.U64(Item, 56 + I * 32);
            }

            if ((C.Type & (BtrfsFormat.ChunkTypeRaid5 | BtrfsFormat.ChunkTypeRaid6)) != 0)
                throw new NotSupportedException("Btrfs RAID5/RAID6 chunks are not supported");

            Chunks.Add(C);
        }

        public void Sort()
        {
            Chunks.Sort((A, B) => A.Start.CompareTo(B.Start));
        }

        public Chunk Find(ulong Logical)
        {
            int Low = 0;
            int High = Chunks.Count - 1;
            while (Low <= High)
            {
                int Mid = (Low + High) / 2;
                var C = Chunks[Mid];
                if (Logical < C.Start)
                    High = Mid - 1;
                else if (Logical >= C.Start + C.Length)
                    Low = Mid + 1;
                else
                    return C;
            }
            return null;
        }

        public bool IsComplete { get; private set; } = true;

        /// <summary>Reads up to Count bytes at a logical address; missing tails read as zeros.</summary>
        public byte[] Read(ulong Logical, long Count)
        {
            if (Count <= 0)
                return Array.Empty<byte>();

            var Result = new byte[Count];
            long Done = 0;

            while (Done < Count)
            {
                var C = Find(Logical);
                if (C == null)
                {
                    IsComplete = false;
                    break;
                }

                ulong Delta = Logical - C.Start;
                ulong RemainInChunk = C.Length - Delta;
                int Take = (int)Math.Min((ulong)(Count - Done), RemainInChunk);

                ulong Physical;
                if (((C.Type & BtrfsFormat.ChunkTypeRaid0) != 0) ||
                    ((C.Type & BtrfsFormat.ChunkTypeRaid10) != 0))
                {
                    int DataStripes = C.DataStripes;
                    ulong StripeLength = C.StripeLength == 0 ? 65536 : C.StripeLength;
                    int Stripe = (int)((Delta / StripeLength) % (ulong)DataStripes);
                    ulong Base = (Delta / (StripeLength * (ulong)DataStripes)) * StripeLength;
                    Physical = C.Offsets[Stripe] + Base + (Delta % StripeLength);
                    Take = (int)Math.Min((ulong)Take, StripeLength - (Delta % StripeLength));
                }
                else
                {
                    Physical = C.Offsets[0] + Delta;
                }

                long Available = (long)Data.LongLength - (long)Physical;
                int Copy = Available <= 0 ? 0 : (int)Math.Min(Take, Available);
                if (Copy > 0)
                    Array.Copy(Data, (long)Physical, Result, Done, Copy);
                if (Copy < Take)
                    IsComplete = false;

                Done += Take;
                Logical += (ulong)Take;
            }

            return Result;
        }
    }
}
