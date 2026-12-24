using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;

namespace NyaFsAncientFs
{
    /// <summary>Read-only SpartaDOS / BW-DOS filesystem plugin for Atari 8-bit .atr images.</summary>
    public class SpartaDosFilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "Read-only SpartaDOS / BW-DOS (Atari 8-bit .atr, sector maps, bitmap, 23-byte directories).";

        public SpartaDosFilesystemPlugin() : base("fs.spartados", "spartados", true, false, false)
        {
        }

        public override string DisplayName => "SpartaDOS";
        public override string[] Aliases => new[] { "spartados", "sparta-dos", "bwdos", "bw-dos", "atari-spartados" };
        public override string[] Extensions => new[] { "atr" };

        public override bool DetectFilesystem(ImageData Image) =>
            SpartaDosReader.IsSpartaDos(Image.Materialize(), Image.SourceName);

        public override NyaFs.ImageFormat.Elements.Fs.Reader.Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new SpartaDosReader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Reader.Reader GetFilesystemReader(ImageData Data)
        {
            byte[] Raw = Data.Materialize();
            var Reader = new SpartaDosReader(Raw, Data.SourceName);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }
    }
}
