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
            "AdvFS (Tru64 / Digital UNIX; read/write: ODS v3/v4 reader clones/sparse/frags, multi-volume striped concatenation; fresh ODS v3/v4 writer with inline data, sparse/frag tails, hardlinks and special nodes).";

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
                "Volume size in bytes or with K/M/G suffix (default: FsSize, otherwise automatic >= 16 MiB; 256..262144 pages)"),
            new FilesystemOption("version", FilesystemOptionType.Enum, "4",
                "On-disk ODS version: 4 (Tru64 5.x, default) or 3 (Digital UNIX 4.x)", new[] { "3", "4" }),
            new FilesystemOption("frag-tails", FilesystemOptionType.Bool, "true",
                "Store sub-page file/symlink tails up to 7 KiB in the fileset frag file (tag 1)"),
            new FilesystemOption("inline-data", FilesystemOptionType.Bool, "true",
                "Store files/symlinks up to 256 bytes inline in BMTR_FS_DATA records"),
            new FilesystemOption("sparse-files", FilesystemOptionType.Enum, "auto",
                "Sparse file policy: auto keeps source Hole/Unwritten ranges, true generates holes for zero pages when absent, false writes dense",
                new[] { "auto", "true", "false" })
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
            else if (String.Equals(Key, "version", StringComparison.OrdinalIgnoreCase))
            {
                string Text = (Value ?? "").Trim();
                if ((Text != "3") && (Text != "4"))
                {
                    Error = "AdvFS version must be 3 or 4";
                    return false;
                }
            }
            else if (String.Equals(Key, "frag-tails", StringComparison.OrdinalIgnoreCase))
            {
                string Text = (Value ?? "").Trim();
                if (!Boolean.TryParse(Text, out _))
                {
                    Error = "AdvFS frag-tails must be true or false";
                    return false;
                }
            }
            else if (String.Equals(Key, "inline-data", StringComparison.OrdinalIgnoreCase))
            {
                string Text = (Value ?? "").Trim();
                if (!Boolean.TryParse(Text, out _))
                {
                    Error = "AdvFS inline-data must be true or false";
                    return false;
                }
            }
            else if (String.Equals(Key, "sparse-files", StringComparison.OrdinalIgnoreCase))
            {
                string Text = (Value ?? "").Trim().ToLowerInvariant();
                if ((Text != "auto") && (Text != "true") && (Text != "false"))
                {
                    Error = "AdvFS sparse-files must be auto, true or false";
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
            string VersionText = (Fs?.GetFilesystemOption("advfs", "version", "4") ?? "4").Trim();
            int Version = (VersionText == "3") ? 3 : 4;
            string InlineText = (Fs?.GetFilesystemOption("advfs", "inline-data", "true") ?? "true").Trim();
            bool InlineData = !String.Equals(InlineText, "false", StringComparison.OrdinalIgnoreCase) &&
                              !String.Equals(InlineText, "0", StringComparison.OrdinalIgnoreCase);
            string FragText = (Fs?.GetFilesystemOption("advfs", "frag-tails", "true") ?? "true").Trim();
            bool FragTails = !String.Equals(FragText, "false", StringComparison.OrdinalIgnoreCase) &&
                             !String.Equals(FragText, "0", StringComparison.OrdinalIgnoreCase);
            var Sparse = NyaFs.Filesystem.Universal.FileRangeUtil.ParsePolicy(
                Fs?.GetFilesystemOption("advfs", "sparse-files", "auto"));
            return new AdvfsWriter
            {
                FilesetName = Name,
                VolumeSize = VolumeSize,
                OdsVersion = Version,
                FragTails = FragTails,
                InlineData = InlineData,
                SparseFiles = Sparse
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
