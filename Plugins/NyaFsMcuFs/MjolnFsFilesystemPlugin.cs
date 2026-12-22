using System;
using NyaFs;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Elements.Fs.Writer;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;

namespace NyaFsMcuFs
{
    /// <summary>
    /// MjolnFS (styropyr0/MjolnFS) — flat filesystem for AT24C04..AT24C512
    /// EEPROMs. Read/write. Reference: https://github.com/styropyr0/MjolnFS .
    /// </summary>
    public sealed class MjolnFsFilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "MjolnFS (styropyr0/MjolnFS) — flat filesystem for AT24C04..AT24C512 EEPROMs. Read/write. Reference: " +
            "https://github.com/styropyr0/MjolnFS .";

        public MjolnFsFilesystemPlugin() : base("fs.mjolnfs", "mjolnfs", true, true, false)
        {
        }

        public override FsType FsType => FsType.Unknown;

        public override string DisplayName => "MjolnFS (AT24C EEPROM)";
        public override string[] Aliases => new[] { "mjolnfs", "mjoln", "mjoln-fs", "at24c-fs" };
        public override bool SupportWrite => true;

        public override bool DetectFilesystem(ImageData Image)
        {
            if ((Image == null) || (Image.Length < MjolnFsImage.BootSize + MjolnFsImage.FatEntrySize))
                return false;
            if (Image.Length > MjolnFsImage.MaxSize)
                return false;

            var Data = Image.Materialize();
            return (Data != null) && (MjolnFsImage.TryParse(Data) != null);
        }

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new MjolnFsReader(Data);
            return new BaseFsReader(FsType.Unknown, Reader, Reader.TotalSize);
        }

        public override Writer GetFilesystemWriter(LinuxFilesystem Fs)
        {
            return new BaseFsWriter(new MjolnFsBuilder(Fs.FsSize));
        }

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            var Size = (Fs.FsSize > 0) ? (int)Fs.FsSize : 4096;
            var Reserved = MjolnFsImage.ReservedForSize(Size);
            if (!Reserved.HasValue)
            {
                Log.Error(0, "mjolnfs size must be one of 512, 1024, 2048, 4096, 8192, 16384, 32768, 65536 bytes");
                return false;
            }

            var MaxFileSize = Size - Reserved.Value;
            var Error = (string)null;
            var Count = 0;
            var Total = 0;

            IterateAllFilesystem(Fs, Item =>
            {
                if (Error != null)
                    return;

                if (Item.ItemType == FilesystemItemType.Directory)
                    return;

                if (Item.ItemType != FilesystemItemType.File)
                {
                    Error = $"mjolnfs supports only regular files (got {Item.ItemType} '{Item.Filename}')";
                    return;
                }

                Count++;
                var Name = Item.ShortFilename.Replace('/', '_').Replace('\\', '_');
                if (Name.Length > MjolnFsImage.NameLength)
                {
                    Error = $"name '{Name}' is too long for mjolnfs (max {MjolnFsImage.NameLength})";
                    return;
                }

                foreach (var Ch in Name)
                    if ((Ch < 0x20) || (Ch > 0x7E))
                    {
                        Error = $"name '{Name}' contains a non-printable character";
                        return;
                    }

                var FileSize = (Item as NyaFs.Filesystem.Universal.Items.File)?.Content?.Length ?? 0;
                Total += FileSize;
            });

            if ((Error == null) && (Count > MjolnFsImage.MaxFiles))
                Error = $"mjolnfs supports at most {MjolnFsImage.MaxFiles} files (got {Count})";
            if ((Error == null) && (Total > MaxFileSize))
                Error = $"files use {Total} bytes; a {Size}-byte mjolnfs image has {MaxFileSize} data bytes";

            if (Error != null)
            {
                Log.Error(0, Error);
                return false;
            }

            return true;
        }
    }
}
