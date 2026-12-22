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
    /// NASA EEFS filesystem (also feilipu/avr_eefs). Read/write, flat namespace,
    /// up to 32 files. Format reference:
    /// https://github.com/nasa/EEFS and https://github.com/feilipu/avr_eefs.
    /// </summary>
    public sealed class EefsFilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "NASA EEFS filesystem (also feilipu/avr_eefs). Read/write, flat namespace, up to 32 files. Format " +
            "reference: https://github.com/nasa/EEFS and https://github.com/feilipu/avr_eefs.";

        private const string OptionFormat = "eefs";
        private const string OptionSpare = "spare";
        private const string OptionBigEndian = "bigendian";

        public EefsFilesystemPlugin() : base("fs.eefs", "eefs", true, true, false)
        {
        }

        public override string DisplayName => "NASA EEFS (EEPROM)";
        public override string[] Aliases => new[] { "eefs", "nasa-eefs", "avr-eefs" };
        public override bool SupportWrite => true;

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption(OptionSpare, FilesystemOptionType.Integer, "512",
                "Spare bytes reserved after each file (default 512)"),
            new FilesystemOption(OptionBigEndian, FilesystemOptionType.Bool, "false",
                "Write a big-endian EEFS image")
        };

        public override bool DetectFilesystem(ImageData Image)
        {
            if ((Image == null) || (Image.Length < EefsImage.FatSize + EefsImage.FileHeaderSize))
                return false;
            if (Image.Length > EefsImage.MaxSize)
                return false;

            var Data = Image.Materialize();
            return (Data != null) && (EefsImage.TryParse(Data) != null);
        }

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new EefsReader(Data);
            return new EefsReaderAdapter(Reader);
        }

        public override Writer GetFilesystemWriter(LinuxFilesystem Fs)
        {
            var Spare = ReadInt(Fs, OptionSpare, 512);
            var Big = ReadBool(Fs, OptionBigEndian, false);
            return new BaseFsWriter(new EefsBuilder(Fs.FsSize, Spare, Big));
        }

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            string Error = null;
            var Count = 0;
            var Names = new HashSet<string>(StringComparer.Ordinal);

            IterateAllFilesystem(Fs, Item =>
            {
                if (Error != null)
                    return;

                if (Item.ItemType == NyaFs.Filesystem.Universal.Types.FilesystemItemType.Directory)
                    return;

                if (Item.ItemType != NyaFs.Filesystem.Universal.Types.FilesystemItemType.File)
                {
                    Error = $"eefs supports only regular files (got {Item.ItemType} '{Item.Filename}')";
                    return;
                }

                Count++;
                if (Count > EefsImage.MaxFiles)
                {
                    Error = $"eefs supports at most {EefsImage.MaxFiles} files";
                    return;
                }

                var Name = Item.ShortFilename.Replace('/', '_');
                if (Name.Length > EefsImage.MaxNameLength - 1)
                    Error = $"name '{Name}' is too long for eefs (max {EefsImage.MaxNameLength - 1})";
                else if (!Names.Add(Name))
                    Error = $"duplicate eefs name '{Name}'";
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
            return Int32.TryParse(Value, out var Parsed) ? Parsed : Default;
        }

        private static bool ReadBool(LinuxFilesystem Fs, string Name, bool Default)
        {
            var Value = Fs.GetFilesystemOption(OptionFormat, Name);
            if (Boolean.TryParse(Value, out var Parsed))
                return Parsed;
            return Default;
        }

        private sealed class EefsReaderAdapter : BaseFsReader
        {
            private readonly EefsReader Source;

            public EefsReaderAdapter(EefsReader Source)
                : base(FsType.Unknown, Source, Source.TotalSize)
            {
                this.Source = Source;
            }

            public override void ReadToFs(LinuxFilesystem Dst)
            {
                base.ReadToFs(Dst);
                if (Source.Source != null)
                    Dst.SetFilesystemOption(OptionFormat, OptionBigEndian,
                        Source.Source.BigEndian ? "true" : "false");
            }
        }
    }
}
