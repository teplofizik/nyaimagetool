using System;
using NyaFs.Filesystem.Universal;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;

namespace NyaFsMcuFs
{
    /// <summary>
    /// STfs (BACKPMAN v2.0 / Azure RTOS) filesystem plugin. Read-only: the format
    /// has no on-disk magic, detection is structural (sector tags, descriptor
    /// chains, absolute chunk addresses). Reference:
    /// https://github.com/Indemsys/Backup-controller_BACKPMAN-v2.0 .
    /// </summary>
    public sealed class StfsFilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "STfs (BACKPMAN v2.0 / Azure RTOS) filesystem plugin. Read-only: the format has no on-disk magic, " +
            "detection is structural (sector tags, descriptor chains, absolute chunk addresses). Reference: " +
            "https://github.com/Indemsys/Backup-controller_BACKPMAN-v2.0 .";

        public StfsFilesystemPlugin() : base("fs.stfs", "stfs", true, false, false)
        {
        }

        public override string DisplayName => "STfs (BACKPMAN / STM32H)";
        public override string[] Aliases => new[] { "stfs", "backpman", "backup-controller", "stm32-stfs" };

        public override bool DetectFilesystem(ImageData Image)
        {
            if ((Image == null) || (Image.Length < StfsImage.MinSectorSize))
                return false;
            if (Image.Length > StfsImage.MaxImageSize)
                return false;

            var Data = Image.Materialize();
            return (Data != null) && (StfsImage.TryParse(Data) != null);
        }

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Stfs = new StfsReader(Data);
            return new BaseFsReader(FsType.Unknown, Stfs, Stfs.TotalSize);
        }
    }
}
