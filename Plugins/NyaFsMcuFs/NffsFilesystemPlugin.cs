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
    /// Apache Mynewt NFFS (Newtron Flash File System, on-disk version 1).
    /// Read/write. Format reference: apache/mynewt-core fs/nffs (Apache-2.0).
    /// </summary>
    public sealed class NffsFilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "Apache Mynewt NFFS (Newtron Flash File System version 1) read/write filesystem plugin: " +
            "CRC16-protected area headers, inode/block records, supersede sequences, deletions, " +
            "directory tree, 256-byte UTF-8 names, files with reverse block chains.";

        private const string OptionFormat = "nffs";
        private const string OptionAreas = "areas";

        public NffsFilesystemPlugin() : base("fs.nffs", "nffs", true, true, false)
        {
        }

        public override string DisplayName => "Apache Mynewt NFFS";
        public override string[] Aliases => new[] { "nffs", "mynewt-nffs", "newtron-flash", "mynewt" };
        public override string[] Extensions => new[] { "nffs" };
        public override bool SupportWrite => true;

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption(OptionAreas, FilesystemOptionType.Integer, "4",
                "Number of equal NFFS flash areas (2..64, default 4; first area is scratch)")
        };

        public override bool DetectFilesystem(ImageData Image)
        {
            if ((Image == null) || (Image.Length < 64) || (Image.Length > NffsImage.MaxSize))
                return false;
            var Data = Image.Materialize();
            return (Data != null) && (NffsImage.TryParse(Data) != null);
        }

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new NffsReader(Data);
            return new NffsReaderAdapter(Reader);
        }

        public override Writer GetFilesystemWriter(LinuxFilesystem Fs)
        {
            int Areas = ReadInt(Fs, OptionAreas, 4);
            return new BaseFsWriter(new NffsBuilder(Fs.FsSize, Areas));
        }

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            string Error = null;
            int Areas = ReadInt(Fs, OptionAreas, 4);
            if ((Areas < NffsBuilder.MinAreas) || (Areas > NffsBuilder.MaxAreas))
                Error = $"nffs.areas must be {NffsBuilder.MinAreas}..{NffsBuilder.MaxAreas} (got {Areas})";

            IterateAllFilesystem(Fs, Item =>
            {
                if (Error != null)
                    return;
                if (Item.ItemType == NyaFs.Filesystem.Universal.Types.FilesystemItemType.Directory)
                {
                    if (!NffsBuilder.ValidatePath(Item.Filename, out string DirError))
                        Error = DirError;
                    return;
                }
                if (Item.ItemType != NyaFs.Filesystem.Universal.Types.FilesystemItemType.File)
                {
                    Error = $"nffs supports only regular files and directories (got {Item.ItemType} '{Item.Filename}')";
                    return;
                }
                if (!NffsBuilder.ValidatePath(Item.Filename, out string FileError))
                    Error = FileError;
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

        private sealed class NffsReaderAdapter : BaseFsReader
        {
            private readonly NffsReader Source;

            public NffsReaderAdapter(NffsReader Source)
                : base(FsType.Unknown, Source, Source.TotalSize)
            {
                this.Source = Source;
            }

            public override void ReadToFs(LinuxFilesystem Dst)
            {
                base.ReadToFs(Dst);
                if (Source.Source != null)
                {
                    Dst.SetFilesystemOption(OptionFormat, OptionAreas,
                        Source.Source.Areas.Length.ToString());
                }
            }
        }
    }
}
