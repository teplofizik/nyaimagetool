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
    /// NuttX NXFFS (NuttX Flash File System) flat flash filesystem.
    /// Read/write. Format reference: apache/nuttx fs/nxffs (Apache-2.0).
    /// Supports normal erase state 0xFF or 0x00 and block sizes 64..65536.
    /// </summary>
    public sealed class NxffsFilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "NuttX NXFFS flash filesystem read/write plugin: flat root files, " +
            "block headers with bad-block flags, CRC32-protected inode and data " +
            "blocks, deleted-record scanning and 0xFF/0x00 erase states.";

        private const string OptionFormat = "nxffs";
        private const string OptionBlockSize = "blocksize";
        private const string OptionErased = "erased";

        public NxffsFilesystemPlugin() : base("fs.nxffs", "nxffs", true, true, false)
        {
        }

        public override string DisplayName => "NuttX NXFFS";
        public override string[] Aliases => new[]
        {
            "nxffs", "nuttx-nxffs", "nuttx", "nxffs-flash"
        };
        public override string[] Extensions => new[] { "nxffs" };
        public override bool SupportWrite => true;

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption(OptionBlockSize, FilesystemOptionType.Integer, "512",
                "NXFFS read/write block size in bytes (power of two 64..65536; auto-detected on read, default 512 on write)"),
            new FilesystemOption(OptionErased, FilesystemOptionType.Integer, "255",
                "Flash erased byte value: 255 (0xFF) or 0 (0x00)")
        };

        public override bool DetectFilesystem(ImageData Image)
        {
            if ((Image == null) || (Image.Length < NxffsImage.MinBlockSize) ||
                (Image.Length > NxffsImage.MaxSize))
                return false;
            var Data = Image.Materialize();
            return (Data != null) && NxffsImage.Detect(Data);
        }

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new NxffsReader(Data);
            return new NxffsReaderAdapter(Reader);
        }

        public override Writer GetFilesystemWriter(LinuxFilesystem Fs)
        {
            int BlockSize = ReadInt(Fs, OptionBlockSize, 512);
            int Erased = ReadInt(Fs, OptionErased, 255);
            if ((Erased != 0) && (Erased != 255))
                throw new InvalidOperationException("nxffs.erased must be 255 or 0");
            return new BaseFsWriter(new NxffsBuilder(Fs.FsSize, BlockSize, (byte)Erased));
        }

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            string Error = null;
            int BlockSize = ReadInt(Fs, OptionBlockSize, 512);
            int Erased = ReadInt(Fs, OptionErased, 255);
            if (!NxffsBuilder.ValidateBlockSize(BlockSize))
                Error = $"nxffs.blocksize must be a power of two in {NxffsImage.MinBlockSize}..{NxffsImage.MaxBlockSize} (got {BlockSize})";
            else if ((Erased != 0) && (Erased != 255))
                Error = $"nxffs.erased must be 255 or 0 (got {Erased})";

            var Names = new HashSet<string>(StringComparer.Ordinal);
            IterateAllFilesystem(Fs, Item =>
            {
                if (Error != null)
                    return;
                if (Item.ItemType == NyaFs.Filesystem.Universal.Types.FilesystemItemType.Directory)
                {
                    if (NxffsImage.Normalize(Item.Filename).Length != 0)
                        Error = $"NXFFS is a flat filesystem and does not support directory '{Item.Filename}'";
                    return;
                }
                if (Item.ItemType != NyaFs.Filesystem.Universal.Types.FilesystemItemType.File)
                {
                    Error = $"NXFFS supports only flat regular files (got {Item.ItemType} '{Item.Filename}')";
                    return;
                }
                string Name = NxffsImage.Normalize(Item.Filename);
                if (Name.IndexOf('/') >= 0)
                {
                    Error = $"NXFFS plugin is flat and does not support path '{Item.Filename}'";
                    return;
                }
                if (!NxffsBuilder.ValidateName(Name, out _, out string NameError))
                {
                    Error = NameError;
                    return;
                }
                if (!Names.Add(Name))
                    Error = $"duplicate NXFFS file name '{Name}'";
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

        private sealed class NxffsReaderAdapter : BaseFsReader
        {
            private readonly NxffsReader Source;

            public NxffsReaderAdapter(NxffsReader Source)
                : base(FsType.Unknown, Source, Source.TotalSize)
            {
                this.Source = Source;
            }

            public override void ReadToFs(LinuxFilesystem Dst)
            {
                base.ReadToFs(Dst);
                if (Source.Source != null)
                {
                    Dst.SetFilesystemOption(OptionFormat, OptionBlockSize,
                        Source.Source.BlockSize.ToString());
                    Dst.SetFilesystemOption(OptionFormat, OptionErased,
                        Source.Source.ErasedState.ToString());
                }
            }
        }
    }
}
