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
    /// slviajero/EepromFS slot filesystem. Read/write; flat namespace.
    /// Reference: https://github.com/slviajero/EepromFS .
    /// </summary>
    public sealed class EepromFsFilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "slviajero/EepromFS slot filesystem. Read/write; flat namespace. Reference: " +
            "https://github.com/slviajero/EepromFS .";

        private const string OptionFormat = "eepromfs";
        private const string OptionSlots = "slots";

        public EepromFsFilesystemPlugin() : base("fs.eepromfs", "eepromfs", true, true, false)
        {
        }

        public override string DisplayName => "EepromFS (slot EEPROM)";
        public override string[] Aliases => new[] { "eepromfs", "eeprom-fs", "slotfs", "slviajero-eepromfs" };
        public override bool SupportWrite => true;

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption(OptionSlots, FilesystemOptionType.Integer, "8",
                "Number of equal-sized slots (1..255)")
        };

        public override bool DetectFilesystem(ImageData Image)
        {
            if ((Image == null) || (Image.Length <= EepromFsImage.HeaderSize + EepromFsImage.FileHeaderSize))
                return false;
            if (Image.Length > EepromFsImage.MaxSize)
                return false;

            var Data = Image.Materialize();
            return (Data != null) && EepromFsImage.Detect(Data);
        }

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new EepromFsReader(Data);
            return new EepromFsReaderAdapter(Reader);
        }

        public override Writer GetFilesystemWriter(LinuxFilesystem Fs)
        {
            var Slots = ReadInt(Fs, OptionSlots, 8);
            return new BaseFsWriter(new EepromFsBuilder(Fs.FsSize, Slots));
        }

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            var Slots = ReadInt(Fs, OptionSlots, 8);
            if ((Slots < 1) || (Slots > EepromFsImage.MaxSlots))
            {
                Log.Error(0, "eepromfs slot count must be 1..255");
                return false;
            }

            var Size = (int)((Fs.FsSize > 0) ? Fs.FsSize : 4096);
            if ((Size <= EepromFsImage.HeaderSize) || (Size > EepromFsImage.MaxSize))
            {
                Log.Error(0, $"eepromfs image size must be 5..{EepromFsImage.MaxSize} bytes");
                return false;
            }

            var SlotSize = (EepromFsImage.StorageSizeFor(Size) - EepromFsImage.HeaderSize) / Slots;
            var MaxFileSize = SlotSize - EepromFsImage.FileHeaderSize;
            var Error = (string)null;
            var Count = 0;

            IterateAllFilesystem(Fs, Item =>
            {
                if (Error != null)
                    return;

                if (Item.ItemType == NyaFs.Filesystem.Universal.Types.FilesystemItemType.Directory)
                    return;

                if (Item.ItemType != NyaFs.Filesystem.Universal.Types.FilesystemItemType.File)
                {
                    Error = $"eepromfs supports only regular files (got {Item.ItemType} '{Item.Filename}')";
                    return;
                }

                Count++;
                var Name = Item.ShortFilename.Replace('/', '_');
                if (Name.Length > EepromFsImage.MaxNameLength)
                    Error = $"name '{Name}' is too long for eepromfs (max {EepromFsImage.MaxNameLength})";
                else if (MaxFileSize <= 0)
                    Error = "eepromfs slots are too small";
                else if (Item is NyaFs.Filesystem.Universal.Items.File F && (F.Content?.Length ?? 0) > MaxFileSize)
                    Error = $"file '{Name}' is too big for one slot (max {MaxFileSize})";
            });

            if ((Error == null) && (Count > Slots))
                Error = $"eepromfs has {Slots} slots but {Count} files";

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

        private sealed class EepromFsReaderAdapter : BaseFsReader
        {
            private readonly EepromFsReader Source;

            public EepromFsReaderAdapter(EepromFsReader Source)
                : base(FsType.Unknown, Source, Source.TotalSize)
            {
                this.Source = Source;
            }

            public override void ReadToFs(LinuxFilesystem Dst)
            {
                base.ReadToFs(Dst);
                if (Source.Source != null)
                    Dst.SetFilesystemOption(OptionFormat, OptionSlots, Source.Source.Slots.ToString());
            }
        }
    }
}
