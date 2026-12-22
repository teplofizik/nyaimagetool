using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Amstrad CPC AMSDOS / CP/M 2.2 filesystem plugin. Reads CPCEMU
    /// standard/Extended DSK containers and raw CPC sector images; writes a
    /// fresh Extended DSK image (DATA or SYSTEM layout).
    /// </summary>
    public class AmsdosFilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "Amstrad CPC AMSDOS / CP/M 2.2 filesystem plugin (read/write): CPCEMU standard and Extended DSK containers, raw CPC sector images, DATA (180 blocks) and SYSTEM (2 reserved tracks, 171 blocks) layouts, 8.3 names, 128-byte AMSDOS headers, interleaved sector IDs.";

        public AmsdosFilesystemPlugin() : base("fs.amsdos", "amsdos", true, true, false)
        {
        }

        public override string DisplayName => "Amstrad CPC AMSDOS";

        public override string[] Aliases => new[]
        {
            "amsdos", "cpc", "cpc-amsdos", "amsdos-dsk", "cpc-dsk"
        };

        public override string[] Extensions => new[] { "dsk", "edsk" };

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("format", FilesystemOptionType.Enum, "data",
                "New image format: data (180 blocks, 0 reserved tracks) or system (CP/M, 2 reserved tracks, 171 blocks)",
                new[] { "data", "system" })
        };

        public override bool DetectFilesystem(ImageData Image) =>
            AmsdosReader.IsAmsdos(Image.Materialize(), Image.SourceName);

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new AmsdosReader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown,
                Reader, Reader.VolumeBytes);
        }

        public override Reader GetFilesystemReader(ImageData Data)
        {
            var Reader = new AmsdosReader(Data.Materialize(), Data.SourceName);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown,
                Reader, Reader.VolumeBytes);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Writer.Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) => new AmsdosWriter();

        public override bool CheckFilesystem(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) =>
            new AmsdosWriter().CheckFilesystem(Fs);
    }
}
