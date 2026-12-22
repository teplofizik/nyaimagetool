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
    /// Contiki / Contiki-NG Coffee file system (flat namespace, page-based).
    /// Read/write. Format reference: contiki-ng os/storage/cfs/cfs-coffee.c
    /// (BSD-3-Clause). Supports the standard 256-byte page / 16-byte name
    /// geometry, physical or logical bit convention and micro-log overlays.
    /// </summary>
    public sealed class CoffeeFilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "Contiki / Contiki-NG Coffee filesystem read/write plugin: flat root files, " +
            "256-byte pages, 26-byte headers with 16-byte names, physical (inverted 0xFF) " +
            "or logical flash images, micro-log overlays, obsolete/isolated page handling.";

        private const string OptionFormat = "coffee";
        private const string OptionPhysical = "physical";

        public CoffeeFilesystemPlugin() : base("fs.coffee", "coffee", true, true, false)
        {
        }

        public override string DisplayName => "Contiki Coffee";
        public override string[] Aliases => new[]
        {
            "coffee", "contiki-coffee", "cfs-coffee", "contiki", "coffee-fs"
        };
        public override string[] Extensions => new[] { "coffee" };
        public override bool SupportWrite => true;

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption(OptionPhysical, FilesystemOptionType.Bool, "true",
                "Write a physical NOR flash image (erased 0xFF, inverted bits) instead of logical erased 0x00")
        };

        public override bool DetectFilesystem(ImageData Image)
        {
            if ((Image == null) || (Image.Length < CoffeeImage.PageSize) ||
                (Image.Length > CoffeeImage.MaxSize) ||
                (Image.Length % CoffeeImage.PageSize != 0))
                return false;
            var Data = Image.Materialize();
            return (Data != null) && CoffeeImage.Detect(Data);
        }

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new CoffeeReader(Data);
            return new CoffeeReaderAdapter(Reader);
        }

        public override Writer GetFilesystemWriter(LinuxFilesystem Fs)
        {
            bool Physical = ReadBool(Fs, OptionPhysical, true);
            return new BaseFsWriter(new CoffeeBuilder(Fs.FsSize, Physical));
        }

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            string Error = null;
            var Names = new HashSet<string>(StringComparer.Ordinal);
            IterateAllFilesystem(Fs, Item =>
            {
                if (Error != null)
                    return;
                if (Item.ItemType == NyaFs.Filesystem.Universal.Types.FilesystemItemType.Directory)
                {
                    if (CoffeeImage.Normalize(Item.Filename).Length != 0)
                        Error = $"coffee is a flat filesystem and does not support directory '{Item.Filename}'";
                    return;
                }
                if (Item.ItemType != NyaFs.Filesystem.Universal.Types.FilesystemItemType.File)
                {
                    Error = $"coffee supports only flat regular files (got {Item.ItemType} '{Item.Filename}')";
                    return;
                }
                string Name = CoffeeImage.Normalize(Item.Filename);
                if (Name.IndexOf('/') >= 0)
                {
                    Error = $"coffee is a flat filesystem and does not support path '{Item.Filename}'";
                    return;
                }
                if (!CoffeeBuilder.ValidateName(Name, out _, out string NameError))
                {
                    Error = NameError;
                    return;
                }
                if (!Names.Add(Name))
                    Error = $"duplicate Coffee file name '{Name}'";
            });
            if (Error != null)
            {
                Log.Error(0, Error);
                return false;
            }
            return true;
        }

        private static bool ReadBool(LinuxFilesystem Fs, string Name, bool Default)
        {
            var Value = Fs.GetFilesystemOption(OptionFormat, Name);
            if (Boolean.TryParse(Value, out bool Parsed))
                return Parsed;
            return Default;
        }

        private sealed class CoffeeReaderAdapter : BaseFsReader
        {
            private readonly CoffeeReader Source;

            public CoffeeReaderAdapter(CoffeeReader Source)
                : base(FsType.Unknown, Source, Source.TotalSize)
            {
                this.Source = Source;
            }

            public override void ReadToFs(LinuxFilesystem Dst)
            {
                base.ReadToFs(Dst);
                if (Source.Source != null)
                    Dst.SetFilesystemOption(OptionFormat, OptionPhysical,
                        Source.Source.Physical ? "true" : "false");
            }
        }
    }
}
