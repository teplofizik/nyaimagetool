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
    /// NuttX CROMFS (Compressed Read-Only File System), flat in-memory image
    /// with ZV LZF compressed blocks. Read/write plugin. Format reference:
    /// apache/nuttx fs/cromfs and tools/gencromfs.c (Apache-2.0).
    /// </summary>
    public sealed class CromfsFilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "NuttX CROMFS (Compressed Read-Only File System) read/write plugin: " +
            "flat in-memory image, packed 20-byte nodes, directory peer chains with " +
            "'.'/'..' hardlink nodes, 512-byte LZF (ZV type 1) or uncompressed " +
            "(ZV type 0) data blocks, read-only permissions.";

        public CromfsFilesystemPlugin() : base("fs.cromfs", "cromfs", true, true, false)
        {
        }

        public override string DisplayName => "NuttX CROMFS";
        public override string[] Aliases => new[]
        {
            "cromfs", "nuttx-cromfs", "nuttx-compressed-romfs", "compressed-romfs"
        };
        public override string[] Extensions => new[] { "cromfs" };
        public override bool SupportWrite => true;

        public override bool DetectFilesystem(ImageData Image)
        {
            if ((Image == null) || (Image.Length < CromfsImage.VolumeHeaderSize) ||
                (Image.Length > CromfsImage.MaxSize))
                return false;
            var Data = Image.Materialize();
            return (Data != null) && CromfsImage.Detect(Data);
        }

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new CromfsReader(Data);
            return new CromfsReaderAdapter(Reader);
        }

        public override Writer GetFilesystemWriter(LinuxFilesystem Fs) =>
            new BaseFsWriter(new CromfsBuilder());

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            string Error = null;
            IterateAllFilesystem(Fs, Item =>
            {
                if (Error != null)
                    return;
                if ((Item.ItemType != NyaFs.Filesystem.Universal.Types.FilesystemItemType.Directory) &&
                    (Item.ItemType != NyaFs.Filesystem.Universal.Types.FilesystemItemType.File))
                {
                    Error = $"CROMFS supports only files and directories (got {Item.ItemType} '{Item.Filename}')";
                    return;
                }
                string P = CromfsImage.NormalizePath(Item.Filename);
                if (P.Length == 0)
                    return;
                foreach (string Part in P.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (!CromfsBuilder.ValidateName(Part, out _, out string NameError))
                    {
                        Error = NameError;
                        return;
                    }
                }
            });
            if (Error != null)
            {
                Log.Error(0, Error);
                return false;
            }
            return true;
        }

        private sealed class CromfsReaderAdapter : BaseFsReader
        {
            public CromfsReaderAdapter(CromfsReader Source)
                : base(FsType.Unknown, Source, Source.TotalSize)
            {
            }
        }
    }
}
