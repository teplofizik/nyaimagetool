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
    /// NuttX XIPFS (contiguous execute-in-place file system), on-disk version
    /// 2. Dual superblocks, four-slot metadata ring with CRC-protected
    /// generations, 64-byte directory entries and contiguous erase-block
    /// file extents. Read/write. Reference: apache/nuttx fs/xipfs.
    /// </summary>
    public sealed class XipfsFilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "NuttX XIPFS (contiguous execute-in-place) NAND/NOR filesystem " +
            "read/write plugin (on-disk version 2): dual CRC-protected " +
            "superblocks, four-slot metadata generation ring, 64-byte dirents " +
            "and whole-erase-block contiguous file extents.";

        private const string OptionFormat = "xipfs";
        private const string OptionBlockSize = "block-size";
        private const string OptionEraseSize = "erase-size";
        private const string OptionBlocks = "blocks";
        private const int DefaultBlockSize = 512;
        private const int DefaultEraseSize = 4096;

        public XipfsFilesystemPlugin() : base("fs.xipfs", "xipfs", true, true, false)
        {
        }

        public override string DisplayName => "NuttX XIPFS";
        public override string[] Aliases => new[]
        {
            "xipfs", "nuttx-xipfs", "xip-nand", "nuttx-xip"
        };
        public override string[] Extensions => new[] { "xipfs" };
        public override bool SupportWrite => true;

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption(OptionBlockSize, FilesystemOptionType.Integer, DefaultBlockSize.ToString(),
                "MTD read/write block size (power of two 64..65536; default 512)"),
            new FilesystemOption(OptionEraseSize, FilesystemOptionType.Integer, DefaultEraseSize.ToString(),
                "MTD erase block size (multiple of block-size, greater than it; default 4096)"),
            new FilesystemOption(OptionBlocks, FilesystemOptionType.Integer, "0",
                "Total erase blocks (0 = derive from FsSize, or default 64 for a new volume); preserved on load")
        };

        public override bool DetectFilesystem(ImageData Image)
        {
            if ((Image == null) || (Image.Length < XipfsImage.MinBlocks * XipfsImage.DirentSize) ||
                (Image.Length > XipfsImage.MaxSize))
                return false;
            var Data = Image.Materialize();
            return (Data != null) && XipfsImage.Detect(Data);
        }

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new XipfsReader(Data);
            return new XipfsReaderAdapter(Reader);
        }

        public override Writer GetFilesystemWriter(LinuxFilesystem Fs)
        {
            int BlockSize = ReadInt(Fs, OptionBlockSize, DefaultBlockSize);
            int EraseSize = ReadInt(Fs, OptionEraseSize, DefaultEraseSize);
            int Blocks = ReadInt(Fs, OptionBlocks, 0);
            if (!XipfsBuilder.ValidateGeometry(Fs.FsSize, BlockSize, EraseSize, Blocks,
                out _, out _, out string GeometryError))
                throw new InvalidOperationException(GeometryError);
            return new BaseFsWriter(new XipfsBuilder(Fs.FsSize, BlockSize, EraseSize, Blocks));
        }

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            string Error = null;
            int BlockSize = ReadInt(Fs, OptionBlockSize, DefaultBlockSize);
            int EraseSize = ReadInt(Fs, OptionEraseSize, DefaultEraseSize);
            int Blocks = ReadInt(Fs, OptionBlocks, 0);
            int MaxEntries = 0;
            if (!XipfsBuilder.ValidateGeometry(Fs.FsSize, BlockSize, EraseSize, Blocks,
                out _, out MaxEntries, out string GeometryError))
                Error = GeometryError;

            int Count = 0;
            IterateAllFilesystem(Fs, Item =>
            {
                if (Error != null)
                    return;
                if ((Item.ItemType != NyaFs.Filesystem.Universal.Types.FilesystemItemType.Directory) &&
                    (Item.ItemType != NyaFs.Filesystem.Universal.Types.FilesystemItemType.File))
                {
                    Error = $"XIPFS supports only files and directories (got {Item.ItemType} '{Item.Filename}')";
                    return;
                }
                string P = XipfsImage.NormalizePath(Item.Filename);
                if (P.Length == 0)
                    return;
                Count++;
                foreach (string Part in P.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (!XipfsBuilder.ValidateName(Part, out _, out string NameError))
                    {
                        Error = NameError;
                        return;
                    }
                }
            });
            if ((Error == null) && (Count > MaxEntries))
                Error = $"XIPFS tree has {Count} entries, geometry holds at most {MaxEntries}";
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

        private sealed class XipfsReaderAdapter : BaseFsReader
        {
            private readonly XipfsReader Source;

            public XipfsReaderAdapter(XipfsReader Source)
                : base(FsType.Unknown, Source, Source.TotalSize)
            {
                this.Source = Source;
            }

            public override void ReadToFs(LinuxFilesystem Dst)
            {
                base.ReadToFs(Dst);
                if (Source.Source != null)
                {
                    Dst.SetFilesystemOption(OptionFormat, OptionBlockSize,
                        Source.Source.BlockSize.ToString());
                    Dst.SetFilesystemOption(OptionFormat, OptionEraseSize,
                        Source.Source.EraseSize.ToString());
                    Dst.SetFilesystemOption(OptionFormat, OptionBlocks,
                        Source.Source.TotalBlocks.ToString());
                }
            }
        }
    }
}
