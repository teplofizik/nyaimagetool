using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;

namespace NyaFsAncientFs
{
    /// <summary>Commodore DOS (.d64/.d71/.d81) filesystem plugin.</summary>
    public class CbmDosFilesystemPlugin : FilesystemPlugin
    {
        public override string Description => "Commodore DOS (.d64/.d71/.d81) filesystem plugin.";

        public CbmDosFilesystemPlugin() : base("fs.cbm", "cbm", true, true, false)
        {
        }

        public override string DisplayName => "Commodore DOS (1541/1571/1581)";

        public override string[] Aliases => new[] { "d64", "d71", "d81", "c64", "1541", "1571", "1581", "commodore" };

        public override string[] Extensions => new[] { "d64", "d71", "d81" };

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("geometry", FilesystemOptionType.Enum, "d64",
                "Image geometry for new images: d64 (1541), d71 (1571) or d81 (1581)",
                new[] { "d64", "d71", "d81" }),
            new FilesystemOption("name", FilesystemOptionType.String, "NYAFS",
                "Disk name (up to 16 PETSCII characters)"),
            new FilesystemOption("id", FilesystemOptionType.String, "00",
                "Two-character disk id"),
            new FilesystemOption("filetype", FilesystemOptionType.Enum, "PRG",
                "CBM file type for written files",
                new[] { "PRG", "SEQ", "USR", "REL" })
        };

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

        public override NyaFs.ImageFormat.Elements.Fs.Writer.Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) => new CbmDosWriter();
    }
}
