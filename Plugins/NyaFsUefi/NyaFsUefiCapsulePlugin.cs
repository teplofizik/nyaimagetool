using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsUefi
{
    /// <summary>UEFI capsule container (image.uefi-capsule, read-only).</summary>
    public sealed class NyaFsUefiCapsulePlugin : CompositeImagePlugin
    {
        public override string Description => "UEFI capsule container (image.uefi-capsule, read-only).";

        public NyaFsUefiCapsulePlugin() : base("image.uefi-capsule", "uefi-capsule")
        {
        }

        public override string DisplayName => "UEFI capsule";
        public override string[] Aliases => new[] { "uefi-capsule", "efi-capsule", "capsule", "cap" };
        public override string[] Extensions => new[] { ".cap", ".scap" };
        public override DetectionCapabilities DetectCapabilities =>
            DetectionCapabilities.Magic | DetectionCapabilities.Extension | DetectionCapabilities.ExplicitFormat;
        public override int Priority => 105;
        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private static UefiCapsuleImage Parse(ImageData Image)
        {
            if ((Image == null) || !Image.CanMaterialize || (Image.Length > UefiCapsuleImage.MaxParseSize))
                return null;
            try
            {
                return UefiCapsuleImage.TryParse(Image.Materialize());
            }
            catch
            {
                return null;
            }
        }

        public override bool DetectImage(ImageData Image)
        {
            if ((Image == null) || (Image.Length < UefiCapsuleImage.MinHeaderSize) ||
                (Image.Length > UefiCapsuleImage.MaxParseSize))
                return false;
            try
            {
                var Prefix = Image.ReadArray(0, (int)Math.Min(Image.Length, 0x40));
                return UefiCapsuleImage.LooksLike(Prefix, Image.Length);
            }
            catch
            {
                return false;
            }
        }

        public override ContainedImage[] GetImages(ImageData Image)
        {
            var Capsule = Parse(Image);
            if (Capsule == null)
                return Array.Empty<ContainedImage>();
            var Result = new List<ContainedImage>();
            var Used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int Index = 0;
            foreach (var Child in Capsule.Children)
            {
                string Name = Child.Name;
                if ((Name == null) || (Name.Length == 0))
                    Name = "payload";
                string Unique = Name;
                int Suffix = 2;
                while (!Used.Add(Unique))
                    Unique = Name + "_" + (Suffix++);
                Result.Add(new ContainedImage(Unique, ImageKind.Unknown, null,
                    Child.Offset, Child.Length, null, CompressionType.IH_COMP_NONE,
                    null, Child.Description, null, false, (Index == 0),
                    Image.Window(Child.Offset, Child.Length, "")));
                Index++;
            }
            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Capsule = Parse(Image);
            if (Capsule == null)
                yield break;
            yield return new KeyValuePair<string, string>("capsule-guid", Capsule.CapsuleGuid);
            yield return new KeyValuePair<string, string>("type", Capsule.Kind);
            yield return new KeyValuePair<string, string>("header-size", Capsule.HeaderSize.ToString());
            yield return new KeyValuePair<string, string>("flags", $"0x{Capsule.Flags:x8}");
            yield return new KeyValuePair<string, string>("image-size", Capsule.ImageSize.ToString());
            if (Capsule.Kind == "fmp")
            {
                yield return new KeyValuePair<string, string>("fmp-version", Capsule.FmpVersion.ToString());
                yield return new KeyValuePair<string, string>("embedded-drivers", Capsule.EmbeddedDriverCount.ToString());
                yield return new KeyValuePair<string, string>("payload-items", Capsule.PayloadItemCount.ToString());
                int Index = 0;
                foreach (var Child in Capsule.Children)
                {
                    string Text = Child.IsDriver
                        ? $"embedded driver, {Child.Length} bytes"
                        : $"guid={Child.TypeGuid}, index={Child.ImageIndex}, size={Child.Length}, " +
                          $"support=0x{Child.CapsuleSupport:x}, auth={(Child.Authenticated ? "yes" : "no")}, " +
                          $"fmp-payload={(Child.HasPayloadHeader ? "yes" : "no")}, " +
                          $"fw=0x{Child.FwVersion:x8}, lowest=0x{Child.LowestSupportedVersion:x8}, " +
                          $"vendor-code={Child.VendorCodeSize}";
                    yield return new KeyValuePair<string, string>($"item{Index}", Text);
                    Index++;
                }
            }
            else if (Capsule.Kind == "ux")
            {
                yield return new KeyValuePair<string, string>("display-version", Capsule.DisplayVersion.ToString());
                yield return new KeyValuePair<string, string>("display-image-type", Capsule.DisplayImageType.ToString());
                yield return new KeyValuePair<string, string>("display-mode", Capsule.DisplayMode.ToString());
                yield return new KeyValuePair<string, string>("display-offset-x", Capsule.DisplayOffsetX.ToString());
                yield return new KeyValuePair<string, string>("display-offset-y", Capsule.DisplayOffsetY.ToString());
            }
        }

        public override string ReadDescription(ImageData Image)
        {
            var Capsule = Parse(Image);
            if (Capsule == null)
                return null;
            if (Capsule.Kind == "fmp")
                return $"UEFI FMP capsule ({Capsule.EmbeddedDriverCount} drivers, " +
                    $"{Capsule.PayloadItemCount} payload items, {Capsule.ImageSize} bytes)";
            if (Capsule.Kind == "ux")
                return $"UEFI Windows UX capsule (display mode {Capsule.DisplayMode}, " +
                    $"{Capsule.ImageSize} bytes)";
            return $"UEFI generic capsule {Capsule.CapsuleGuid} ({Capsule.ImageSize} bytes)";
        }
    }
}
