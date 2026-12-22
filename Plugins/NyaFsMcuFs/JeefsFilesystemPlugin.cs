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
    /// JEEFS (JetHome EEPROM filesystem) plugin: a small flat filesystem for ~8 KiB
    /// onboard EEPROMs, used by JetHome devices. Magic "JETHOME\0" at offset 0.
    /// Format: https://github.com/jethome-iot/jeefs .
    /// </summary>
    public sealed class JeefsFilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "JEEFS (JetHome EEPROM filesystem) plugin: a small flat filesystem for ~8 KiB onboard EEPROMs, used by" +
            "JetHome devices. Magic \"JETHOME\\0\" at offset 0. Format: https://github.com/jethome-iot/jeefs .";

        private const string OptionFormat = "jeefs";
        private const string OptionHeader = "header";

        public JeefsFilesystemPlugin() : base("fs.jeefs", "jeefs", true, true, false)
        {
        }

        // Vendor filesystem: keep Unknown so the plugin also builds against NyaFs
        // versions that predate the FsType.Jeefs enum value. The format name
        // ("jeefs") remains the public identity.
        public override FsType FsType => FsType.Unknown;

        public override string DisplayName => "JEEFS (JetHome EEPROM)";
        public override string[] Aliases => new[] { "jethome", "jethome-eeprom", "jethome-eeprom-fs" };

        public override bool DetectFilesystem(ImageData Image)
        {
            if ((Image == null) || (Image.Length < JeefsImage.HeaderCompactSize))
                return false;

            var Head = Image.ReadArray(0, (int)Math.Min(Image.Length, JeefsImage.MagicSize + 1));
            if ((Head.Length < JeefsImage.MagicSize + 1) || !JeefsImage.HasMagic(Head))
                return false;

            var Version = Image.ReadByte(8);
            if ((Version < 1) || (Version > 4))
                return false;

            return Image.Length >= JeefsImage.HeaderSizeForVersion(Version);
        }

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var FsReader = new JeefsReader(Data);
            return new JeefsReaderAdapter(FsType.Unknown, FsReader, FsReader.TotalSize, FsReader.HeaderBytes);
        }

        public override Writer GetFilesystemWriter(LinuxFilesystem Fs)
        {
            byte[] Header = null;
            var Encoded = Fs.GetFilesystemOption(OptionFormat, OptionHeader);
            if (!string.IsNullOrEmpty(Encoded))
            {
                try { Header = Convert.FromBase64String(Encoded); }
                catch (FormatException) { Header = null; }
            }

            int Size = ((Fs.FsSize > 0) && (Fs.FsSize <= Int32.MaxValue)) ? (int)Fs.FsSize : 0;
            return new BaseFsWriter(new JeefsBuilder(Size, Header));
        }

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            string Error = null;

            IterateAllFilesystem(Fs, Item =>
            {
                if (Error != null)
                    return;

                if (Item.ItemType == FilesystemItemType.Directory)
                    return; // implicit, jeefs has no directories

                if (Item.ItemType != FilesystemItemType.File)
                {
                    Error = $"jeefs supports only regular files (got {Item.ItemType} '{Item.Filename}')";
                    return;
                }

                var Name = JeefsBuilder.NormalizeName(Item.Filename);
                if (!JeefsBuilder.IsValidName(Name))
                {
                    Error = $"name '{Name}' is not valid for jeefs (printable ASCII, max {JeefsImage.MaxNameLength} bytes)";
                    return;
                }

                var Size = (Item as NyaFs.Filesystem.Universal.Items.File)?.Content?.Length ?? 0;
                if (Size == 0)
                {
                    Error = $"file '{Name}' is empty; jeefs does not allow zero-size files";
                    return;
                }

                if (Size > JeefsImage.MaxFileSize)
                {
                    Error = $"file '{Name}' is {Size} bytes; jeefs supports at most {JeefsImage.MaxFileSize}";
                    return;
                }
            });

            if (Error != null)
            {
                Log.Error(0, Error);
                return false;
            }

            return true;
        }

        /// <summary>
        /// Keeps the loaded board header so that a store back to jeefs preserves the
        /// board identity (name, serial, USID, CPUID, MAC, signature) instead of
        /// writing a blank header.
        /// </summary>
        private sealed class JeefsReaderAdapter : BaseFsReader
        {
            private readonly byte[] Header;

            public JeefsReaderAdapter(FsType Type, IFilesystemReader Reader, long Size, byte[] Header)
                : base(Type, Reader, Size)
            {
                this.Header = Header;
            }

            public override void ReadToFs(LinuxFilesystem Dst)
            {
                base.ReadToFs(Dst);

                if ((Header != null) && (Header.Length > 0))
                    Dst.SetFilesystemOption(OptionFormat, OptionHeader, Convert.ToBase64String(Header));
            }
        }
    }
}
