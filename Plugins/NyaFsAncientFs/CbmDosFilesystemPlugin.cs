using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;

namespace NyaFsAncientFs
{
    /// <summary>Read-only Commodore DOS (.d64/.d71/.d81) filesystem plugin.</summary>
    public class CbmDosFilesystemPlugin : FilesystemPlugin
    {
        public CbmDosFilesystemPlugin() : base("fs.cbm", "cbm", true, false, false)
        {
        }

        public override string DisplayName => "Commodore DOS (1541/1571/1581)";

        public override string[] Aliases => new[] { "d64", "d71", "d81", "c64", "1541", "1571", "1581", "commodore" };

        public override string[] Extensions => new[] { "d64", "d71", "d81" };

        public override bool DetectFilesystem(ImageData Image) =>
            CbmDosReader.IsCbmDos(Image.Materialize(), Image.SourceName);

        public override NyaFs.ImageFormat.Elements.Fs.Reader.Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new CbmDosReader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Reader.Reader GetFilesystemReader(ImageData Data)
        {
            var Reader = new CbmDosReader(Data.Materialize(), Data.SourceName);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Data.Length);
        }
    }
}
