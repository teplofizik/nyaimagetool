using NyaFs.Filesystem.Universal;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;

namespace NyaFsUefi
{
    /// <summary>
    /// UEFI NVRAM variable store (NVAR) filesystem plugin (read-only).
    /// Detects raw variable stores starting with an "NVAR" record; exposes
    /// variables as /&lt;vendor-guid&gt;/&lt;name&gt; files.
    /// </summary>
    public sealed class UefiNvarPlugin : FilesystemPlugin
    {
        public override string Description =>
            "UEFI NVRAM variable store (NVAR) read-only filesystem plugin: " +
            "parses sequential NVAR records (TotalSize, Attributes, GUID, " +
            "UTF-16/ASCII names, data) into /GUID/name files with trailing free space.";

        public UefiNvarPlugin() : base("fs.uefi-nvram", "uefi-nvram", true, false, false)
        {
        }

        public override string DisplayName => "UEFI NVRAM Variables";
        public override string[] Aliases => new[]
        {
            "uefi-nvram", "uefi-nvar", "nvar", "nvram", "vars", "uefi-vars",
            "variable-store", "uefi-variable-store"
        };
        public override string[] Extensions => new[] { "nvar", "nvram", "vars", "fd" };
        public override int Priority => 115;

        public override bool DetectFilesystem(ImageData Image)
        {
            if ((Image == null) || (Image.Length < UefiNvarImage.HeaderSize) ||
                (Image.Length > UefiNvarImage.MaxSize))
                return false;
            if (!Image.CanMaterialize)
                return false;
            try
            {
                var Prefix = Image.ReadArray(0, 4);
                if ((Prefix.Length < 4) || (Prefix[0] != (byte)'N') ||
                    (Prefix[1] != (byte)'V') || (Prefix[2] != (byte)'A') ||
                    (Prefix[3] != (byte)'R'))
                    return false;
                var Parsed = UefiNvarImage.TryParse(Image.Materialize());
                return (Parsed != null) && Parsed.Complete &&
                       (Parsed.Variables.Length > 0);
            }
            catch
            {
                return false;
            }
        }

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new UefiNvarReader(Data);
            if (!Reader.Correct)
                return null;
            return new BaseFsReader(FsType.Unknown, Reader, Reader.TotalSize);
        }
    }
}
