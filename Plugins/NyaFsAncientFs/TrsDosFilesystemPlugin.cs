using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;

namespace NyaFsAncientFs
{
    /// <summary>TRS-80 TRSDOS 2.3/LS-DOS 6 image inside a DMK container.</summary>
    public class TrsDosFilesystemPlugin : FilesystemPlugin
    {
        public TrsDosFilesystemPlugin() : base("fs.trsdos", "trsdos", true, true, false)
        {
        }

        public override string DisplayName => "TRS-80 TRSDOS/LS-DOS (DMK)";

        public override string[] Aliases => new[] { "ldos", "lsdos", "trs80-trsdos" };

        public override string[] Extensions => new[] { "dmk" };

        public override bool DetectFilesystem(ImageData Image) =>
            TrsDosReader.TryDetect(Image.Raw, Image.SourceName);

        public override NyaFs.ImageFormat.Elements.Fs.Reader.Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new TrsDosReader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Writer.Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) => new TrsDosWriter();
    }
}
