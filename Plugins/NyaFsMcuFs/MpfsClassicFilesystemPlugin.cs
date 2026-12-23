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
    /// Microchip MPFS Classic (version 1) web-content filesystem, the
    /// predecessor of MPFS2 used by the original Microchip TCP/IP HTTP server.
    /// Read/write. Format reference: MPFS.c/MPFS.h (AN833) and the
    /// MPFSClassicBuilder in the MLA/Harmony MPFS2 Utility.
    /// </summary>
    public sealed class MpfsClassicFilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "Microchip MPFS Classic (version 1) web-content filesystem read/write plugin: " +
            "flat root files with 12-byte uppercase names, 17-byte FAT entries, " +
            "END OF FAT ETX marker, DLE-escaped file streams terminated by ETX, " +
            "optional reserved flash offset.";

        private const string OptionFormat = "mpfs-classic";
        private const string OptionReserve = "reserve";

        public MpfsClassicFilesystemPlugin() : base("fs.mpfs-classic", "mpfs-classic", true, true, false)
        {
        }

        public override string DisplayName => "Microchip MPFS Classic";
        public override string[] Aliases => new[]
        {
            "mpfs-classic", "mpfs1", "mpfs-v1", "classic-mpfs", "microchip-mpfs-classic"
        };
        public override string[] Extensions => new[] { "mpfs-classic", "mpfs1" };
        public override bool SupportWrite => true;

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption(OptionReserve, FilesystemOptionType.Integer, "0",
                "Offset of the FAT in the image (reserved flash block, e.g. 32768); 0 for a standalone .bin. Preserved on load.")
        };

        public override bool DetectFilesystem(ImageData Image)
        {
            if ((Image == null) || (Image.Length < MpfsClassicImage.EntrySize) ||
                (Image.Length > MpfsClassicImage.MaxSize))
                return false;
            var Data = Image.Materialize();
            return (Data != null) && MpfsClassicImage.Detect(Data);
        }

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new MpfsClassicReader(Data);
            return new MpfsClassicReaderAdapter(Reader);
        }

        public override Writer GetFilesystemWriter(LinuxFilesystem Fs)
        {
            int Reserve = ReadInt(Fs, OptionReserve, 0);
            if ((Reserve < 0) || (Reserve > MpfsClassicImage.MaxSize - MpfsClassicImage.EntrySize))
                throw new InvalidOperationException("mpfs-classic.reserve is out of range");
            return new BaseFsWriter(new MpfsClassicBuilder(Fs.FsSize, Reserve));
        }

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            string Error = null;
            int Reserve = ReadInt(Fs, OptionReserve, 0);
            if ((Reserve < 0) || (Reserve > MpfsClassicImage.MaxSize - MpfsClassicImage.EntrySize))
                Error = $"mpfs-classic.reserve is out of range (got {Reserve})";
            var Names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            IterateAllFilesystem(Fs, Item =>
            {
                if (Error != null)
                    return;
                if (Item.ItemType == NyaFs.Filesystem.Universal.Types.FilesystemItemType.Directory)
                {
                    if (MpfsClassicImage.NormalizePath(Item.Filename).Length != 0)
                        Error = $"MPFS classic is a flat filesystem and does not support directory '{Item.Filename}'";
                    return;
                }
                if (Item.ItemType != NyaFs.Filesystem.Universal.Types.FilesystemItemType.File)
                {
                    Error = $"MPFS classic supports only flat regular files (got {Item.ItemType} '{Item.Filename}')";
                    return;
                }
                string P = MpfsClassicImage.NormalizePath(Item.Filename);
                if (P.IndexOf('/') >= 0)
                {
                    Error = $"MPFS classic is a flat filesystem and does not support path '{Item.Filename}'";
                    return;
                }
                if (!MpfsClassicBuilder.ValidateName(P, out string Stored, out _, out string NameError))
                {
                    Error = NameError;
                    return;
                }
                if (!Names.Add(Stored))
                    Error = $"duplicate MPFS classic file name '{Stored}'";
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

        private sealed class MpfsClassicReaderAdapter : BaseFsReader
        {
            private readonly MpfsClassicReader Source;

            public MpfsClassicReaderAdapter(MpfsClassicReader Source)
                : base(FsType.Unknown, Source, Source.TotalSize)
            {
                this.Source = Source;
            }

            public override void ReadToFs(LinuxFilesystem Dst)
            {
                base.ReadToFs(Dst);
                if (Source.Source != null)
                    Dst.SetFilesystemOption(OptionFormat, OptionReserve,
                        Source.Source.ReserveOffset.ToString());
            }
        }
    }
}
