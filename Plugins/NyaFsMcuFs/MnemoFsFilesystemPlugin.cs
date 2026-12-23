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
    /// NuttX MNEMOFS NAND flash filesystem, format version 1. Superblock,
    /// erase-block directories with history-chained dirents, checksums and
    /// namehash, and CTZ page chains with backward pointers. Read/write.
    /// Reference: apache/nuttx fs/mnemofs (Apache-2.0 / BSD-3-Clause).
    /// </summary>
    public sealed class MnemoFsFilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "NuttX MNEMOFS NAND flash filesystem read/write plugin (format " +
            "version 1): superblock, erase-block directories with 64-byte " +
            "history-chained dirents (oldloc/newloc, namehash, folded checksum), " +
            "root crc8 dirmeta and CTZ file page chains with backward pointers.";

        private const string OptionFormat = "mnemofs";
        private const string OptionPageSize = "page-size";
        private const string OptionPagesPerBlock = "pages-per-block";
        private const string OptionBlocks = "blocks";
        private const int DefaultPageSize = 512;
        private const int DefaultPagesPerBlock = 16;

        public MnemoFsFilesystemPlugin() : base("fs.mnemofs", "mnemofs", true, true, false)
        {
        }

        public override string DisplayName => "NuttX MNEMOFS";
        public override string[] Aliases => new[]
        {
            "mnemofs", "mnemo-fs", "nuttx-mnemofs", "mnemofs-nand"
        };
        public override string[] Extensions => new[] { "mnemofs" };
        public override bool SupportWrite => true;

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption(OptionPageSize, FilesystemOptionType.Integer,
                DefaultPageSize.ToString(),
                "MTD NAND page size (power of two 64..65536; default 512)"),
            new FilesystemOption(OptionPagesPerBlock, FilesystemOptionType.Integer,
                DefaultPagesPerBlock.ToString(),
                "NAND pages per erase block (2..65536; default 16; erase block is page-size * pages-per-block)"),
            new FilesystemOption(OptionBlocks, FilesystemOptionType.Integer, "0",
                "Total erase blocks (0 = derive from FsSize, or default 32 for a new volume); preserved on load")
        };

        public override bool DetectFilesystem(ImageData Image)
        {
            if ((Image == null) || (Image.Length < MnemoFsImage.SuperblockSize * 2) ||
                (Image.Length > MnemoFsImage.MaxSize))
                return false;
            var Data = Image.Materialize();
            return (Data != null) && MnemoFsImage.Detect(Data);
        }

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new MnemoFsReader(Data);
            return new MnemoFsReaderAdapter(Reader);
        }

        public override Writer GetFilesystemWriter(LinuxFilesystem Fs)
        {
            int PageSize = ReadInt(Fs, OptionPageSize, DefaultPageSize);
            int PagesPerBlock = ReadInt(Fs, OptionPagesPerBlock, DefaultPagesPerBlock);
            int Blocks = ReadInt(Fs, OptionBlocks, 0);
            if (!MnemoFsBuilder.ValidateGeometry(Fs.FsSize, PageSize, PagesPerBlock, Blocks,
                out _, out _, out string GeometryError))
                throw new InvalidOperationException(GeometryError);
            return new BaseFsWriter(new MnemoFsBuilder(Fs.FsSize, PageSize, PagesPerBlock, Blocks));
        }

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            string Error = null;
            int PageSize = ReadInt(Fs, OptionPageSize, DefaultPageSize);
            int PagesPerBlock = ReadInt(Fs, OptionPagesPerBlock, DefaultPagesPerBlock);
            int Blocks = ReadInt(Fs, OptionBlocks, 0);
            if (!MnemoFsBuilder.ValidateGeometry(Fs.FsSize, PageSize, PagesPerBlock, Blocks,
                out _, out _, out string GeometryError))
                Error = GeometryError;

            IterateAllFilesystem(Fs, Item =>
            {
                if (Error != null)
                    return;
                if ((Item.ItemType != NyaFs.Filesystem.Universal.Types.FilesystemItemType.Directory) &&
                    (Item.ItemType != NyaFs.Filesystem.Universal.Types.FilesystemItemType.File))
                {
                    Error = $"MNEMOFS supports only files and directories (got {Item.ItemType} '{Item.Filename}')";
                    return;
                }
                string P = MnemoFsImage.NormalizePath(Item.Filename);
                if (P.Length == 0)
                    return;
                foreach (string Part in P.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (!MnemoFsBuilder.ValidateName(Part, out _, out string NameError))
                    {
                        Error = NameError;
                        return;
                    }
                }
            });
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

        private sealed class MnemoFsReaderAdapter : BaseFsReader
        {
            private readonly MnemoFsReader Source;

            public MnemoFsReaderAdapter(MnemoFsReader Source)
                : base(FsType.Unknown, Source, Source.TotalSize)
            {
                this.Source = Source;
            }

            public override void ReadToFs(LinuxFilesystem Dst)
            {
                base.ReadToFs(Dst);
                if (Source.Source != null)
                {
                    Dst.SetFilesystemOption(OptionFormat, OptionPageSize,
                        Source.Source.PageSize.ToString());
                    Dst.SetFilesystemOption(OptionFormat, OptionPagesPerBlock,
                        Source.Source.PagesPerBlock.ToString());
                    Dst.SetFilesystemOption(OptionFormat, OptionBlocks,
                        Source.Source.BlockCount.ToString());
                }
            }
        }
    }
}
