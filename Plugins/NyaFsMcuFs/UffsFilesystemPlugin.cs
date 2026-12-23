using System;
using System.Collections.Generic;
using NyaFs;
using NyaFs.Filesystem.Universal;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Elements.Fs.Writer;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;

namespace NyaFsMcuFs
{
    /// <summary>
    /// RT-Thread UFFS (Ultra-low-cost Flash File System) raw NAND plugin.
    /// Read/write. The format has no superblock: pages are page_data + spare,
    /// with an 8-byte tag in spare, 4-byte page mini header/CRC, soft ECC and
    /// seal byte, DIR/FILE info blocks plus DATA continuation blocks.
    /// Dynamic geometry is auto-detected on read; write options preserve the
    /// detected geometry. Reference: RT-Thread-packages/uffs.
    /// </summary>
    public sealed class UffsFilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "RT-Thread UFFS (Ultra-low-cost Flash File System) raw NAND plugin " +
            "read/write: no superblock; 8-byte spare tags (type/parent/serial/" +
            "page_id), 4-byte page mini-header with CRC16, soft ECC or ECC_NONE, " +
            "seal byte, DIR/FILE FileInfo blocks and DATA continuation blocks, bad-block skip.";

        private const string OptionFormat = "uffs";
        private const string OptionPageSize = "page-size";
        private const string OptionSpareSize = "spare-size";
        private const string OptionPagesPerBlock = "pages-per-block";
        private const string OptionBlocks = "blocks";
        private const string OptionStatusOffset = "status-offset";
        private const string OptionEcc = "ecc";
        private const int DefaultPageSize = UffsBuilder.DefaultPageDataSize;
        private const int DefaultPagesPerBlock = UffsBuilder.DefaultPagesPerBlock;
        private const int DefaultStatusOffset = UffsBuilder.DefaultStatusOffset;

        public UffsFilesystemPlugin() : base("fs.uffs", "uffs", true, true, false)
        {
        }

        public override string DisplayName => "RT-Thread UFFS";
        public override string[] Aliases => new[]
        {
            "uffs", "rtthread-uffs", "rtt-uffs", "rt-thread-uffs", "ultra-fast-flash"
        };
        public override string[] Extensions => new[] { "uffs" };
        public override bool SupportWrite => true;

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption(OptionPageSize, FilesystemOptionType.Integer,
                DefaultPageSize.ToString(),
                "NAND page data size in bytes: 256/512/1024/2048/4096 (default 512)"),
            new FilesystemOption(OptionSpareSize, FilesystemOptionType.Integer, "0",
                "Physical NAND spare/OOB size per page, multiple of 4; 0 = auto (16/32/64/128 for page 512/1024/2048/4096); preserved on load"),
            new FilesystemOption(OptionPagesPerBlock, FilesystemOptionType.Integer,
                DefaultPagesPerBlock.ToString(),
                "NAND pages per erase block (2..64; default 32)"),
            new FilesystemOption(OptionBlocks, FilesystemOptionType.Integer, "0",
                "Total erase blocks (0 = derive from FsSize, or default 64 / grow for a new volume); preserved on load"),
            new FilesystemOption(OptionStatusOffset, FilesystemOptionType.Integer,
                DefaultStatusOffset.ToString(),
                "Bad-block status byte offset in spare (0..127, must fit spare; default 5, UFFS standard split spare layout); preserved on load"),
            new FilesystemOption(OptionEcc, FilesystemOptionType.String, "soft",
                "ECC layout: soft (UFFS soft ECC region in spare) or none (UFFS_ECC_NONE, no ECC bytes, tag_ecc=FFF); preserved on load")
        };

        public override bool DetectFilesystem(ImageData Image)
        {
            if ((Image == null) || (Image.Length < 1024) || (Image.Length > UffsImage.MaxSize))
                return false;
            var Data = Image.Materialize();
            return (Data != null) && UffsImage.Detect(Data);
        }

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new UffsReader(Data);
            return new UffsReaderAdapter(Reader);
        }

        public override Writer GetFilesystemWriter(LinuxFilesystem Fs)
        {
            int PageSize = ReadInt(Fs, OptionPageSize, DefaultPageSize);
            int Spare = ReadInt(Fs, OptionSpareSize, 0);
            if (Spare <= 0)
                Spare = UffsImage.AutoSpareSizeFor(PageSize);
            int PagesPerBlock = ReadInt(Fs, OptionPagesPerBlock, DefaultPagesPerBlock);
            int Blocks = ReadInt(Fs, OptionBlocks, 0);
            int Status = ReadInt(Fs, OptionStatusOffset, DefaultStatusOffset);
            if (!TryReadEcc(Fs, out bool HasEcc, out string EccError))
                throw new InvalidOperationException(EccError);
            if (!UffsBuilder.ValidateGeometry(Fs.FsSize, PageSize, Spare, PagesPerBlock,
                Blocks, Status, HasEcc, out _, out string GeoError))
                throw new InvalidOperationException(GeoError);
            return new BaseFsWriter(new UffsBuilder(Fs.FsSize, PageSize, Spare,
                PagesPerBlock, Blocks, Status, HasEcc));
        }

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            string Error = null;
            int PageSize = ReadInt(Fs, OptionPageSize, DefaultPageSize);
            int Spare = ReadInt(Fs, OptionSpareSize, 0);
            if (Spare <= 0)
                Spare = UffsImage.AutoSpareSizeFor(PageSize);
            int PagesPerBlock = ReadInt(Fs, OptionPagesPerBlock, DefaultPagesPerBlock);
            int Blocks = ReadInt(Fs, OptionBlocks, 0);
            int Status = ReadInt(Fs, OptionStatusOffset, DefaultStatusOffset);
            bool HasEcc = true;
            if (!TryReadEcc(Fs, out HasEcc, out string EccError))
                Error = EccError;
            else if (!UffsBuilder.ValidateGeometry(Fs.FsSize, PageSize, Spare, PagesPerBlock,
                Blocks, Status, HasEcc, out _, out string GeoError))
                Error = GeoError;

            int Count = 0;
            IterateAllFilesystem(Fs, Item =>
            {
                if (Error != null)
                    return;
                if ((Item.ItemType != NyaFs.Filesystem.Universal.Types.FilesystemItemType.Directory) &&
                    (Item.ItemType != NyaFs.Filesystem.Universal.Types.FilesystemItemType.File))
                {
                    Error = $"UFFS supports only files and directories (got {Item.ItemType} '{Item.Filename}')";
                    return;
                }
                string P = UffsImage.NormalizePath(Item.Filename);
                if (P.Length == 0)
                    return;
                Count++;
                foreach (string Part in P.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (!UffsBuilder.ValidateName(Part, out _, out string NameError))
                    {
                        Error = NameError;
                        return;
                    }
                }
            });
            if ((Error == null) && (Count > UffsBuilder.MaxObjects))
                Error = $"UFFS tree has {Count} objects, serial range holds at most {UffsBuilder.MaxObjects}";
            if (Error != null)
            {
                Log.Error(0, Error);
                return false;
            }
            return true;
        }

        private static int ReadInt(LinuxFilesystem Fs, string Name, int Default)
        {
            var Value = Fs.GetFilesystemOption(OptionFormat, Name);
            return Int32.TryParse(Value, out int Parsed) ? Parsed : Default;
        }

        private static bool TryReadEcc(LinuxFilesystem Fs, out bool HasEcc, out string Error)
        {
            Error = null;
            HasEcc = true;
            string Value = Fs.GetFilesystemOption(OptionFormat, OptionEcc);
            if (string.IsNullOrWhiteSpace(Value))
                return true;
            switch (Value.Trim().ToLowerInvariant())
            {
                case "soft":
                case "true":
                case "1":
                    HasEcc = true;
                    return true;
                case "none":
                case "false":
                case "0":
                    HasEcc = false;
                    return true;
                default:
                    Error = $"uffs.ecc must be 'soft' or 'none' (got '{Value}')";
                    return false;
            }
        }

        private sealed class UffsReaderAdapter : BaseFsReader
        {
            private readonly UffsReader Source;

            public UffsReaderAdapter(UffsReader Source)
                : base(FsType.Unknown, Source, Source.TotalSize)
            {
                this.Source = Source;
            }

            public override void ReadToFs(LinuxFilesystem Dst)
            {
                base.ReadToFs(Dst);
                if ((Source.Source != null) && (Source.Source.Geo != null))
                {
                    var Geo = Source.Source.Geo;
                    Dst.SetFilesystemOption(OptionFormat, OptionPageSize,
                        Geo.PageDataSize.ToString());
                    Dst.SetFilesystemOption(OptionFormat, OptionSpareSize,
                        Geo.SpareSize.ToString());
                    Dst.SetFilesystemOption(OptionFormat, OptionPagesPerBlock,
                        Geo.PagesPerBlock.ToString());
                    Dst.SetFilesystemOption(OptionFormat, OptionBlocks,
                        Geo.TotalBlocks.ToString());
                    Dst.SetFilesystemOption(OptionFormat, OptionStatusOffset,
                        Geo.StatusOffset.ToString());
                    Dst.SetFilesystemOption(OptionFormat, OptionEcc,
                        Geo.HasEcc ? "soft" : "none");
                }
            }
        }
    }
}
