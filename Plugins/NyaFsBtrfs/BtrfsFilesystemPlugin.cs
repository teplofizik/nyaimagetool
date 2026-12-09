using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;
using System;

namespace NyaFsBtrfs
{
    /// <summary>Btrfs filesystem plugin (read-only).</summary>
    public class BtrfsFilesystemPlugin : FilesystemPlugin
    {
        public BtrfsFilesystemPlugin() : base("fs.btrfs", "btrfs", true, false, false)
        {
        }

        public override string DisplayName => "Btrfs";

        public override string[] Aliases => new[] { "btrfs" };

        public override bool DetectFilesystem(ImageData Image)
        {
            if ((Image == null) || (Image.Length < 0x10048))
                return false;

            long Size = Math.Min(Image.Length, 0x11000);
            var Head = Image.ReadArray(0, Size);
            return BtrfsReader.IsBtrfs(Head);
        }

        public override Reader GetFilesystemReader(byte[] Data) =>
            new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, new BtrfsReader(Data),
                Data.LongLength);
    }
}
