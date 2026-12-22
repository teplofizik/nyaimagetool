using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsDLink
{
    /// <summary>
    /// Hikvision digicap.dav firmware (HKWS XOR and HK20/HK30 AES-256-ECB).
    /// Read-only; files are exposed as children (plain files as lazy windows,
    /// AES-256-ECB payloads decrypted on demand).
    /// </summary>
    public sealed class NyaFsHikvisionPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "Hikvision digicap.dav firmware (HKWS XOR and HK20/HK30 AES-256-ECB). Read-only; files are exposed as " +
            "children (plain files as lazy windows, AES-256-ECB payloads decrypted on demand).";

        public NyaFsHikvisionPlugin() : base("image.hikvision", "hikvision")
        {
        }

        public override string DisplayName => "Hikvision camera/NVR firmware (digicap.dav)";
        public override string[] Aliases => new[]
        {
            "hikvision", "hikvision-firmware", "hik", "digicap", "digicap-dav",
            "hkws", "hk20", "hk30"
        };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 120;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private HikvisionFirmwareImage CacheImage;

        private HikvisionFirmwareImage Parse(ImageData Image)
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

                HikvisionFirmwareImage Parsed = null;
                try
                {
                    Parsed = HikvisionFirmwareImage.TryParse(Image);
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
                var Name = File.Name;
                var Suffix = 2;
                while (!Used.Add(Name))
                {
                    var Dot = Name.LastIndexOf('.');
                    Name = (Dot > 0)
                        ? Name.Substring(0, Dot) + "_" + Suffix + Name.Substring(Dot)
                        : Name + "_" + Suffix;
                    Suffix++;
                }

                if (File.Encrypted)
                {
                    if (Firmware.Platform == null || File.Size > Int32.MaxValue)
                        continue;

                    // HK30 payloads are AES-ECB encrypted in 16-byte blocks; the
                    // stored ciphertext may include the final padding block, which
                    // is trimmed back to the declared file size after decryption.
                    long PaddedSize = (File.Size + 15L) & ~15L;
                    long Available = Image.Length - File.Offset;
                    int ReadSize = (PaddedSize <= Available) ? (int)PaddedSize : (int)File.Size;
                    var Cipher = Image.ReadArray(File.Offset, ReadSize);
                    var Plain = Firmware.DecryptPayload(File, Cipher);
                    if (Plain == null)
                        continue;

                    Result.Add(new ContainedImage(Name, ImageKind.Unknown, null, 0,
                        Plain.Length, Plain, CompressionType.IH_COMP_NONE, null,
                        $"Hikvision {Firmware.Layout} file {File.Name} (platform {Firmware.Platform} AES-256-ECB, checksum 0x{File.Checksum:x8})"));
                }
                else
                {
                    Result.Add(new ContainedImage(Name, ImageKind.Unknown, null, File.Offset,
                        File.Size, null, CompressionType.IH_COMP_NONE, null,
                        $"Hikvision {Firmware.Layout} file {File.Name} (checksum 0x{File.Checksum:x8})",
                        null, false, false, Image.Window(File.Offset, File.Size)));
                }
            }
            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("layout", Firmware.Layout);
            yield return new KeyValuePair<string, string>("files", Firmware.Files.Length.ToString());
            yield return new KeyValuePair<string, string>("sections", Firmware.Sections.Length.ToString());
            if (Firmware.OuterHeaderLength > 0)
                yield return new KeyValuePair<string, string>("outer-header", Firmware.OuterHeaderLength.ToString());
            if (Firmware.Encrypted)
                yield return new KeyValuePair<string, string>("encrypted", "aes-256-ecb");
            if (!String.IsNullOrEmpty(Firmware.Platform))
                yield return new KeyValuePair<string, string>("platform", Firmware.Platform);
            for (int I = 0; I < Firmware.Sections.Length; I++)
            {
                var Sec = Firmware.Sections[I];
                var Platform = String.IsNullOrEmpty(Sec.Platform) ? "" : " platform=" + Sec.Platform;
                yield return new KeyValuePair<string, string>("section" + I,
                    $"{Sec.Kind} offset=0x{Sec.Offset:x} size={Sec.Size} files={Sec.FileCount}{Platform}");
            }
            for (int I = 0; I < Firmware.Files.Length; I++)
            {
                var File = Firmware.Files[I];
                var Cipher = File.Encrypted ? " aes-256-ecb" : "";
                yield return new KeyValuePair<string, string>("file" + I,
                    $"name={File.Name} offset=0x{File.Offset:x} size={File.Size} checksum=0x{File.Checksum:x8}{Cipher}");
            }
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            if (Firmware.Encrypted && String.IsNullOrEmpty(Firmware.Platform) && Firmware.Files.Length == 0)
                return $"Hikvision firmware ({Firmware.Layout}, platform key unavailable, {Firmware.Sections.Length} section(s))";
            var Platform = String.IsNullOrEmpty(Firmware.Platform) ? "" : ", platform " + Firmware.Platform;
            return $"Hikvision firmware ({Firmware.Layout}{Platform}, {Firmware.Files.Length} files)";
        }
    }
}
