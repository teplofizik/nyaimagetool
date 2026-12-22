using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsUboot
{
    /// <summary>STMicroelectronics STM32MP boot image (V1/V2). Read-only.</summary>
    public sealed class NyaFsStm32ImagePlugin : CompositeImagePlugin
    {
        public override string Description => "STMicroelectronics STM32MP boot image (V1/V2). Read-only.";

        public const long MaxParseSize = 64L * 1024 * 1024;

        public NyaFsStm32ImagePlugin() : base("image.stm32image", "stm32image")
        {
        }

        public override string DisplayName => "STMicroelectronics STM32MP boot image";
        public override string[] Aliases => new[] { "stm32", "stm32image", "stm32imagev2", "stm32mp" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 110;
        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private static bool DetectHeader(ImageData Image)
        {
            if ((Image == null) || (Image.Length < Stm32Image.V1HeaderSize) || (Image.Length > MaxParseSize))
                return false;
            try
            {
                var Prefix = Image.ReadArray(0, (int)Math.Min(Image.Length, Stm32Image.V2HeaderSize));
                if ((Prefix[0] != (byte)'S') || (Prefix[1] != (byte)'T') ||
                    (Prefix[2] != (byte)'M') || (Prefix[3] != (byte)'2'))
                    return false;
                int Version = Prefix[0x4A];
                int HeaderSize = (Version == 1) ? Stm32Image.V1HeaderSize :
                    ((Version == 2) ? Stm32Image.V2HeaderSize : 0);
                if ((HeaderSize == 0) || (Prefix.Length < HeaderSize) || (Image.Length < HeaderSize))
                    return false;
                if (Prefix[0x4B] != 0)
                    return false;
                uint Length = BitConverter.ToUInt32(Prefix, 0x4C);
                if ((Length == 0) || ((ulong)HeaderSize + Length > (ulong)Image.Length))
                    return false;
                if ((BitConverter.ToUInt32(Prefix, 0x54) != 0) ||
                    (BitConverter.ToUInt32(Prefix, 0x5C) != 0))
                    return false;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static Stm32Image Parse(ImageData Image)
        {
            if (!DetectHeader(Image) || !Image.CanMaterialize)
                return null;
            try
            {
                return Stm32Image.TryParse(Image.Materialize());
            }
            catch
            {
                return null;
            }
        }

        public override bool DetectImage(ImageData Image) => DetectHeader(Image);

        public override ContainedImage[] GetImages(ImageData Image)
        {
            if (!DetectHeader(Image))
                return Array.Empty<ContainedImage>();
            var Prefix = Image.ReadArray(0, (int)Math.Min(Image.Length, Stm32Image.V2HeaderSize));
            int Version = Prefix[0x4A];
            int HeaderSize = (Version == 2) ? Stm32Image.V2HeaderSize : Stm32Image.V1HeaderSize;
            uint Length = BitConverter.ToUInt32(Prefix, 0x4C);
            return new[]
            {
                new ContainedImage("payload", ImageKind.Unknown, null, HeaderSize, Length,
                    null, CompressionType.IH_COMP_NONE, null,
                    $"STM32 V{Version}.0 payload ({Length} bytes)", null,
                    false, true, Image.Window(HeaderSize, Length, ""))
            };
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Stm = Parse(Image);
            if (Stm == null)
                yield break;
            yield return new KeyValuePair<string, string>("version", $"{Stm.HeaderVersion}.0");
            yield return new KeyValuePair<string, string>("header-size", Stm.HeaderSize.ToString());
            yield return new KeyValuePair<string, string>("image-size", Stm.ImageLength.ToString());
            yield return new KeyValuePair<string, string>("load-address", $"0x{Stm.LoadAddress:x8}");
            yield return new KeyValuePair<string, string>("entry-point", $"0x{Stm.EntryPoint:x8}");
            yield return new KeyValuePair<string, string>("checksum", $"0x{Stm.Checksum:x8}");
            yield return new KeyValuePair<string, string>("checksum-valid", Stm.ChecksumValid ? "true" : "false");
            yield return new KeyValuePair<string, string>("binary-type", Stm.BinaryType.ToString());
            if (Stm.HeaderVersion == 1)
            {
                yield return new KeyValuePair<string, string>("option", $"0x{Stm.OptionFlags:x8}");
                yield return new KeyValuePair<string, string>("ecdsa-algorithm", Stm.EcdsaAlgorithm.ToString());
            }
            else
            {
                yield return new KeyValuePair<string, string>("extension-flags", $"0x{Stm.ExtensionFlags:x8}");
                yield return new KeyValuePair<string, string>("extension-headers-length", Stm.ExtensionHeadersLength.ToString());
                yield return new KeyValuePair<string, string>("extension-header-type", $"0x{Stm.ExtensionHeaderType:x8}");
                yield return new KeyValuePair<string, string>("extension-header-length", Stm.ExtensionHeaderLength.ToString());
            }
        }

        public override string ReadDescription(ImageData Image)
        {
            var Stm = Parse(Image);
            if (Stm == null)
                return null;
            return $"STM32MP image V{Stm.HeaderVersion}.0 ({Stm.ImageLength} bytes, " +
                $"load 0x{Stm.LoadAddress:x8}, entry 0x{Stm.EntryPoint:x8})";
        }
    }
}
