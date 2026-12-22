using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using System;
using System.Collections.Generic;

namespace NyaFsDLink
{
    /// <summary>
    /// D-Link router firmware (WRGG/HDR0/CR6B/uImage variants).
    /// Read-only: vendor images are signed/encrypted.
    /// </summary>
    public class NyaFsDLinkPlugin : CompositeImagePlugin
    {
        public override string Description => "D-Link router firmware (WRGG/HDR0/CR6B/uImage variants). Read-only: vendor images are signed/encrypted.";

        public NyaFsDLinkPlugin() : base("image.dlink", "dlink")
        {
        }

        public override string DisplayName => "D-Link router firmware";
        public override string[] Aliases => new[] { "dir", "d-link" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 100;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private long CacheOffset;
        private long CacheLength;
        private DLinkFirmware CacheFirmware;

        private DLinkFirmware Parse(ImageData Image)
        {
            if ((Image == null) || (Image.Raw == null))
                return null;

            lock (CacheLock)
            {
                if (ReferenceEquals(CacheRaw, Image.Raw) &&
                    (CacheOffset == Image.Offset) && (CacheLength == Image.Length))
                    return CacheFirmware;

                var Parsed = DLinkFirmware.TryParse(Image.ReadArray(0, Image.Length));

                CacheRaw = Image.Raw;
                CacheOffset = Image.Offset;
                CacheLength = Image.Length;
                CacheFirmware = Parsed;

                return Parsed;
            }
        }

        public override bool DetectImage(ImageData Image) => Parse(Image) != null;

        public override ContainedImage[] GetImages(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return Array.Empty<ContainedImage>();

            var Result = new List<ContainedImage>();

            if (Firmware.HasRootFs && (Firmware.RootFsOffset > 0))
            {
                // WRGG/WRGN prefixes start with the same magic and carry no nested
                // image, so only the SquashFS child is exposed there.
                if (Firmware.Variant == DLinkVariant.UImage)
                    Add(Result, Firmware.Raw, "kernel", 0, Firmware.RootFsOffset);
                else if (Firmware.Variant == DLinkVariant.Cr6b)
                    Add(Result, Firmware.Raw, "header", 0, Firmware.RootFsOffset);
                else if (Firmware.Variant == DLinkVariant.Honeybee)
                    Add(Result, Firmware.Raw, "kernel", Firmware.HeaderSize, Firmware.RootFsOffset - Firmware.HeaderSize);

                Add(Result, Firmware.Raw, "rootfs", Firmware.RootFsOffset, Firmware.RootFsSize);
                return Result.ToArray();
            }

            if ((Firmware.HeaderSize > 0) && (Firmware.HeaderSize < Firmware.Raw.Length))
                Add(Result, Firmware.Raw, "header", 0, Firmware.HeaderSize);

            if ((Firmware.PayloadOffset > 0) && (Firmware.PayloadSize > 0))
                Add(Result, Firmware.Raw, "payload", Firmware.PayloadOffset, Firmware.PayloadSize);

            return Result.ToArray();
        }

        private static void Add(List<ContainedImage> Result, byte[] Raw, string Name, int Offset, int Size)
        {
            if ((Offset < 0) || (Size <= 0) || ((long)Offset + Size > Raw.Length))
                return;

            var Data = new byte[Size];
            Buffer.BlockCopy(Raw, Offset, Data, 0, Size);
            Result.Add(new ContainedImage(Name, ImageKind.Unknown, null, Offset, Size, Data));
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("variant", VariantName(Firmware.Variant));
            if (!String.IsNullOrEmpty(Firmware.UImageName))
                yield return new KeyValuePair<string, string>(
                    Firmware.Variant == DLinkVariant.Honeybee ? "product" : "uimage",
                    Firmware.UImageName);
            if (!String.IsNullOrEmpty(Firmware.WrggSignature))
                yield return new KeyValuePair<string, string>("wrgg", Firmware.WrggSignature);
            if (!String.IsNullOrEmpty(Firmware.WrgnSignature))
                yield return new KeyValuePair<string, string>("wrgn", Firmware.WrgnSignature);
            if (Firmware.HdrLength > 0)
                yield return new KeyValuePair<string, string>("hdr-length", $"0x{Firmware.HdrLength:x}");

            if (Firmware.HasRootFs)
            {
                yield return new KeyValuePair<string, string>("rootfs",
                    $"0x{Firmware.RootFsOffset:x}+0x{Firmware.RootFsSize:x}");
                yield return new KeyValuePair<string, string>("block", Firmware.RootFsBlockSize.ToString());
                yield return new KeyValuePair<string, string>("compression", Firmware.RootFsCompression.ToString());
            }

            yield return new KeyValuePair<string, string>("signed", Firmware.Signed ? "yes" : "no");
            if (!String.IsNullOrEmpty(Firmware.RuVersion))
                yield return new KeyValuePair<string, string>("ru-version", Firmware.RuVersion);
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            var Variant = VariantName(Firmware.Variant);
            if ((Firmware.Variant == DLinkVariant.UImage) || (Firmware.Variant == DLinkVariant.Honeybee))
                Variant += " " + Firmware.UImageName;
            else if (Firmware.Variant == DLinkVariant.Wrgg)
                Variant = "WRGG " + Firmware.WrggSignature;
            else if (Firmware.Variant == DLinkVariant.Wrgn)
                Variant = "WRGN " + Firmware.WrgnSignature;

            if (Firmware.HasRootFs)
            {
                var Signed = Firmware.Signed ? ", signed" : "";
                var Ru = String.IsNullOrEmpty(Firmware.RuVersion) ? "" : $" v{Firmware.RuVersion}";
                return $"D-Link {Variant}{Ru}, rootfs SquashFS @0x{Firmware.RootFsOffset:x}{Signed}";
            }

            return $"D-Link {Variant}, encrypted/opaque payload";
        }

        private static string VariantName(DLinkVariant Variant)
        {
            switch (Variant)
            {
                case DLinkVariant.Wrgg: return "WRGG";
                case DLinkVariant.Wrgn: return "WRGN";
                case DLinkVariant.Hdr0: return "HDR0";
                case DLinkVariant.Cr6b: return "CR6B";
                case DLinkVariant.UImage: return "uImage";
                case DLinkVariant.Honeybee: return "HONEYBEE";
                default: return "unknown";
            }
        }
    }
}
