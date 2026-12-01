namespace NyaFsNand.Types
{
    /// <summary>
    /// Geometry of a raw NAND dump: the page data area, the spare (OOB) area and the
    /// eraseblock size. Raw dumps interleave page data with the spare area, so every
    /// access has to go through <see cref="RawStride"/>.
    /// </summary>
    public class NandGeometry
    {
        public readonly int PageSize;
        public readonly int OobSize;
        public readonly int PagesPerBlock;

        /// <summary>Dominant spare-area convention: all-ff, ecc-only, yaffs2, small-page, mixed, none.</summary>
        public readonly string OobClass;

        /// <summary>Pages sampled by the exact Linux MTD Hamming verifier (0 when not applicable).</summary>
        public readonly int EccChecked;

        /// <summary>Sampled pages whose Hamming ECC matched byte for byte.</summary>
        public readonly int EccValid;

        public NandGeometry(int PageSize, int OobSize, int PagesPerBlock,
            string OobClass = "none", int EccChecked = 0, int EccValid = 0)
        {
            this.PageSize = PageSize;
            this.OobSize = OobSize;
            this.PagesPerBlock = PagesPerBlock;
            this.OobClass = OobClass;
            this.EccChecked = EccChecked;
            this.EccValid = EccValid;
        }

        /// <summary>Bytes of page data + spare area per physical page.</summary>
        public int RawStride => PageSize + OobSize;

        /// <summary>Logical (data-only) size of one eraseblock.</summary>
        public int BlockSize => PageSize * PagesPerBlock;

        /// <summary>Physical size of one eraseblock, including the spare area.</summary>
        public int RawBlockSize => RawStride * PagesPerBlock;

        public override string ToString() =>
            $"page {PageSize}, oob {OobSize}, block {BlockSize / 1024} KiB ({PagesPerBlock} pages)";
    }
}
