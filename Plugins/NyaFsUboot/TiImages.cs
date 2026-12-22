using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

namespace NyaFsUboot
{
    /// <summary>
    /// TI OMAP CH/GP boot image (U-Boot `mkimage -T omapimage`): 512-byte
    /// CHSETTINGS TOC header, then a little-endian GP header and the payload.
    /// </summary>
    public sealed class OmapImage
    {
        public const int ChHeaderSize = 512;
        public const int GpHeaderSize = 8;
        public const int PayloadOffset = ChHeaderSize + GpHeaderSize;
        public const uint ChSettingsKey = 0xC0C0C0C1;

        public readonly bool Correct;
        public readonly uint GpSize;
        public readonly uint LoadAddress;
        public readonly uint SectionKey;
        public readonly string SectionName;
        public readonly byte[] Payload;

        private OmapImage(bool Correct, uint GpSize, uint LoadAddress, uint SectionKey,
            string SectionName, byte[] Payload)
        {
            this.Correct = Correct;
            this.GpSize = GpSize;
            this.LoadAddress = LoadAddress;
            this.SectionKey = SectionKey;
            this.SectionName = SectionName;
            this.Payload = Payload;
        }

        public static bool LooksLike(byte[] Prefix, long TotalLength)
        {
            if ((Prefix == null) || (Prefix.Length < 64) || (TotalLength < PayloadOffset))
                return false;
            uint SectionOffset = BinaryPrimitives.ReadUInt32LittleEndian(Prefix.AsSpan(0, 4));
            uint SectionSize = BinaryPrimitives.ReadUInt32LittleEndian(Prefix.AsSpan(4, 4));
            if ((SectionOffset != 0x40) || (SectionSize != 12))
                return false;
            if ((Prefix[20] != (byte)'C') || (Prefix[21] != (byte)'H') ||
                (Prefix[22] != (byte)'S') || (Prefix[23] != (byte)'E') ||
                (Prefix[24] != (byte)'T') || (Prefix[25] != (byte)'T') ||
                (Prefix[26] != (byte)'I') || (Prefix[27] != (byte)'N') ||
                (Prefix[28] != (byte)'G') || (Prefix[29] != (byte)'S'))
                return false;
            if (Prefix.Length >= ChHeaderSize + GpHeaderSize)
            {
                uint GpSize = BinaryPrimitives.ReadUInt32LittleEndian(Prefix.AsSpan(ChHeaderSize, 4));
                uint Load = BinaryPrimitives.ReadUInt32LittleEndian(Prefix.AsSpan(ChHeaderSize + 4, 4));
                if ((GpSize < GpHeaderSize + 4) ||
                    ((long)ChHeaderSize + GpSize > TotalLength) ||
                    (Load == 0) || ((Load & 3) != 0))
                    return false;
            }
            return true;
        }

        public static OmapImage TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < PayloadOffset + 8) || !LooksLike(Data, Data.Length))
                return null;
            if (BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(0x40, 4)) != ChSettingsKey)
                return null;
            uint GpSize = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(ChHeaderSize, 4));
            uint Load = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(ChHeaderSize + 4, 4));
            if ((GpSize < GpHeaderSize + 4) || ((long)ChHeaderSize + GpSize > Data.Length))
                return null;
            if ((Load == 0) || ((Load & 3) != 0))
                return null;
            int PayloadLength = (int)GpSize - GpHeaderSize;
            var Payload = new byte[PayloadLength];
            Array.Copy(Data, PayloadOffset, Payload, 0, PayloadLength);
            string Name = Encoding.ASCII.GetString(Data, 20, 12).TrimEnd('\0');
            return new OmapImage(true, GpSize, Load, ChSettingsKey, Name, Payload);
        }
    }

    /// <summary>
    /// TI Keystone GP image (U-Boot `mkimage -T gpimage`): two big-endian
    /// 32-bit fields (payload size, load address) followed by the payload.
    /// </summary>
    public sealed class GpImage
    {
        public const int HeaderSize = 8;

        public readonly bool Correct;
        public readonly uint Size;
        public readonly uint LoadAddress;
        public readonly byte[] Payload;

        private GpImage(bool Correct, uint Size, uint LoadAddress, byte[] Payload)
        {
            this.Correct = Correct;
            this.Size = Size;
            this.LoadAddress = LoadAddress;
            this.Payload = Payload;
        }

        public static bool LooksLike(byte[] Prefix, long TotalLength)
        {
            if ((Prefix == null) || (Prefix.Length < HeaderSize) || (TotalLength < HeaderSize + 16))
                return false;
            uint Size = BinaryPrimitives.ReadUInt32BigEndian(Prefix.AsSpan(0, 4));
            uint Load = BinaryPrimitives.ReadUInt32BigEndian(Prefix.AsSpan(4, 4));
            if ((Size < 4) || ((long)Size + HeaderSize != TotalLength))
                return false;
            if ((Load < 0x1000) || (Load > 0xFFFFF000u) || ((Load & 3) != 0))
                return false;
            return true;
        }

        public static GpImage TryParse(byte[] Data)
        {
            if ((Data == null) || !LooksLike(Data, Data.Length))
                return null;
            uint Size = BinaryPrimitives.ReadUInt32BigEndian(Data.AsSpan(0, 4));
            uint Load = BinaryPrimitives.ReadUInt32BigEndian(Data.AsSpan(4, 4));
            var Payload = new byte[Size];
            Array.Copy(Data, HeaderSize, Payload, 0, Payload.Length);
            return new GpImage(true, Size, Load, Payload);
        }
    }

    /// <summary>TI OMAP CH/GP boot image (image.omapimage, read-only).</summary>
    public sealed class NyaFsOmapImagePlugin : CompositeImagePlugin
    {
        public override string Description => "TI OMAP CH/GP boot image (image.omapimage, read-only).";

        public NyaFsOmapImagePlugin() : base("image.omapimage", "omapimage")
        {
        }

        public override string DisplayName => "TI OMAP CH/GP boot image";
        public override string[] Aliases => new[] { "omapimage", "omap", "omap-spl", "omap-gp" };
        public override string[] Extensions => new[] { ".omap" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 110;
        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private static OmapImage Parse(ImageData Image)
        {
            if ((Image == null) || !Image.CanMaterialize || (Image.Length > 64L * 1024 * 1024))
                return null;
            try { return OmapImage.TryParse(Image.Materialize()); }
            catch { return null; }
        }

        public override bool DetectImage(ImageData Image)
        {
            if ((Image == null) || (Image.Length < OmapImage.PayloadOffset + 8) ||
                (Image.Length > 64L * 1024 * 1024))
                return false;
            try
            {
                var Prefix = Image.ReadArray(0, (int)Math.Min(Image.Length, 0x220));
                if (!OmapImage.LooksLike(Prefix, Image.Length))
                    return false;
                return Prefix.Length >= 0x208 &&
                    BinaryPrimitives.ReadUInt32LittleEndian(Prefix.AsSpan(0x40, 4)) == OmapImage.ChSettingsKey;
            }
            catch { return false; }
        }

        public override ContainedImage[] GetImages(ImageData Image)
        {
            var Img = Parse(Image);
            if (Img == null)
                return Array.Empty<ContainedImage>();
            return new[]
            {
                new ContainedImage("payload", ImageKind.Unknown, null, OmapImage.PayloadOffset,
                    Img.Payload.Length, null, CompressionType.IH_COMP_NONE, null,
                    $"OMAP GP payload at 0x{OmapImage.PayloadOffset:x}", null,
                    false, true, Image.Window(OmapImage.PayloadOffset, Img.Payload.Length, ""))
            };
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Img = Parse(Image);
            if (Img == null)
                yield break;
            yield return new KeyValuePair<string, string>("section-name", Img.SectionName);
            yield return new KeyValuePair<string, string>("section-key", $"0x{Img.SectionKey:x8}");
            yield return new KeyValuePair<string, string>("gp-header-size", Img.GpSize.ToString());
            yield return new KeyValuePair<string, string>("payload-offset", OmapImage.PayloadOffset.ToString());
            yield return new KeyValuePair<string, string>("payload-size", Img.Payload.Length.ToString());
            yield return new KeyValuePair<string, string>("load-address", $"0x{Img.LoadAddress:x8}");
        }

        public override string ReadDescription(ImageData Image)
        {
            var Img = Parse(Image);
            if (Img == null)
                return null;
            return $"TI OMAP GP image ({Img.Payload.Length} bytes, load 0x{Img.LoadAddress:x8})";
        }
    }

    /// <summary>TI Keystone GP image (image.gpimage, read-only).</summary>
    public sealed class NyaFsGpImagePlugin : CompositeImagePlugin
    {
        public override string Description => "TI Keystone GP image (image.gpimage, read-only).";

        public NyaFsGpImagePlugin() : base("image.gpimage", "gpimage")
        {
        }

        public override string DisplayName => "TI Keystone GP image";
        public override string[] Aliases => new[] { "gpimage", "keystone-gp", "ti-gp" };
        public override string[] Extensions => new[] { ".gp" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 90;
        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private static GpImage Parse(ImageData Image)
        {
            if ((Image == null) || !Image.CanMaterialize || (Image.Length > 64L * 1024 * 1024))
                return null;
            try { return GpImage.TryParse(Image.Materialize()); }
            catch { return null; }
        }

        public override bool DetectImage(ImageData Image)
        {
            if ((Image == null) || (Image.Length < GpImage.HeaderSize + 16) ||
                (Image.Length > 64L * 1024 * 1024))
                return false;
            try
            {
                var Prefix = Image.ReadArray(0, (int)Math.Min(Image.Length, 0x20));
                return GpImage.LooksLike(Prefix, Image.Length);
            }
            catch { return false; }
        }

        public override ContainedImage[] GetImages(ImageData Image)
        {
            var Img = Parse(Image);
            if (Img == null)
                return Array.Empty<ContainedImage>();
            return new[]
            {
                new ContainedImage("payload", ImageKind.Unknown, null, GpImage.HeaderSize,
                    Img.Payload.Length, null, CompressionType.IH_COMP_NONE, null,
                    $"TI Keystone GP payload ({Img.Payload.Length} bytes)", null,
                    false, true, Image.Window(GpImage.HeaderSize, Img.Payload.Length, ""))
            };
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Img = Parse(Image);
            if (Img == null)
                yield break;
            yield return new KeyValuePair<string, string>("payload-size", Img.Size.ToString());
            yield return new KeyValuePair<string, string>("load-address", $"0x{Img.LoadAddress:x8}");
        }

        public override string ReadDescription(ImageData Image)
        {
            var Img = Parse(Image);
            if (Img == null)
                return null;
            return $"TI Keystone GP image ({Img.Size} bytes, load 0x{Img.LoadAddress:x8})";
        }
    }
}
