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
    /// RT-Thread CROMFS (compressed ROM filesystem), a 256-byte CROMFSMG
    /// header with raw 16-byte-aligned directory entries and zlib-compressed
    /// files. Read/write. This is a different format from NuttX CROMFS
    /// (fs.cromfs, magic "CROM"). Reference: RT-Thread
    /// components/dfs/dfs_v1/filesystems/cromfs/dfs_cromfs.c (Apache-2.0).
    /// </summary>
    public sealed class RtCromfsFilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "RT-Thread CROMFS compressed ROM filesystem read/write plugin: " +
            "256-byte CROMFSMG partition header, raw 16-byte-aligned directory " +
            "entries with zlib-compressed per-file payloads, read-only 0666/0777 modes.";

        public RtCromfsFilesystemPlugin() : base("fs.rt-cromfs", "rt-cromfs", true, true, false)
        {
        }

        public override string DisplayName => "RT-Thread CROMFS";
        public override string[] Aliases => new[]
        {
            "rt-cromfs", "rtthread-cromfs", "rtt-cromfs", "cromfsmg", "cromfs-rt"
        };
        public override string[] Extensions => new[] { "cromfsmg", "rcromfs" };
        public override bool SupportWrite => true;

        public override bool DetectFilesystem(ImageData Image)
        {
            if ((Image == null) || (Image.Length < RtCromfsImage.HeaderSize) ||
                (Image.Length > RtCromfsImage.MaxSize))
                return false;
            var Data = Image.Materialize();
            return (Data != null) && RtCromfsImage.Detect(Data);
        }

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new RtCromfsReader(Data);
            return new RtCromfsReaderAdapter(Reader);
        }

        public override Writer GetFilesystemWriter(LinuxFilesystem Fs) =>
            new BaseFsWriter(new RtCromfsBuilder());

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
                    Error = $"RT-Thread CROMFS supports only files and directories (got {Item.ItemType} '{Item.Filename}')";
                    return;
                }
                string P = RtCromfsImage.NormalizePath(Item.Filename);
                if (P.Length == 0)
                    return;
                foreach (string Part in P.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (!RtCromfsBuilder.ValidateName(Part, out _, out string NameError))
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

        private sealed class RtCromfsReaderAdapter : BaseFsReader
        {
            public RtCromfsReaderAdapter(RtCromfsReader Source)
                : base(FsType.Unknown, Source, Source.TotalSize)
            {
            }
        }
    }
}
