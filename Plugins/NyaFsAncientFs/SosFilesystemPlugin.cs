using NyaFs.Filesystem.Universal;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;
using System;

namespace NyaFsAncientFs
{
    /// <summary>Apple SOS (Apple III) filesystem plugin for .dsk/.do/.po images.</summary>
    public class SosFilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "Apple SOS (Apple III, ProDOS-compatible hierarchical filesystem) plugin (.dsk/.do/.po); read/write.";

        public SosFilesystemPlugin() : base("fs.sos", "sos", true, true, false)
        {
        }

        public override string DisplayName => "Apple SOS (Apple III)";
        public override int Priority => 10;

        public override string[] Aliases => new[]
        {
            "apple-sos", "apple3", "apple-iii", "sos-fs"
        };

        public override string[] Extensions => new[] { "dsk", "do", "po", "sos" };

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("name", FilesystemOptionType.String, "SOSVOL",
                "Volume name (1..15 letters, digits, dots; starts with a letter)"),
            new FilesystemOption("blocks", FilesystemOptionType.Integer, "280",
                "Total 512-byte blocks in the fresh volume (default: FsSize or 280)"),
            new FilesystemOption("order", FilesystemOptionType.Enum, "dos33",
                "Sector order: dos33 (.dsk/.do) or prodos (.po)",
                new[] { "dos33", "prodos" }),
            new FilesystemOption("entries-per-block", FilesystemOptionType.Enum, "13",
                "Directory entries per block: 13 (SOS 1.2+/ProDOS) or 12 (SOS 1.0 layout)",
                new[] { "12", "13" }),
            new FilesystemOption("type", FilesystemOptionType.Enum, "auto",
                "File type: auto (by extension) or an explicit SOS/ProDOS type",
                new[]
                {
                    "auto", "typeless", "text", "ptext", "code", "pdata", "binary",
                    "font", "screen", "basic", "basic-data", "word", "system",
                    "rps-data", "rps-index"
                }),
            new FilesystemOption("sparse-files", FilesystemOptionType.Enum, "auto",
                "Sparse files: auto keeps Hole/Unwritten ranges, true generates holes for zero blocks, false writes dense data",
                new[] { "auto", "true", "false" })
        };

        private static string StripPrefix(string Name) =>
            (Name != null && Name.StartsWith("sos.", StringComparison.OrdinalIgnoreCase))
                ? Name.Substring("sos.".Length)
                : Name;

        public override bool TryApplyOption(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs,
            string Name, string Value, out string Error)
        {
            string Key = StripPrefix(Name);
            if (String.Equals(Key, "name", StringComparison.OrdinalIgnoreCase))
            {
                string Text = SosFormat.NormalizeName(Value);
                if (Text == null)
                {
                    Error = "SOS volume name must be 1..15 of A-Z, 0-9, '.' and start with a letter";
                    return false;
                }
                Value = Text;
            }
            else if (String.Equals(Key, "blocks", StringComparison.OrdinalIgnoreCase))
            {
                if (!Int32.TryParse(Value, out int Blocks) ||
                    (Blocks < 8) || (Blocks > SosFormat.MaxBlocks))
                {
                    Error = "SOS blocks must be an integer in 8..65535";
                    return false;
                }
            }
            return base.TryApplyOption(Fs, Key, Value, out Error);
        }

        public override bool DetectFilesystem(ImageData Image) =>
            SosReader.IsSos(Image.Materialize(), Image.SourceName);

        public override NyaFs.ImageFormat.Elements.Fs.Reader.Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new SosReader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Reader.Reader GetFilesystemReader(ImageData Data)
        {
            var Reader = new SosReader(Data.Materialize(), Data.SourceName);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Data.Length);
        }

        private static SosWriter CreateWriter(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs)
        {
            string Name = Fs?.GetFilesystemOption("sos", "name", "SOSVOL") ?? "SOSVOL";
            string Order = Fs?.GetFilesystemOption("sos", "order", "dos33") ?? "dos33";
            bool ProDos = String.Equals(Order, "prodos", StringComparison.OrdinalIgnoreCase);
            int Epb = 13;
            Int32.TryParse(Fs?.GetFilesystemOption("sos", "entries-per-block", "13"), out Epb);
            if ((Epb != 12) && (Epb != 13))
                Epb = 13;
            string Type = Fs?.GetFilesystemOption("sos", "type", "auto") ?? "auto";
            SparsePolicy Sparse = FileRangeUtil.ParsePolicy(
                Fs?.GetFilesystemOption("sos", "sparse-files", "auto"));
            long Size = SosWriter.ImageSize(Fs);
            return new SosWriter(Size, Name, ProDos, Type, Epb, Sparse);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Writer.Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) => CreateWriter(Fs);

        public override bool CheckFilesystem(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) =>
            CreateWriter(Fs).CheckFilesystem(Fs);
    }
}
