using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsUboot
{
    /// <summary>
    /// ARM Trusted Firmware FIP container (also used by CVITEK CV1835). Read-only:
    /// components are exposed by their documented UUID (bl2/bl31/bl32/bl33/...), so
    /// nested FIT/U-Boot/LZMA/DTB detection runs on each entry.
    /// </summary>
    public class FipImagePlugin : CompositeImagePlugin
    {
        public override string Description =>
            "ARM Trusted Firmware FIP container (also used by CVITEK CV1835). Read-only: components are exposed by " +
            "their documented UUID (bl2/bl31/bl32/bl33/...), so nested FIT/U-Boot/LZMA/DTB detection runs on each " +
            "entry.";

        public FipImagePlugin() : base("image.fip", "fip") { }

        public override string DisplayName => "ARM Trusted Firmware FIP";

        public override string[] Aliases => new[] { "tf-a-fip", "tfa-fip" };

        public override bool SupportWrite => false;

        public override bool PreserveUnknownChildren => true;

        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;

        public override bool DetectImage(ImageData Image) => FipImage.TryParse(Image, out _);

        public override ContainedImage[] GetImages(ImageData Image)
        {
            if (!FipImage.TryParse(Image, out var Fip))
                return new ContainedImage[0];

            var Result = new List<ContainedImage>();
            var Used = new HashSet<string>(StringComparer.Ordinal);

            foreach (var Entry in Fip.Entries)
            {
                var Name = Entry.Name;
                var Suffix = 1;
                while (!Used.Add(Name))
                    Name = Entry.Name + "#" + (++Suffix);

                Result.Add(new ContainedImage(
                    Name,
                    ImageKind.Unknown,
                    null,
                    Entry.Offset,
                    Entry.Size,
                    Entry.Data,
                    CompressionType.IH_COMP_NONE,
                    new ImageInfo { Name = Name },
                    Entry.Description));
            }

            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            if (!FipImage.TryParse(Image, out var Fip))
                yield break;

            yield return new KeyValuePair<string, string>("entries", Fip.Entries.Count.ToString());
            yield return new KeyValuePair<string, string>("serial", $"0x{Fip.SerialNumber:x8}");
            if (Fip.HeaderFlags != 0)
                yield return new KeyValuePair<string, string>("header-flags", $"0x{Fip.HeaderFlags:x}");
        }

        public override string ReadDescription(ImageData Image) =>
            FipImage.TryParse(Image, out var Fip)
                ? $"ARM Trusted Firmware FIP ({Fip.Entries.Count} images, serial 0x{Fip.SerialNumber:x8})"
                : null;
    }
}
