using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;
using System;

namespace NyaFsAncientFs
{
    /// <summary>TRS-80 TRSDOS/LS-DOS image inside a DMK container.</summary>
    public class TrsDosFilesystemPlugin : FilesystemPlugin
    {
        public override string Description => "TRS-80 TRSDOS/LS-DOS image inside a DMK container.";

        public TrsDosFilesystemPlugin() : base("fs.trsdos", "trsdos", true, true, false)
        {
        }

        // Prefer TRSDOS over the generic DMK/CP/M detector: a TRSDOS 1.3
        // image can also look like a CP/M directory to the heuristic.
        public override int Priority => 10;

        public override string DisplayName => "TRS-80 TRSDOS/LS-DOS (DMK)";

        public override string[] Aliases => new[] { "ldos", "lsdos", "trs80-trsdos" };

        public override string[] Extensions => new[] { "dmk" };

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("layout", FilesystemOptionType.Enum, "lsdos",
                "Disk layout: LS-DOS 6, TRSDOS 1.3, NEWDOS/80, DOSPLUS 3.5, MultiDOS 1.6/2.10",
                new[] { "lsdos", "1.3", "newdos80", "dosplus", "multidos", "multidos210" }),
            new FilesystemOption("name", FilesystemOptionType.String, "NYAIMAGE",
                "Disk name (up to 8 letters and digits)"),
            new FilesystemOption("date", FilesystemOptionType.String, "01/01/80",
                "Disk date (MM/DD/YY)")
        };

        public override bool DetectFilesystem(ImageData Image) =>
            Newdos80Reader.TryDetect(Image.Raw, Image.SourceName) ||
            TrsDosReader.TryDetect(Image.Raw, Image.SourceName);

        public override NyaFs.ImageFormat.Elements.Fs.Reader.Reader GetFilesystemReader(byte[] Data) =>
            CreateReader(Data, null);

        public override NyaFs.ImageFormat.Elements.Fs.Reader.Reader GetFilesystemReader(ImageData Data) =>
            CreateReader(Data.Materialize(), Data.SourceName);

        private static NyaFs.ImageFormat.Elements.Fs.Reader.Reader CreateReader(
            byte[] Data, string SourceName)
        {
            if (Newdos80Reader.TryRead(Data, out var Newdos))
                return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Newdos, Newdos.VolumeBytes);

            if (Newdos80Reader.TryReadHardDisk(Data, SourceName, out var HardDisk))
                return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, HardDisk, HardDisk.VolumeBytes);

            var Reader = new TrsDosReader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Writer.Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs)
        {
            string Layout = Fs.GetFilesystemOption("trsdos", "layout", "lsdos") ?? "lsdos";
            if (String.Equals(Layout, "1.3", StringComparison.OrdinalIgnoreCase))
                return new TrsDos13Writer();
            if (String.Equals(Layout, "newdos80", StringComparison.OrdinalIgnoreCase))
                return new Newdos80Writer();
            if (String.Equals(Layout, "dosplus", StringComparison.OrdinalIgnoreCase))
                return new DosplusWriter();
            if (String.Equals(Layout, "multidos", StringComparison.OrdinalIgnoreCase))
                return new MultidosWriter();
            if (String.Equals(Layout, "multidos210", StringComparison.OrdinalIgnoreCase))
                return new Multidos210Writer();
            if (String.Equals(Layout, "lsdos", StringComparison.OrdinalIgnoreCase))
                return new TrsDosWriter();
            throw new InvalidOperationException("Unknown TRSDOS layout '" + Layout + "'");
        }
    }
}
