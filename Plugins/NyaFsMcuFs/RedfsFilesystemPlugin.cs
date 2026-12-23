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
    /// Tuxera (Datalight) Reliance Edge POSIX filesystem, on-disk layout
    /// version 5. Read/write. Reference: tuxera/reliance-edge (GPLv2).
    /// </summary>
    public sealed class RedfsFilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "Tuxera Reliance Edge power-fail-safe flash filesystem read/write plugin " +
            "(layout version 5): master block, dual metaroots with sector/node CRC32, " +
            "inline or external imap bitmap, doubly allocated INODE blocks, INDI/DBLI " +
            "indirect nodes, directory blocks, permissions, uid/gid, mtime and symlinks.";

        private const string OptionFormat = "redfs";
        private const string OptionInodes = "inodes";
        private const string OptionSectorSize = "sector-size";

        public RedfsFilesystemPlugin() : base("fs.redfs", "redfs", true, true, false)
        {
        }

        public override string DisplayName => "Tuxera Reliance Edge";
        public override string[] Aliases => new[]
        {
            "redfs", "reliance-edge", "reliance", "tuxera-edge", "relfs"
        };
        public override string[] Extensions => new[] { "redfs" };
        public override bool SupportWrite => true;

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption(OptionInodes, FilesystemOptionType.Integer, "0",
                "Inode count (0 = auto: max(used, blocks/18) for explicit size; default 16 for auto size)"),
            new FilesystemOption(OptionSectorSize, FilesystemOptionType.Integer, "512",
                "Sector size used by metaroot sector CRC (power of two 128..4096; 512 default)")
        };

        public override bool DetectFilesystem(ImageData Image)
        {
            if ((Image == null) || (Image.Length < RedfsImage.MinBlockSize) ||
                (Image.Length > RedfsImage.MaxSize))
                return false;
            var Data = Image.Materialize();
            return (Data != null) && RedfsImage.Detect(Data);
        }

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new RedfsReader(Data);
            return new RedfsReaderAdapter(Reader);
        }

        public override Writer GetFilesystemWriter(LinuxFilesystem Fs)
        {
            int Inodes = ReadInt(Fs, OptionInodes, 0);
            int SectorSize = ReadInt(Fs, OptionSectorSize, 512);
            if (Inodes < 0)
                throw new InvalidOperationException("redfs.inodes must be 0 (auto) or positive");
            if ((SectorSize < RedfsBuilder.MinSectorSize) ||
                (SectorSize > RedfsBuilder.MaxSectorSize) ||
                ((SectorSize & (SectorSize - 1)) != 0))
                throw new InvalidOperationException(
                    $"redfs.sector-size must be a power of two in {RedfsBuilder.MinSectorSize}..{RedfsBuilder.MaxSectorSize}");
            return new BaseFsWriter(new RedfsBuilder(Fs.FsSize, Inodes, SectorSize));
        }

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            string Error = null;
            int Inodes = ReadInt(Fs, OptionInodes, 0);
            int SectorSize = ReadInt(Fs, OptionSectorSize, 512);
            if (Inodes < 0)
                Error = $"redfs.inodes must be 0 (auto) or positive (got {Inodes})";
            else if ((SectorSize < RedfsBuilder.MinSectorSize) ||
                     (SectorSize > RedfsBuilder.MaxSectorSize) ||
                     ((SectorSize & (SectorSize - 1)) != 0))
                Error = $"redfs.sector-size must be a power of two in {RedfsBuilder.MinSectorSize}..{RedfsBuilder.MaxSectorSize} (got {SectorSize})";

            IterateAllFilesystem(Fs, Item =>
            {
                if (Error != null)
                    return;
                if ((Item.ItemType != NyaFs.Filesystem.Universal.Types.FilesystemItemType.Directory) &&
                    (Item.ItemType != NyaFs.Filesystem.Universal.Types.FilesystemItemType.File) &&
                    (Item.ItemType != NyaFs.Filesystem.Universal.Types.FilesystemItemType.SymLink))
                {
                    Error = $"Reliance Edge supports only files, directories and symlinks (got {Item.ItemType} '{Item.Filename}')";
                    return;
                }
                string P = RedfsImage.NormalizePath(Item.Filename);
                if (P.Length == 0)
                    return;
                foreach (string Part in P.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (!RedfsBuilder.ValidateName(Part, out string NameError))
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

        private sealed class RedfsReaderAdapter : BaseFsReader
        {
            private readonly RedfsReader Source;

            public RedfsReaderAdapter(RedfsReader Source)
                : base(FsType.Unknown, Source, Source.TotalSize)
            {
                this.Source = Source;
            }

            public override void ReadToFs(LinuxFilesystem Dst)
            {
                base.ReadToFs(Dst);
                if (Source.Source != null)
                {
                    Dst.SetFilesystemOption(OptionFormat, OptionInodes,
                        Source.Source.InodeCount.ToString());
                    Dst.SetFilesystemOption(OptionFormat, OptionSectorSize,
                        Source.Source.SectorSize.ToString());
                }
            }
        }
    }
}
