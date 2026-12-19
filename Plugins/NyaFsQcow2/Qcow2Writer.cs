using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;

namespace NyaFsQcow2
{
    /// <summary>
    /// QCOW2 version 2/3 writer. Produces cluster-based images with standard,
    /// zero-flagged and optionally compressed clusters (raw deflate or zstd)
    /// plus valid L1/L2 tables and a refcount table/blocks.
    /// </summary>
    internal static class Qcow2Writer
    {
        private const uint Magic = 0x514649FB;

        public static byte[] Write(byte[] Raw, int Version, int ClusterBits, int Compression, out string Error)
        {
            Error = null;

            if (Raw == null)
            {
                Error = "No raw disk data to write";
                return null;
            }
            if (Raw.Length == 0)
            {
                Error = "Cannot write an empty disk as QCOW2";
                return null;
            }
            if ((Version != 2) && (Version != 3))
            {
                Error = "QCOW2 version must be 2 or 3";
                return null;
            }
            if ((ClusterBits < 9) || (ClusterBits > 21))
            {
                Error = "QCOW2 cluster-size must be a power of two between 512 and 2097152";
                return null;
            }
            if ((Compression < 0) || (Compression > 2))
            {
                Error = "QCOW2 compression must be none, deflate or zstd";
                return null;
            }
            if ((Version == 2) && (Compression == 2))
            {
                Error = "QCOW2 zstd compression requires version 3";
                return null;
            }

            int ClusterSize = 1 << ClusterBits;
            int L2Entries = ClusterSize / 8;
            int L2Bits = ClusterBits - 3;
            long VirtualSize = Raw.Length;
            long NumClusters = (VirtualSize + ClusterSize - 1) / ClusterSize;
            if (NumClusters <= 0)
                NumClusters = 1;
            long L1Size = Math.Max(1L, (NumClusters + L2Entries - 1) / L2Entries);
            long L1Clusters = (L1Size * 8 + ClusterSize - 1) / ClusterSize;
            if ((L1Size > Int32.MaxValue) ||
                (L1Clusters > Int32.MaxValue) ||
                (NumClusters > Int32.MaxValue))
            {
                Error = "Disk is too large for this QCOW2 writer";
                return null;
            }

            // Kind: 0 = zero/unallocated virtual cluster, 1 = standard host cluster,
            // 2 = compressed cluster.
            var Kind = new byte[NumClusters];
            var Blobs = new byte[NumClusters][];
            int X = 62 - (ClusterBits - 8);
            int MaxAddSectors = (1 << (ClusterBits - 8)) - 1;

            using (var Zstd = (Compression == 2) ? new ZstdSharp.Compressor() : null)
            {
                for (long I = 0; I < NumClusters; I++)
                {
                    int Offset = checked((int)(I * ClusterSize));
                    int Length = Math.Min(ClusterSize, Raw.Length - Offset);
                    bool NonZero = false;
                    for (int J = 0; J < Length; J++)
                    {
                        if (Raw[Offset + J] != 0)
                        {
                            NonZero = true;
                            break;
                        }
                    }
                    if (!NonZero)
                    {
                        Kind[I] = 0;
                        continue;
                    }

                    if (Compression != 0)
                    {
                        var Block = new byte[ClusterSize];
                        Buffer.BlockCopy(Raw, Offset, Block, 0, Length);
                        byte[] Blob;
                        if (Compression == 2)
                            Blob = Zstd.Wrap(Block).ToArray();
                        else
                        {
                            using (var Output = new MemoryStream())
                            {
                                using (var Deflate = new DeflateStream(Output, CompressionLevel.Optimal, true))
                                    Deflate.Write(Block, 0, Block.Length);
                                Blob = Output.ToArray();
                            }
                        }
                        long Sectors = (Blob.Length + 511L) / 512L;
                        if ((Blob.Length > 0) &&
                            (Blob.Length < ClusterSize) &&
                            ((Sectors - 1) <= MaxAddSectors))
                        {
                            Kind[I] = 2;
                            Blobs[I] = Blob;
                            continue;
                        }
                    }
                    Kind[I] = 1;
                }
            }

            // Only allocate L2 tables for L1 chunks that contain at least one
            // allocated cluster (zero chunks stay unallocated and read as zero).
            var L2ForL1 = new long[L1Size];
            for (int I = 0; I < L2ForL1.Length; I++)
                L2ForL1[I] = -1;
            long L2Count = 0;
            for (long I = 0; I < NumClusters; I++)
            {
                if (Kind[I] == 0)
                    continue;
                long L1Index = I >> L2Bits;
                if (L2ForL1[L1Index] < 0)
                    L2ForL1[L1Index] = L2Count++;
            }

            // Host cluster placement:
            //   cluster 0                         header
            //   1 .. L1Clusters                   L1 table
            //   L2 tables                         allocated L2 tables
            //   data host clusters                standard + compressed
            //   refcount table clusters
            //   refcount block clusters
            long L2Start = 1 + L1Clusters;
            long DataStart = L2Start + L2Count;
            var HostCluster = new long[NumClusters];
            long HostCursor = DataStart;
            for (long I = 0; I < NumClusters; I++)
            {
                if (Kind[I] == 0)
                    continue;
                HostCluster[I] = HostCursor++;
            }
            long BaseClusters = HostCursor;

            // Fixed point for refcount metadata:
            // each refcount block holds ClusterSize/2 16-bit refcounts and the
            // refcount table holds 8-byte pointers to those blocks.
            long EntriesPerBlock = ClusterSize / 2;
            long RefBlocks = 1;
            long RefTableClusters = 1;
            long TotalClusters;
            for (int Iter = 0; Iter < 64; Iter++)
            {
                long NewTotal = BaseClusters + RefBlocks + RefTableClusters;
                long NewBlocks = Math.Max(1L, (NewTotal + EntriesPerBlock - 1) / EntriesPerBlock);
                long NewTable = Math.Max(1L, (NewBlocks * 8 + ClusterSize - 1) / ClusterSize);
                if ((NewBlocks == RefBlocks) && (NewTable == RefTableClusters))
                    break;
                RefBlocks = NewBlocks;
                RefTableClusters = NewTable;
            }
            TotalClusters = BaseClusters + RefBlocks + RefTableClusters;
            // Ensure the fixed point covers the final cluster count (monotonic guard).
            while (true)
            {
                long NeededBlocks = Math.Max(1L, (TotalClusters + EntriesPerBlock - 1) / EntriesPerBlock);
                long NeededTable = Math.Max(1L, (NeededBlocks * 8 + ClusterSize - 1) / ClusterSize);
                if ((NeededBlocks == RefBlocks) && (NeededTable == RefTableClusters))
                    break;
                RefBlocks = Math.Max(RefBlocks, NeededBlocks);
                RefTableClusters = Math.Max(RefTableClusters, NeededTable);
                TotalClusters = BaseClusters + RefBlocks + RefTableClusters;
            }

            long RefTableStart = BaseClusters;
            long RefBlocksStart = BaseClusters + RefTableClusters;
            long FileSizeLong = checked(TotalClusters * ClusterSize);
            if (FileSizeLong > Int32.MaxValue)
            {
                Error = "QCOW2 output image is too large for a byte[] writer";
                return null;
            }
            int FileSize = (int)FileSizeLong;
            var Out = new byte[FileSize];

            // Header.
            bool IsV3 = Version == 3;
            int HeaderLength = IsV3 ? ((Compression == 2) ? 112 : 104) : 72;
            var Hdr = new byte[HeaderLength];
            BinaryPrimitives.WriteUInt32BigEndian(Hdr.AsSpan(0, 4), Magic);
            BinaryPrimitives.WriteUInt32BigEndian(Hdr.AsSpan(4, 4), (uint)Version);
            BinaryPrimitives.WriteUInt64BigEndian(Hdr.AsSpan(8, 8), 0); // backing_file_offset
            BinaryPrimitives.WriteUInt32BigEndian(Hdr.AsSpan(16, 4), 0); // backing_file_size
            BinaryPrimitives.WriteUInt32BigEndian(Hdr.AsSpan(20, 4), (uint)ClusterBits);
            BinaryPrimitives.WriteUInt64BigEndian(Hdr.AsSpan(24, 8), (ulong)VirtualSize);
            BinaryPrimitives.WriteUInt32BigEndian(Hdr.AsSpan(32, 4), 0); // crypt_method
            BinaryPrimitives.WriteUInt32BigEndian(Hdr.AsSpan(36, 4), (uint)L1Size);
            BinaryPrimitives.WriteUInt64BigEndian(Hdr.AsSpan(40, 8), (ulong)(1 * ClusterSize));
            BinaryPrimitives.WriteUInt64BigEndian(Hdr.AsSpan(48, 8), (ulong)(RefTableStart * ClusterSize));
            BinaryPrimitives.WriteUInt32BigEndian(Hdr.AsSpan(56, 4), (uint)RefTableClusters);
            BinaryPrimitives.WriteUInt32BigEndian(Hdr.AsSpan(60, 4), 0); // nb_snapshots
            BinaryPrimitives.WriteUInt64BigEndian(Hdr.AsSpan(64, 8), 0); // snapshots_offset
            if (IsV3)
            {
                ulong Incompat = (Compression == 2) ? (1UL << 3) : 0UL;
                BinaryPrimitives.WriteUInt64BigEndian(Hdr.AsSpan(72, 8), Incompat);
                BinaryPrimitives.WriteUInt64BigEndian(Hdr.AsSpan(80, 8), 0); // compatible
                BinaryPrimitives.WriteUInt64BigEndian(Hdr.AsSpan(88, 8), 0); // autoclear
                BinaryPrimitives.WriteUInt32BigEndian(Hdr.AsSpan(96, 4), 4); // refcount_order
                BinaryPrimitives.WriteUInt32BigEndian(Hdr.AsSpan(100, 4), (uint)HeaderLength);
                if (Compression == 2)
                    Hdr[104] = 1; // zstd
            }
            Buffer.BlockCopy(Hdr, 0, Out, 0, Hdr.Length);

            // Refcount table: one pointer per refcount block.
            for (long Block = 0; Block < RefBlocks; Block++)
            {
                long TablePos = RefTableStart * ClusterSize + Block * 8;
                ulong BlockOffset = (ulong)((RefBlocksStart + Block) * ClusterSize);
                BinaryPrimitives.WriteUInt64BigEndian(Out.AsSpan((int)TablePos, 8), BlockOffset);
            }

            // Refcount blocks: every cluster in this image is in use exactly once.
            ulong Refcount = 1;
            for (long Cluster = 0; Cluster < TotalClusters; Cluster++)
            {
                long Block = Cluster / EntriesPerBlock;
                long Index = Cluster % EntriesPerBlock;
                long Pos = (RefBlocksStart + Block) * ClusterSize + Index * 2;
                BinaryPrimitives.WriteUInt16BigEndian(Out.AsSpan((int)Pos, 2), (ushort)Refcount);
            }

            // L1 table: copied flag is accurate because each L2 table has refcount 1.
            long L1Pos = 1L * ClusterSize;
            for (long L1Index = 0; L1Index < L1Size; L1Index++)
            {
                long L2Ord = L2ForL1[L1Index];
                if (L2Ord < 0)
                    continue;
                ulong L2Offset = (ulong)((L2Start + L2Ord) * ClusterSize);
                BinaryPrimitives.WriteUInt64BigEndian(
                    Out.AsSpan((int)(L1Pos + L1Index * 8), 8), L2Offset | (1UL << 63));
            }

            // L2 entries and cluster payloads.
            var L2Base = new long[L2Count];
            for (long Ord = 0; Ord < L2Count; Ord++)
                L2Base[Ord] = (L2Start + Ord) * ClusterSize;

            ulong OffsetMask = (X >= 64) ? ulong.MaxValue : ((1UL << X) - 1);
            for (long I = 0; I < NumClusters; I++)
            {
                long L1Index = I >> L2Bits;
                long L2Ord = L2ForL1[L1Index];
                if (L2Ord < 0)
                    continue;
                long L2Pos = L2Base[L2Ord] + (I & (L2Entries - 1)) * 8;
                ulong Entry;
                if (Kind[I] == 0)
                {
                    // v3: zero flag. v2 has no zero flag; unallocated reads as zero.
                    Entry = IsV3 ? 1UL : 0UL;
                }
                else if (Kind[I] == 1)
                {
                    ulong HostOffset = (ulong)(HostCluster[I] * ClusterSize);
                    Entry = HostOffset | (1UL << 63);
                    int SrcOffset = checked((int)(I * ClusterSize));
                    int CopyLength = Math.Min(ClusterSize, Raw.Length - SrcOffset);
                    Buffer.BlockCopy(Raw, SrcOffset, Out, (int)HostOffset, CopyLength);
                }
                else
                {
                    byte[] Blob = Blobs[I];
                    long HostOffset = HostCluster[I] * ClusterSize;
                    long Sectors = (Blob.Length + 511L) / 512L;
                    long AddSectors = Sectors - 1;
                    if ((HostOffset & ~(long)OffsetMask) != 0)
                    {
                        Error = "Compressed cluster offset exceeds QCOW2 descriptor width; use a larger cluster-size";
                        return null;
                    }
                    Entry = ((ulong)HostOffset & OffsetMask) |
                        ((ulong)AddSectors << X) |
                        (1UL << 62);
                    Buffer.BlockCopy(Blob, 0, Out, (int)HostOffset, Blob.Length);
                }
                BinaryPrimitives.WriteUInt64BigEndian(Out.AsSpan((int)L2Pos, 8), Entry);
            }

            return Out;
        }
    }
}
