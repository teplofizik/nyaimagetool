using System;
using System.Buffers.Binary;

namespace NyaFsBfs
{
    /// <summary>
    /// In-memory replay of the BFS journal (the circular log area described by
    /// the superblock's log_blocks/log_start/log_end).
    ///
    /// A log entry is a sequence of run_array blocks. Each run_array is stored
    /// in one log block and is immediately followed by the data blocks for all
    /// of its runs, in run order. Replay walks log_start .. log_end, copying
    /// those blocks to the target block addresses, wrapping at the end of the
    /// log run. The on-disk image passed to the reader is never modified.
    /// </summary>
    internal static class BfsJournalReplay
    {
        private const int SuperBlockOffset = 512;
        private const uint Magic1 = 0x42465331;
        private const uint ByteOrderLittle = 0x42494745;
        private const uint Magic2 = 0xDD121031;
        private const uint Magic3 = 0x15B6830E;
        private const uint DiskClean = 0x434C454E; // 'CLEN'
        private const uint DiskDirty = 0x44495254; // 'DIRT'

        internal sealed class Result
        {
            public bool Present;
            public bool Dirty;
            public bool Replayed;
            public int ReplayedBlocks;
            public string Error;
            public byte[] Image;
        }

        private struct BlockRun
        {
            public int Ag;
            public ushort Start;
            public ushort Length;
        }

        public static Result TryReplay(byte[] Data)
        {
            var Res = new Result();
            try
            {
                Replay(Data, Res);
            }
            catch (Exception E)
            {
                Res.Error = E.Message;
                Res.Replayed = false;
                Res.ReplayedBlocks = 0;
                Res.Image = null;
            }
            return Res;
        }

        private static void Replay(byte[] Data, Result Res)
        {
            if ((Data == null) || (Data.Length < SuperBlockOffset + 0x84))
                return;

            int Sb = SuperBlockOffset;
            uint BlockSize = ReadU32(Data, Sb + 0x28);
            uint BlockShift = ReadU32(Data, Sb + 0x2C);
            long NumBlocks = ReadI64(Data, Sb + 0x30);
            int AgShift = ReadI32(Data, Sb + 0x4C);
            int NumAgs = ReadI32(Data, Sb + 0x50);
            uint Flags = ReadU32(Data, Sb + 0x54);
            int LogAg = ReadI32(Data, Sb + 0x58);
            ushort LogStartBlock = ReadU16(Data, Sb + 0x5C);
            ushort LogLength = ReadU16(Data, Sb + 0x5E);
            long LogStart = ReadI64(Data, Sb + 0x60);
            long LogEnd = ReadI64(Data, Sb + 0x68);

            if ((BlockSize < 1024) || (BlockSize > 8192) || ((BlockSize & (BlockSize - 1)) != 0) ||
                (BlockShift > 13) || ((1u << (int)BlockShift) != BlockSize) ||
                (NumBlocks <= 0) || ((long)BlockSize * NumBlocks > Data.Length) ||
                (AgShift < 1) || (AgShift > 16) || (NumAgs < 1))
                return;

            long GroupBlocks = 1L << AgShift;
            if ((LogAg < 0) || (LogAg >= NumAgs) || (LogLength == 0) ||
                (LogStartBlock >= GroupBlocks) ||
                ((long)LogStartBlock + LogLength > GroupBlocks))
                return;

            long LogBase = ((long)LogAg << AgShift) | LogStartBlock;
            if ((LogBase < 0) || (LogBase + LogLength > NumBlocks))
                return;

            Res.Present = true;
            if ((LogStart != LogEnd) || (Flags == DiskDirty))
                Res.Dirty = true;

            if (LogStart == LogEnd)
                return;

            int LogSize = LogLength;
            if ((LogStart < 0) || (LogEnd < 0))
                throw new InvalidOperationException("BFS journal has negative log pointers");

            int Start = (int)(LogStart % LogSize);
            int End = (int)(LogEnd % LogSize);
            if (Start == End)
                throw new InvalidOperationException("BFS journal pointers wrap to the same block");

            int MaxRunsStored = Math.Min((int)(BlockSize - 8) / 8, 127);
            if (MaxRunsStored <= 1)
                throw new InvalidOperationException("BFS block size is too small for a journal run array");

            byte[] Image = (byte[])Data.Clone();
            int Cur = Start;
            int Last = -1;
            int Entries = 0;
            int AppliedBlocks = 0;
            long MaxEntries = Math.Max((long)LogSize, 1);

            while (Cur != End)
            {
                if (Cur == Last)
                    throw new InvalidOperationException("BFS journal replay did not advance");
                Last = Cur;
                if (++Entries > MaxEntries)
                    throw new InvalidOperationException("BFS journal has too many entries");

                byte[] Header = ReadLogBlock(Data, LogBase, Cur, LogSize, BlockSize);
                int Count = ReadI32(Header, 0);
                int StoredMaxRuns = ReadI32(Header, 4);
                if (StoredMaxRuns != MaxRunsStored)
                    throw new InvalidOperationException("BFS journal run array has an invalid maximum run count");
                if ((Count <= 0) || (Count > MaxRunsStored - 1))
                    throw new InvalidOperationException("BFS journal run array has an invalid run count");
                if (8 + Count * 8 > BlockSize)
                    throw new InvalidOperationException("BFS journal run array is truncated");

                var Runs = new BlockRun[Count];
                long DataBlocks = 0;
                for (int I = 0; I < Count; I++)
                {
                    int Off = 8 + I * 8;
                    var Run = new BlockRun
                    {
                        Ag = ReadI32(Header, Off),
                        Start = ReadU16(Header, Off + 4),
                        Length = ReadU16(Header, Off + 6)
                    };
                    if ((Run.Ag < 0) || (Run.Ag >= NumAgs) || (Run.Length == 0) ||
                        (Run.Start >= GroupBlocks) ||
                        ((long)Run.Start + Run.Length > GroupBlocks))
                        throw new InvalidOperationException("BFS journal run array contains an invalid block run");
                    long Target = ((long)Run.Ag << AgShift) | Run.Start;
                    if ((Target < 0) || (Target + Run.Length > NumBlocks))
                        throw new InvalidOperationException("BFS journal target run is outside the volume");
                    Runs[I] = Run;
                    DataBlocks += Run.Length;
                }

                int Pos = (Cur + 1) % LogSize;
                for (int I = 0; I < Count; I++)
                {
                    long Target = ((long)Runs[I].Ag << AgShift) | Runs[I].Start;
                    for (int J = 0; J < Runs[I].Length; J++)
                    {
                        byte[] Block = ReadLogBlock(Data, LogBase, Pos, LogSize, BlockSize);
                        long TargetBlock = Target + J;
                        if (TargetBlock == 0)
                            ValidateSuperBlockBlock(Block, BlockSize);

                        long Offset = TargetBlock * BlockSize;
                        if ((Offset < 0) || (Offset + BlockSize > Image.Length))
                            throw new InvalidOperationException("BFS journal target block is outside the image");
                        Array.Copy(Block, 0, Image, (int)Offset, (int)BlockSize);

                        AppliedBlocks++;
                        Pos = (Pos + 1) % LogSize;
                    }
                }

                long Advance = 1 + DataBlocks;
                Cur = (int)((Cur + Advance) % LogSize);
            }

            if (AppliedBlocks == 0)
                throw new InvalidOperationException("BFS journal contains no data blocks");

            Res.Image = Image;
            Res.Replayed = true;
            Res.ReplayedBlocks = AppliedBlocks;
        }

        private static byte[] ReadLogBlock(byte[] Data, long LogBase, int RingPos, int LogSize, uint BlockSize)
        {
            if ((RingPos < 0) || (RingPos >= LogSize))
                throw new InvalidOperationException("BFS journal block index is out of range");
            long Block = LogBase + RingPos;
            long Offset = Block * BlockSize;
            if ((Offset < 0) || (Offset + BlockSize > Data.Length))
                throw new InvalidOperationException("BFS journal block is outside the image");
            var Result = new byte[BlockSize];
            Array.Copy(Data, (int)Offset, Result, 0, (int)BlockSize);
            return Result;
        }

        private static void ValidateSuperBlockBlock(byte[] Block, uint BlockSize)
        {
            if (Block.Length < SuperBlockOffset + 0x84)
                throw new InvalidOperationException("BFS journal superblock block is truncated");
            int Sb = SuperBlockOffset;
            if ((ReadU32(Block, Sb + 0x20) != Magic1) ||
                (ReadU32(Block, Sb + 0x24) != ByteOrderLittle) ||
                (ReadU32(Block, Sb + 0x44) != Magic2) ||
                (ReadU32(Block, Sb + 0x70) != Magic3) ||
                (ReadU32(Block, Sb + 0x28) != BlockSize))
                throw new InvalidOperationException("BFS journal contains an invalid superblock");
        }

        private static ushort ReadU16(byte[] Data, int Offset) =>
            BinaryPrimitives.ReadUInt16LittleEndian(Data.AsSpan(Offset));
        private static uint ReadU32(byte[] Data, int Offset) =>
            BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(Offset));
        private static int ReadI32(byte[] Data, int Offset) =>
            BinaryPrimitives.ReadInt32LittleEndian(Data.AsSpan(Offset));
        private static long ReadI64(byte[] Data, int Offset) =>
            BinaryPrimitives.ReadInt64LittleEndian(Data.AsSpan(Offset));
    }
}
