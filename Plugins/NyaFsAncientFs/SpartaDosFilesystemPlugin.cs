using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;
using System;

namespace NyaFsAncientFs
{
    /// <summary>SpartaDOS / BW-DOS filesystem plugin for Atari 8-bit .atr images.</summary>
    public class SpartaDosFilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "SpartaDOS / BW-DOS (Atari 8-bit .atr, sector maps, bitmap, 23-byte directories); read/write.";

        public SpartaDosFilesystemPlugin() : base("fs.spartados", "spartados", true, true, false)
        {
        }

        public override string DisplayName => "SpartaDOS";
        public override string[] Aliases => new[] { "spartados", "sparta-dos", "bwdos", "bw-dos", "atari-spartados" };
        public override string[] Extensions => new[] { "atr" };

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("sector-size", FilesystemOptionType.Enum, "128",
                "SpartaDOS sector size in bytes", new[] { "128", "256", "512" }),
            new FilesystemOption("sectors", FilesystemOptionType.Integer, "720",
                "Total sector count (default: derived from FsSize or 720)"),
            new FilesystemOption("name", FilesystemOptionType.String, "SPARTA",
                "Volume name (up to 8 printable ASCII characters)"),
            new FilesystemOption("version", FilesystemOptionType.Enum, "20",
                "On-disk SpartaDOS version byte: 20 (SpartaDOS 2/3) or 21 (SpartaDOS X)",
                new[] { "20", "21" }),
            new FilesystemOption("sparse-files", FilesystemOptionType.Enum, "auto",
                "Sparse files policy: auto keeps source Hole/Unwritten ranges, true generates holes for zero sectors when absent, false writes dense",
                new[] { "auto", "true", "false" })
        };

        private static string StripPrefix(string Name) =>
            (Name != null && Name.StartsWith("spartados.", StringComparison.OrdinalIgnoreCase))
                ? Name.Substring("spartados.".Length)
                : Name;

        public override bool TryApplyOption(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs, string Name, string Value, out string Error)
        {
            string Key = StripPrefix(Name);
            if (String.Equals(Key, "name", StringComparison.OrdinalIgnoreCase))
            {
                string Text = Value ?? "";
                if ((Text.Length > 8) || (Text.Length == 0))
                {
                    Error = "SpartaDOS volume name must be 1..8 printable characters";
                    return false;
                }
                foreach (char C in Text)
                    if ((C < 0x20) || (C > 0x7E))
                    {
                        Error = "SpartaDOS volume name must be printable ASCII";
                        return false;
                    }
            }
            return base.TryApplyOption(Fs, Key, Value, out Error);
        }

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

        private static SpartaDosWriter CreateWriter(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs)
        {
            int SectorSize = 128;
            string SizeText = Fs?.GetFilesystemOption("spartados", "sector-size", "128") ?? "128";
            Int32.TryParse(SizeText, out SectorSize);
            if ((SectorSize != 128) && (SectorSize != 256) && (SectorSize != 512))
                SectorSize = 128;

            string SectorsText = Fs?.GetFilesystemOption("spartados", "sectors", null);
            int Sectors;
            if (!String.IsNullOrEmpty(SectorsText) && Int32.TryParse(SectorsText, out Sectors) &&
                (Sectors >= 16) && (Sectors <= 65535))
            {
                // explicit option
            }
            else if ((Fs != null) && (Fs.FsSize > 0))
            {
                Sectors = (int)(Fs.FsSize / SectorSize);
                if ((Sectors < 16) || (Sectors > 65535))
                    Sectors = 720;
            }
            else
            {
                Sectors = 720;
            }

            string VersionText = Fs?.GetFilesystemOption("spartados", "version", "20") ?? "20";
            byte Version = (VersionText == "21") ? (byte)0x21 : (byte)0x20;
            if (SectorSize == 512)
                Version = 0x21;

            var Writer = new SpartaDosWriter
            {
                SectorSize = SectorSize,
                TotalSectors = Sectors,
                Version = Version,
                VolumeName = Fs?.GetFilesystemOption("spartados", "name", "SPARTA") ?? "SPARTA",
                SparseFiles = NyaFs.Filesystem.Universal.FileRangeUtil.ParsePolicy(
                    Fs?.GetFilesystemOption("spartados", "sparse-files", "auto"))
            };
            return Writer;
        }

        public override NyaFs.ImageFormat.Elements.Fs.Writer.Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) => CreateWriter(Fs);

        public override bool CheckFilesystem(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) =>
            CreateWriter(Fs).CheckFilesystem(Fs);
    }
}
