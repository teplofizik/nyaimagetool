using System;
using NyaFs;
using NyaFs.Filesystem.Universal;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Elements.Fs.Writer;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;

namespace NyaFsMcuFs
{
    /// <summary>
    /// Microchip MPFS2 web-content filesystem (MLA / Harmony TCP/IP).
    /// Read/write. Format: rene-d/mpfs2 (MIT).
    /// </summary>
    public sealed class Mpfs2FilesystemPlugin : FilesystemPlugin
    {
        public override string Description => "Microchip MPFS2 web-content filesystem (MLA / Harmony TCP/IP). Read/write. Format: rene-d/mpfs2 (MIT).";

        public Mpfs2FilesystemPlugin() : base("fs.mpfs2", "mpfs2", true, true, false)
        {
        }

        public override string DisplayName => "Microchip MPFS2";
        public override string[] Aliases => new[] { "mpfs", "mpfs2", "microchip-mpfs", "microchip-web" };
        public override bool SupportWrite => true;

        public override bool DetectFilesystem(ImageData Image)
        {
            if ((Image == null) || (Image.Length < 8) || (Image.Length > Mpfs2Image.MaxSize))
                return false;

            var Data = Image.Materialize();
            return (Data != null) && (Mpfs2Image.TryParse(Data) != null);
        }

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new Mpfs2Reader(Data);
            return new BaseFsReader(FsType.Unknown, Reader, Reader.TotalSize);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Writer.Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) =>
            new BaseFsWriter(new Mpfs2Builder());

        public override bool CheckFilesystem(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs)
        {
            string Error = null;
            var Names = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);

            IterateAllFilesystem(Fs, Item =>
            {
                if (Error != null)
                    return;

                if (Item.ItemType == NyaFs.Filesystem.Universal.Types.FilesystemItemType.Directory)
                    return;

                if (Item.ItemType != NyaFs.Filesystem.Universal.Types.FilesystemItemType.File)
                {
                    Error = $"mpfs2 supports only regular files and directories (got {Item.ItemType} '{Item.Filename}')";
                    return;
                }

                var Name = Mpfs2Builder.Normalize(Item.Filename);
                if ((Name.Length == 0) || (Name.Length > 63))
                {
                    Error = $"path '{Name}' is not valid for mpfs2 (max 63 bytes)";
                    return;
                }

                if (!Names.Add(Name))
                    Error = $"duplicate mpfs2 path '{Name}'";
            });

            if (Error != null)
            {
                Log.Error(0, Error);
                return false;
            }

            return true;
        }
    }
}
