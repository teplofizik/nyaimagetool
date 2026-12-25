using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;
using System;

namespace NyaFsAncientFs
{
    /// <summary>Apple Pascal (UCSD p-System) filesystem plugin for .dsk/.do/.po images.</summary>
    public class PascalFilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "Apple Pascal (UCSD p-System) filesystem plugin (.dsk/.do/.po); read/write.";

        public PascalFilesystemPlugin() : base("fs.pascal", "pascal", true, true, false)
        {
        }

        public override string DisplayName => "Apple Pascal (UCSD p-System)";
        public override int Priority => 10;

        public override string[] Aliases => new[]
        {
            "apple-pascal", "ucsd", "ucsd-pascal", "p-system", "pascal-fs"
        };

        public override string[] Extensions => new[] { "dsk", "do", "po" };

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("volume", FilesystemOptionType.String, "PASCAL",
                "Volume name (1..7 printable ASCII characters, stored uppercase)"),
            new FilesystemOption("blocks", FilesystemOptionType.Integer, "280",
                "Total 512-byte blocks in the fresh volume (default: FsSize or 280)"),
            new FilesystemOption("order", FilesystemOptionType.Enum, "dos33",
                "Sector order: dos33 (.dsk/.do) or prodos (.po)",
                new[] { "dos33", "prodos" }),
            new FilesystemOption("type", FilesystemOptionType.Enum, "auto",
                "File type: auto (by extension) or explicit type",
                new[] { "auto", "bad", "code", "text", "info", "data", "graf", "foto", "securdir" })
        };

        private static string StripPrefix(string Name) =>
            (Name != null && Name.StartsWith("pascal.", StringComparison.OrdinalIgnoreCase))
                ? Name.Substring("pascal.".Length)
                : Name;

        public override bool TryApplyOption(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs,
            string Name, string Value, out string Error)
        {
            string Key = StripPrefix(Name);
            if (String.Equals(Key, "volume", StringComparison.OrdinalIgnoreCase))
            {
                string Text = (Value ?? "").Trim().ToUpperInvariant();
                if (!PascalFormat.IsValidName(Text, PascalFormat.MaxVolumeNameLength))
                {
                    Error = "Apple Pascal volume name must be 1..7 printable ASCII characters";
                    return false;
                }
                Value = Text;
            }
            else if (String.Equals(Key, "blocks", StringComparison.OrdinalIgnoreCase))
            {
                if (!Int32.TryParse(Value, out int Blocks) ||
                    (Blocks < PascalFormat.FirstDataBlock) || (Blocks > PascalFormat.MaxBlocks))
                {
                    Error = "Apple Pascal blocks must be an integer in 6..65535";
                    return false;
                }
            }
            return base.TryApplyOption(Fs, Key, Value, out Error);
        }

        public override bool DetectFilesystem(ImageData Image) =>
            PascalReader.IsPascal(Image.Materialize(), Image.SourceName);

        public override NyaFs.ImageFormat.Elements.Fs.Reader.Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new PascalReader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Reader.Reader GetFilesystemReader(ImageData Data)
        {
            var Reader = new PascalReader(Data.Materialize(), Data.SourceName);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Data.Length);
        }

        private static PascalWriter CreateWriter(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs)
        {
            string Volume = Fs?.GetFilesystemOption("pascal", "volume", "PASCAL") ?? "PASCAL";
            string Order = Fs?.GetFilesystemOption("pascal", "order", "dos33") ?? "dos33";
            bool ProDos = String.Equals(Order, "prodos", StringComparison.OrdinalIgnoreCase);
            string Type = Fs?.GetFilesystemOption("pascal", "type", "auto") ?? "auto";
            long Size = PascalWriter.ImageSize(Fs);
            return new PascalWriter(Size, Volume, ProDos, Type);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Writer.Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) => CreateWriter(Fs);

        public override bool CheckFilesystem(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) =>
            CreateWriter(Fs).CheckFilesystem(Fs);
    }
}
