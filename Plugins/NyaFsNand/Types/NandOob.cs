using System;

namespace NyaFsNand.Types
{
    /// <summary>Classification of a page's spare (OOB) area.</summary>
    public enum OobPageCategory
    {
        /// <summary>No spare area at all.</summary>
        Empty,
        /// <summary>Fully erased (0xFF) spare area.</summary>
        AllFF,
        /// <summary>Linux MTD large-page layout: [0,40) erased, [40,64) Hamming ECC.</summary>
        EccOnly,
        /// <summary>YAFFS2 "packed tags 2": FF 55 followed by 16 bytes of LE tags.</summary>
        Tagged,
        /// <summary>Anything else (vendor ECC/BCH, metadata, ...).</summary>
        Mixed
    }

    /// <summary>
    /// Helpers for the common NAND spare-area conventions and the Linux MTD
    /// soft-Hamming ECC.  The algorithms are reimplemented from the on-disk
    /// layouts / Linux <c>ecc-sw-hamming.c</c>, not copied from third-party code.
    /// </summary>
    public static class NandOob
    {
        public const int LinuxMtdLargePageOobSize = 64;
        public const int LinuxMtdOobEccOffset = 40;
        public const int LinuxMtdOobEccEnd = 64;
        public const int LinuxMtdOobEccLength = LinuxMtdOobEccEnd - LinuxMtdOobEccOffset;

        public const int Yaffs2TagMarkerValue = 0x55;
        public const int Yaffs2PackedTags2Offset = 2;
        public const int Yaffs2PackedTags2Length = 16;
        public const int Yaffs2PackedTags2End = Yaffs2PackedTags2Offset + Yaffs2PackedTags2Length;

        public const int SmallPageOobMax = 16;
        public const int SmallPageBbmOffset = 5;

        public const int LinuxMtdHammingSectorSize = 256;
        public const int LinuxMtdHammingMaxSectors = 8;

        /// <summary>Classify a spare area against the common layouts.</summary>
        public static OobPageCategory Classify(byte[] Data, long Offset, int OobSize)
        {
            if (OobSize <= 0)
                return OobPageCategory.Empty;

            if (IsAllFF(Data, Offset, OobSize))
                return OobPageCategory.AllFF;

            if (OobSize >= LinuxMtdLargePageOobSize)
            {
                if (IsAllFF(Data, Offset, LinuxMtdOobEccOffset) &&
                    !IsAllFF(Data, Offset + LinuxMtdOobEccOffset, LinuxMtdOobEccLength))
                    return OobPageCategory.EccOnly;

                if ((Data[Offset] == 0xFF) && (Data[Offset + 1] == Yaffs2TagMarkerValue))
                    return OobPageCategory.Tagged;
            }

            return OobPageCategory.Mixed;
        }

        /// <summary>
        /// True when a spare area looks like a YAFFS2 "packed tags 2" record with a
        /// plausible <c>n_bytes</c> value.
        /// </summary>
        public static bool Yaffs2PackedTagsOk(byte[] Data, long Offset, int OobSize, int DataSize)
        {
            if ((OobSize < Yaffs2PackedTags2End) || (DataSize <= 0))
                return false;

            if ((Data[Offset] != 0xFF) || (Data[Offset + 1] != Yaffs2TagMarkerValue))
                return false;

            // seq, obj, chunk, n_bytes (little-endian)
            var NBytes = ReadLE32(Data, Offset + Yaffs2PackedTags2Offset + 12);
            return (NBytes > 0) && (NBytes <= (uint)DataSize);
        }

        /// <summary>
        /// True when a small (<=16 byte) spare area looks populated like classic
        /// small-page ECC: byte 5 keeps the bad-block marker (0xFF) and almost
        /// everything else is written.
        /// </summary>
        public static bool SmallPageLooksLikeOob(byte[] Data, long Offset, int OobSize)
        {
            if ((OobSize <= 0) || (OobSize > SmallPageOobMax))
                return false;

            if ((OobSize > SmallPageBbmOffset) && (Data[Offset + SmallPageBbmOffset] != 0xFF))
                return false;

            var FfOutside = 0;
            for (int I = 0; I < OobSize; I++)
            {
                if ((I != SmallPageBbmOffset) && (Data[Offset + I] == 0xFF))
                    FfOutside++;
            }

            return FfOutside <= 1;
        }

        public static bool LinuxMtdEccRegionIsProgrammed(byte[] Data, long OobOffset, int OobSize)
        {
            if (OobSize < LinuxMtdLargePageOobSize)
                return false;

            return !IsAllFF(Data, OobOffset + LinuxMtdOobEccOffset, LinuxMtdOobEccLength);
        }

        /// <summary>
        /// Verify the Linux MTD soft-Hamming ECC of one page against its 24-byte
        /// OOB ECC region.  Returns true only when every 256-byte sector matches.
        /// </summary>
        public static bool LinuxMtdHammingMatches(byte[] Data, long PageOffset, int PageSize,
            long OobOffset, int OobSize)
        {
            if ((OobSize < LinuxMtdLargePageOobSize) ||
                (PageSize < LinuxMtdHammingSectorSize) ||
                ((PageSize % LinuxMtdHammingSectorSize) != 0))
                return false;

            var Sectors = Math.Min(PageSize / LinuxMtdHammingSectorSize, LinuxMtdHammingMaxSectors);
            var Erased = true;

            for (int S = 0; S < Sectors; S++)
            {
                if (!IsAllFF(Data, PageOffset + S * LinuxMtdHammingSectorSize, LinuxMtdHammingSectorSize))
                {
                    Erased = false;
                    break;
                }
            }

            if (Erased)
                return false;

            // An all-FF ECC region means the ECC was never programmed (erased
            // spare area), so matching it carries no information.
            if (IsAllFF(Data, OobOffset + LinuxMtdOobEccOffset, LinuxMtdOobEccLength))
                return false;

            for (int S = 0; S < Sectors; S++)
            {
                var Ecc = LinuxMtdHammingEcc256(Data, PageOffset + S * LinuxMtdHammingSectorSize);
                var Oob = OobOffset + LinuxMtdOobEccOffset + S * 3;

                if ((Data[Oob] != Ecc[0]) || (Data[Oob + 1] != Ecc[1]) || (Data[Oob + 2] != Ecc[2]))
                    return false;
            }

            return true;
        }

        /// <summary>
        /// Compute the 3-byte Linux MTD soft-Hamming ECC over one 256-byte sector
        /// (mirrors <c>ecc_sw_hamming_calculate</c> with <c>step_size=256</c>).
        /// </summary>
        public static byte[] LinuxMtdHammingEcc256(byte[] Data, long Offset)
        {
            uint Par = 0;
            var Acc = new uint[4];
            uint Rp12 = 0;
            uint Rp14 = 0;
            uint T = 0;

            var Word = 0;
            for (int Q = 0; Q < 4; Q++)
            {
                foreach (var Step in HammingSteps)
                {
                    var Cur = ReadLE32(Data, Offset + Word * 4);
                    Word++;

                    if (Step.Assign)
                        T = Cur;
                    else
                        T ^= Cur;

                    foreach (var Op in Step.Ops)
                    {
                        var Value = Op.UseT ? T : Cur;
                        Acc[Op.Rpi] ^= Value;
                    }
                }

                Par ^= T;
                if ((Q & 1) == 0)
                    Rp12 ^= T;
                if ((Q & 2) == 0)
                    Rp14 ^= T;
            }

            uint Rp4 = FoldU8(Acc[0]);
            uint Rp6 = FoldU8(Acc[1]);
            uint Rp8 = FoldU8(Acc[2]);
            uint Rp10 = FoldU8(Acc[3]);
            Rp12 = FoldU8(Rp12);
            Rp14 = FoldU8(Rp14);

            var Rp3 = ((Par >> 16) ^ ((Par >> 16) >> 8)) & 0xFF;
            var Rp2 = ((Par & 0xFFFF) ^ ((Par & 0xFFFF) >> 8)) & 0xFF;
            Par ^= Par >> 16;
            var Rp1 = (Par >> 8) & 0xFF;
            var Rp0 = Par & 0xFF;
            Par ^= Par >> 8;
            Par &= 0xFF;

            var Rp5 = Par ^ Rp4;
            var Rp7 = Par ^ Rp6;
            var Rp9 = Par ^ Rp8;
            var Rp11 = Par ^ Rp10;
            var Rp13 = Par ^ Rp12;
            var Rp15 = Par ^ Rp14;

            var Code1 = PackParity(new[] { Rp7, Rp6, Rp5, Rp4, Rp3, Rp2, Rp1, Rp0 });
            var Code0 = PackParity(new[] { Rp15, Rp14, Rp13, Rp12, Rp11, Rp10, Rp9, Rp8 });

            var Code2 = InvParity[(int)(Par & 0xF0)] << 7;
            Code2 |= InvParity[(int)(Par & 0x0F)] << 6;
            Code2 |= InvParity[(int)(Par & 0xCC)] << 5;
            Code2 |= InvParity[(int)(Par & 0x33)] << 4;
            Code2 |= InvParity[(int)(Par & 0xAA)] << 3;
            Code2 |= InvParity[(int)(Par & 0x55)] << 2;
            Code2 |= 3;

            return new byte[] { (byte)Code0, (byte)Code1, (byte)Code2 };
        }

        private static uint PackParity(uint[] Values)
        {
            uint Result = 0;
            for (int I = 0; I < Values.Length; I++)
                Result |= (uint)InvParity[(int)Values[I]] << (7 - I);

            return Result;
        }

        private static uint FoldU8(uint Value)
        {
            Value ^= Value >> 16;
            Value ^= Value >> 8;
            return Value & 0xFF;
        }

        private static uint ReadLE32(byte[] Data, long Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));

        private static bool IsAllFF(byte[] Data, long Offset, int Size)
        {
            for (int I = 0; I < Size; I++)
            {
                if (Data[Offset + I] != 0xFF)
                    return false;
            }

            return true;
        }

        private static readonly byte[] InvParity = BuildInvParity();

        private static byte[] BuildInvParity()
        {
            var Result = new byte[256];
            for (int I = 0; I < 256; I++)
            {
                var Bits = 0;
                for (int B = 0; B < 8; B++)
                    Bits += (I >> B) & 1;

                Result[I] = (byte)(1 - (Bits & 1));
            }

            return Result;
        }

        private readonly struct HammingStep
        {
            public readonly bool Assign;
            public readonly (int Rpi, bool UseT)[] Ops;

            public HammingStep(bool Assign, (int Rpi, bool UseT)[] Ops)
            {
                this.Assign = Assign;
                this.Ops = Ops;
            }
        }

        private static readonly HammingStep[] HammingSteps =
        {
            new HammingStep(true,  new[] { (0, false) }),
            new HammingStep(false, new[] { (1, true) }),
            new HammingStep(false, new[] { (0, false) }),
            new HammingStep(false, new[] { (2, true) }),
            new HammingStep(false, new[] { (0, false), (1, false) }),
            new HammingStep(false, new[] { (1, true) }),
            new HammingStep(false, new[] { (0, false) }),
            new HammingStep(false, new[] { (3, true) }),
            new HammingStep(false, new[] { (0, false), (1, false), (2, false) }),
            new HammingStep(false, new[] { (1, false), (2, false) }),
            new HammingStep(false, new[] { (0, false), (2, false) }),
            new HammingStep(false, new[] { (2, true) }),
            new HammingStep(false, new[] { (0, false), (1, false) }),
            new HammingStep(false, new[] { (1, true) }),
            new HammingStep(false, new[] { (0, false) }),
            new HammingStep(false, new (int, bool)[0])
        };
    }
}
