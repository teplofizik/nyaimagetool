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
    /// OSFS (Overly Simplified File System) — EEPROM filesystem for Arduino/AVR.
    /// Read/write. Reference: https://github.com/charlesbaynham/OSFS .
    /// </summary>
    public sealed class OsfsFilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "OSFS (Overly Simplified File System) — EEPROM filesystem for Arduino/AVR. Read/write. Reference: " +
            "https://github.com/charlesbaynham/OSFS .";

        public OsfsFilesystemPlugin() : base("fs.osfs", "osfs", true, true, false)
        {
        }

        public override FsType FsType => FsType.Unknown;

        public override string DisplayName => "OSFS (Arduino EEPROM)";
        public override string[] Aliases => new[] { "osfs", "overly-simplified-fs", "osfs-eeprom" };
        public override bool SupportWrite => true;

        public override bool DetectFilesystem(ImageData Image)
        {
            if ((Image == null) || (Image.Length < OsfsImage.FsInfoSize + OsfsImage.HeaderSize))
                return false;
            if (Image.Length > OsfsImage.MaxSize)
                return false;

            var Data = Image.Materialize();
            return (Data != null) && (OsfsImage.TryParse(Data) != null);
        }

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new OsfsReader(Data);
            return new BaseFsReader(FsType.Unknown, Reader, Reader.TotalSize);
        }

        public override Writer GetFilesystemWriter(LinuxFilesystem Fs)
        {
            return new BaseFsWriter(new OsfsBuilder(Fs.FsSize));
        }

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            var Size = ((Fs.FsSize > 0) && (Fs.FsSize <= Int32.MaxValue)) ? (int)Fs.FsSize : 1024;
            if ((Size < OsfsImage.FsInfoSize + OsfsImage.HeaderSize) || (Size > OsfsImage.MaxSize))
            {
                Log.Error(0, $"osfs size must be {OsfsImage.FsInfoSize + OsfsImage.HeaderSize}..{OsfsImage.MaxSize} bytes");
                return false;
            }

            var Error = (string)null;
            var Total = OsfsImage.FsInfoSize;

            IterateAllFilesystem(Fs, Item =>
            {
                if (Error != null)
                    return;

                if (Item.ItemType == FilesystemItemType.Directory)
                    return;

                if (Item.ItemType != FilesystemItemType.File)
                {
                    Error = $"osfs supports only regular files (got {Item.ItemType} '{Item.Filename}')";
                    return;
                }

                var Name = Item.ShortFilename.Replace('/', '_').Replace('\\', '_');
                if (Name.Length > OsfsImage.NameLength)
                {
                    Error = $"name '{Name}' is too long for osfs (max {OsfsImage.NameLength})";
                    return;
                }

                foreach (var Ch in Name)
                    if ((Ch < 0x20) || (Ch > 0x7E))
                    {
                        Error = $"name '{Name}' contains a non-printable character";
                        return;
                    }

                var FileSize = (Item as NyaFs.Filesystem.Universal.Items.File)?.Content?.Length ?? 0;
                Total += OsfsImage.HeaderSize + FileSize;
            });

            if ((Error == null) && (Total > Size))
                Error = $"files need {Total} bytes; the {Size}-byte osfs image has no room for them";

            if (Error != null)
            {
                Log.Error(0, Error);
                return false;
            }

            return true;
        }
    }
}
