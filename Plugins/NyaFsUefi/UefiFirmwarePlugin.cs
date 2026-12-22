using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;

namespace NyaFsUefi
{
    /// <summary>UEFI PI Firmware Volume / FFS / sections filesystem plugin (read-only).</summary>
    public sealed class UefiFirmwarePlugin : FilesystemPlugin
    {
        public override string Description => "UEFI PI Firmware Volume / FFS / sections filesystem plugin (read-only).";

        public UefiFirmwarePlugin() : base("fs.uefi-fv", "uefi-fv", true, false, false)
        {
        }

        public override string DisplayName => "UEFI Firmware Volume / FFS";
        public override string[] Aliases => new[] { "uefi", "uefi-fv", "uefi-firmware", "fv", "ffs", "firmware-volume", "uefi-volume" };
        public override string[] Extensions => new[] { ".fd", ".fv", ".rom", ".cap" };
        public override int Priority => 110;

        public override bool DetectFilesystem(ImageData Image)
        {
            if ((Image == null) || (Image.Length < 0x40) || (Image.Length > UefiFirmwareImage.MaxFirmwareSize))
                return false;
            if (!Image.CanMaterialize)
                return false;

            // Cheap prefix check: _FVH appears at FV start + 0x28. Typical firmware
            // volumes start in the first 64 KiB (often at offset 0), so avoid
            // materializing large non-UEFI images.
            int PrefixLength = (int)Math.Min(Image.Length, 65536L);
            var Prefix = Image.ReadArray(0, PrefixLength);
            bool HasSignature = false;
            for (int I = 0; I + 4 <= Prefix.Length; I++)
            {
                if ((Prefix[I] == (byte)'_') && (Prefix[I + 1] == (byte)'F') &&
                    (Prefix[I + 2] == (byte)'V') && (Prefix[I + 3] == (byte)'H'))
                {
                    HasSignature = true;
                    break;
                }
            }
            if (!HasSignature)
                return false;

            try
            {
                return UefiFirmwareImage.TryParse(Image.Materialize()) != null;
            }
            catch
            {
                return false;
            }
        }

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new UefiFsReader(Data);
            if (!Reader.Correct)
                return null;
            return new BaseFsReader(FsType.Unknown, Reader, Reader.TotalSize);
        }
    }
}
