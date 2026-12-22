using System;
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
    /// NuttX SMARTFS filesystem plugin. Read/write. Format reference:
    /// NuttX fs/smartfs and shizacat/smartfs-tools (Apache-2.0).
    /// </summary>
    public sealed class SmartFsFilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "NuttX SMARTFS filesystem plugin. Read/write. Format reference: NuttX fs/smartfs and " +
            "shizacat/smartfs-tools (Apache-2.0).";

        private const string OptionSector = "sector";
        private const string OptionErase = "erase";
        private const string OptionMaxName = "maxname";

        public SmartFsFilesystemPlugin() : base("fs.smartfs", "smartfs", true, true, false)
        {
        }

        public override string DisplayName => "NuttX SMARTFS";
        public override string[] Aliases => new[] { "smartfs", "nuttx-smartfs", "smart" };
        public override bool SupportWrite => true;

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption(OptionSector, FilesystemOptionType.Size, "1024",
                "SMARTFS sector size (256..32768, power of two)"),
            new FilesystemOption(OptionErase, FilesystemOptionType.Size, "4096",
                "SMARTFS erase block size (multiple of the sector size)"),
            new FilesystemOption(OptionMaxName, FilesystemOptionType.Integer, "32",
                "SMARTFS maximum file name length (1..255)")
        };

        public override bool DetectFilesystem(ImageData Image)
        {
            if ((Image == null) || (Image.Length < 1024) || (Image.Length > SmartFsImage.MaxSize))
                return false;

            var Data = Image.Materialize();
            return (Data != null) && (SmartFsImage.TryParse(Data) != null);
        }

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new SmartFsReader(Data);
            return new SmartFsReaderAdapter(Reader);
        }

        public override Writer GetFilesystemWriter(LinuxFilesystem Fs)
        {
            var Sector = ReadInt(Fs, OptionSector, 1024);
            var Erase = ReadInt(Fs, OptionErase, 4096);
            var MaxName = ReadInt(Fs, OptionMaxName, 32);
            return new BaseFsWriter(new SmartFsBuilder(Fs.FsSize, Sector, Erase, MaxName));
        }

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            var MaxName = ReadInt(Fs, OptionMaxName, 32);
            var Error = (string)null;

            IterateAllFilesystem(Fs, Item =>
            {
                if (Error != null)
                    return;

                if (Item.ItemType == NyaFs.Filesystem.Universal.Types.FilesystemItemType.Directory)
                    return;

                if (Item.ItemType != NyaFs.Filesystem.Universal.Types.FilesystemItemType.File)
                {
                    Error = $"smartfs supports only regular files and directories (got {Item.ItemType} '{Item.Filename}')";
                    return;
                }

                if (Item.ShortFilename.Length > MaxName)
                    Error = $"name '{Item.ShortFilename}' is too long for smartfs (max {MaxName})";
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
            var Value = Fs.GetFilesystemOption("smartfs", Name);
            return Int32.TryParse(Value, out var Parsed) ? Parsed : Default;
        }

        private sealed class SmartFsReaderAdapter : BaseFsReader
        {
            private readonly SmartFsReader Source;

            public SmartFsReaderAdapter(SmartFsReader Source)
                : base(FsType.Unknown, Source, Source.TotalSize)
            {
                this.Source = Source;
            }

            public override void ReadToFs(LinuxFilesystem Dst)
            {
                base.ReadToFs(Dst);
                if (Source.Source != null)
                {
                    Dst.SetFilesystemOption("smartfs", OptionSector, Source.Source.SectorSize.ToString());
                    Dst.SetFilesystemOption("smartfs", OptionMaxName, Source.Source.MaxNameLength.ToString());
                }
            }
        }
    }
}
