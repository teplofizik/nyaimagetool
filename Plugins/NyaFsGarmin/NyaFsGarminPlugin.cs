using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsGarmin
{
    /// <summary>
    /// Garmin firmware update container (.GCD, version 100). Read-only;
    /// each firmware block is exposed as a child (decrypted with the
    /// descriptor XOR key when present).
    /// </summary>
    public sealed class NyaFsGarminPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "Garmin firmware update container (.GCD, version 100). Read-only; each firmware block is exposed as a " +
            "child (decrypted with the descriptor XOR key when present).";

        public NyaFsGarminPlugin() : base("image.garmin-gcd", "garmin-gcd")
        {
        }

        public override string DisplayName => "Garmin firmware update (.GCD)";
        public override string[] Aliases => new[] { "garmin", "garmin-gcd", "gcd", "garmin-firmware" };
        public override DetectionCapabilities DetectCapabilities =>
            DetectionCapabilities.Magic | DetectionCapabilities.Extension | DetectionCapabilities.ExplicitFormat;
        public override string[] Extensions => new[] { ".gcd" };
        public override int Priority => 120;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private GarminFirmwareImage CacheImage;

        private GarminFirmwareImage Parse(ImageData Image)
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

                GarminFirmwareImage Parsed = null;
                try
                {
                    Parsed = GarminFirmwareImage.TryParse(Image);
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
            foreach (var Block in Firmware.Blocks)
            {
                var Data = Firmware.ReadBlock(Image, Block);
                if (Data == null)
                    continue;
                var Name = (Firmware.Blocks.Length == 1)
                    ? $"fw_0x{Block.Id:x4}.bin"
                    : $"fw{Block.Index}_0x{Block.Id:x4}.bin";
                var Xor = (Block.XorKey != 0) ? $" xor=0x{Block.XorKey:x2}" : "";
                Result.Add(new ContainedImage(Name, ImageKind.Unknown, null, 0,
                    Data.Length, Data, CompressionType.IH_COMP_NONE, null,
                    $"Garmin GCD firmware block id=0x{Block.Id:x4}{Xor} ({Data.Length} bytes)"));
            }
            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("format-version", Firmware.FormatVersion.ToString());
            if (!String.IsNullOrEmpty(Firmware.PartNumber))
                yield return new KeyValuePair<string, string>("part-number", Firmware.PartNumber);
            yield return new KeyValuePair<string, string>("blocks", Firmware.Blocks.Length.ToString());
            yield return new KeyValuePair<string, string>("texts", Firmware.Texts.Length.ToString());
            foreach (var Block in Firmware.Blocks)
            {
                var Info = $"id=0x{Block.Id:x4} size={Block.Size} xor=0x{Block.XorKey:x2}";
                if (Block.Hwid != 0)
                    Info += $" hwid=0x{Block.Hwid:x4}";
                if (Block.VersionSw != 0)
                    Info += $" version=0x{Block.VersionSw:x4}";
                if (Block.FirmwareAddr != 0)
                    Info += $" addr=0x{Block.FirmwareAddr:x8}";
                yield return new KeyValuePair<string, string>("block" + Block.Index, Info);
            }
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            long Total = 0;
            foreach (var Block in Firmware.Blocks)
                Total += Block.Size;
            return $"Garmin GCD v{Firmware.FormatVersion} firmware ({Firmware.Blocks.Length} blocks, {Total} bytes)";
        }
    }
}
