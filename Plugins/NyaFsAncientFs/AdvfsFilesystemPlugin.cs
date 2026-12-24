using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Elements.Fs.Writer;
using NyaFs.ImageFormat.Plugins.Base;
using System;

namespace NyaFsAncientFs
{
    /// <summary>AdvFS (Tru64 / Digital UNIX) filesystem plugin.</summary>
    public class AdvfsFilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "AdvFS (Tru64 / Digital UNIX; read/write: ODS v4 fresh single-volume images; reader supports ODS v3/v4, clones, sparse holes, frags, inline symlinks).";

        public AdvfsFilesystemPlugin() : base("fs.advfs", "advfs", true, true, false)
        {
        }

        public override string DisplayName => "AdvFS";
        public override string[] Aliases => new[] { "advfs", "tru64", "tru64-advfs", "digital-unix-advfs", "osf-advfs" };
        public override string[] Extensions => new[] { "vdisk", "advfs" };

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("name", FilesystemOptionType.String, "default",
                "Fileset name (1..31 printable ASCII characters)"),
            new FilesystemOption("size", FilesystemOptionType.String, "auto",
                "Volume size in bytes or with K/M/G suffix (default: FsSize, otherwise automatic >= 16 MiB; 256..262144 pages)")
        };

        private static string StripPrefix(string Name) =>
            (Name != null && Name.StartsWith("advfs.", StringComparison.OrdinalIgnoreCase))
                ? Name.Substring("advfs.".Length)
                : Name;

        public override bool TryApplyOption(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs,
            string Name, string Value, out string Error)
        {
            string Key = StripPrefix(Name);
            if (String.Equals(Key, "name", StringComparison.OrdinalIgnoreCase))
            {
                string Text = Value ?? "";
                if ((Text.Length < 1) || (Text.Length > 31))
                {
                    Error = "AdvFS fileset name must be 1..31 characters";
                    return false;
                }
                foreach (char C in Text)
                    if ((C < 0x20) || (C > 0x7E) || (C == '/'))
                    {
                        Error = "AdvFS fileset name must be printable ASCII without '/'";
                        return false;
                    }
            }
            else if (String.Equals(Key, "size", StringComparison.OrdinalIgnoreCase))
            {
                string Text = (Value ?? "").Trim();
                if (!String.Equals(Text, "auto", StringComparison.OrdinalIgnoreCase) &&
                    !AdvfsWriter.TryParseSize(Text, out long Bytes))
                {
                    Error = "Invalid AdvFS size (use bytes or K/M/G suffix, or 'auto')";
                    return false;
                }
                if (!String.Equals(Text, "auto", StringComparison.OrdinalIgnoreCase) &&
                    (AdvfsWriter.TryParseSize(Text, out long SizeBytes) && ((SizeBytes % AdvfsWriter.PageSize) != 0)))
                {
                    Error = "AdvFS size must be a multiple of 8192 bytes";
                    return false;
                }
            }
            return base.TryApplyOption(Fs, Key, Value, out Error);
        }

        public override bool DetectFilesystem(ImageData Image) =>
            AdvfsReader.IsAdvfs(Image.Materialize());

        public override NyaFs.ImageFormat.Elements.Fs.Reader.Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new AdvfsReader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Reader.Reader GetFilesystemReader(ImageData Data)
        {
            byte[] Raw = Data.Materialize();
            var Reader = new AdvfsReader(Raw, Data.SourceName);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }

        private static AdvfsWriter CreateWriter(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs)
        {
            string Name = Fs?.GetFilesystemOption("advfs", "name", "default") ?? "default";
            string SizeText = Fs?.GetFilesystemOption("advfs", "size", null);
            long VolumeSize = 0;
            if (!String.IsNullOrEmpty(SizeText) &&
                !String.Equals(SizeText.Trim(), "auto", StringComparison.OrdinalIgnoreCase))
            {
                if (!AdvfsWriter.TryParseSize(SizeText, out VolumeSize))
                    throw new InvalidOperationException("Invalid AdvFS size '" + SizeText + "'");
            }
            else if ((Fs != null) && (Fs.FsSize > 0))
            {
                VolumeSize = Fs.FsSize;
            }
            return new AdvfsWriter
            {
                FilesetName = Name,
                VolumeSize = VolumeSize
            };
        }

        public override Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) => CreateWriter(Fs);

        public override bool CheckFilesystem(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs)
        {
            try
            {
                return CreateWriter(Fs).CheckFilesystem(Fs);
            }
            catch
            {
                return false;
            }
        }
    }
}
