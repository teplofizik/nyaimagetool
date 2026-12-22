using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsActions
{
    /// <summary>
    /// Actions Semiconductor LFI firmware filesystem (`55 AA F0/F2 0F`).
    /// Exposes every directory entry as a lazy child window; used directly or
    /// inside an <see cref="NyaFsActionsFirmwarePlugin"/> FIRM section.
    /// </summary>
    public sealed class NyaFsActionsLfiPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "Actions Semiconductor LFI firmware filesystem (`55 AA F0/F2 0F`). Exposes every directory entry as a lazy " +
            "child window; used directly or inside an NyaFsActionsFirmwarePlugin FIRM section.";

        public NyaFsActionsLfiPlugin() : base("image.actions-lfi", "lfi")
        {
        }

        public override string DisplayName => "Actions LFI firmware filesystem";
        public override string[] Aliases => new[] { "actions-lfi", "atj-lfi", "lfi-firmware" };
        public override DetectionCapabilities DetectCapabilities =>
            DetectionCapabilities.Magic | DetectionCapabilities.ExplicitFormat;
        public override int Priority => 110;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private ActionsLfiImage CacheImage;

        private ActionsLfiImage Parse(ImageData Image)
        {
            if (Image == null)
                return null;

            lock (CacheLock)
            {
                var Raw = Image.RawOrNull;
                var Same = (Raw != null)
                    ? (ReferenceEquals(CacheRaw, Raw) && (CacheOffset == Image.Offset) && (CacheLength == Image.Length))
                    : ReferenceEquals(CacheSource, Image);
                if (Same)
                    return CacheImage;

                ActionsLfiImage Parsed = null;
                try
                {
                    Parsed = ActionsLfiImage.TryParse(Image);
                }
                catch
                {
                    Parsed = null;
                }

                CacheRaw = Raw;
                CacheSource = (Raw == null) ? Image : null;
                CacheOffset = Image.Offset;
                CacheLength = Image.Length;
                CacheImage = Parsed;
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
            var Used = new HashSet<string>(StringComparer.Ordinal);
            foreach (var File in Firmware.Files)
            {
                var Name = UniqueName(File.Name, Used);
                Result.Add(new ContainedImage(Name, ImageKind.Unknown, null,
                    File.Offset, File.Size, null, CompressionType.IH_COMP_NONE, null,
                    $"Actions LFI file {File.Name} ({File.Size} bytes @0x{File.Offset:x}, sum32 0x{File.StoredChecksum:x8})",
                    null, false, false,
                    Image.Window(File.Offset, File.Size, "")));
            }
            return Result.ToArray();
        }

        private static string UniqueName(string Name, HashSet<string> Used)
        {
            var Result = Name;
            var Suffix = 2;
            while (!Used.Add(Result))
            {
                var Dot = Result.LastIndexOf('.');
                Result = (Dot > 0)
                    ? Result.Substring(0, Dot) + "_" + Suffix + Result.Substring(Dot)
                    : Result + "_" + Suffix;
                Suffix++;
            }
            return Result;
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("version", Firmware.Version);
            yield return new KeyValuePair<string, string>("variant", Firmware.Variant);
            yield return new KeyValuePair<string, string>("files", Firmware.Files.Length.ToString());
            yield return new KeyValuePair<string, string>("dir-checksum", $"0x{Firmware.StoredDirectoryChecksum:x8}");
            if (Firmware.Variant == "f0")
                yield return new KeyValuePair<string, string>("head-checksum", Firmware.HeadChecksumValid ? "ok" : "bad");
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            return $"Actions LFI firmware {Firmware.Version} ({Firmware.Files.Length} files, variant {Firmware.Variant})";
        }
    }
}
