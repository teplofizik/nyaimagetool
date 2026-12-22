using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsSercomm
{
    /// <summary>
    /// Sercomm router firmware (Speedport W724V Type C, Entry 2, Neo, RV6699):
    /// 0xA0 header + AES-256-CBC stage 2 + gzip record stream. Read-only.
    /// </summary>
    public sealed class NyaFsSercommPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "Sercomm router firmware (Speedport W724V Type C, Entry 2, Neo, RV6699): 0xA0 header + AES-256-CBC stage 2 " +
            "+ gzip record stream. Read-only.";

        public NyaFsSercommPlugin() : base("image.sercomm", "sercomm")
        {
        }

        public override string DisplayName => "Sercomm firmware";
        public override string[] Aliases => new[] { "sercomm", "speedport", "sErCoMm" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 110;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private SercommImage CacheImage;

        private SercommImage Parse(ImageData Image, bool Decode)
        {
            if (Image == null)
                return null;

            lock (CacheLock)
            {
                var Raw = Image.RawOrNull;
                var Same = (Raw != null)
                    ? (ReferenceEquals(CacheRaw, Raw) && (CacheOffset == Image.Offset) && (CacheLength == Image.Length))
                    : ReferenceEquals(CacheSource, Image);
                if (Same && ((CacheImage == null) || !Decode || (CacheImage.Stage2 != null)))
                    return CacheImage;

                SercommImage Parsed = null;
                try
                {
                    if ((Image.Length > SercommImage.HeaderSize) && (Image.Length <= SercommImage.MaxImageSize))
                    {
                        var Head = Image.ReadArray(0, SercommImage.HeaderSize);
                        if (LooksLikeHeader(Head))
                            Parsed = SercommImage.TryParse(Image.ReadArray(0, Image.Length), Decode);
                    }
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

        /// <summary>Cheap gate: zero field at 0x60 and a printable version at 0x20.</summary>
        private static bool LooksLikeHeader(byte[] Head)
        {
            if ((Head == null) || (Head.Length < SercommImage.HeaderSize))
                return false;

            for (var I = 0; I < 32; I++)
                if (Head[0x60 + I] != 0)
                    return false;

            var Printable = false;
            for (var I = 0x20; I < 0x40; I++)
            {
                var Value = Head[I];
                if (Value == 0)
                    break;
                if ((Value < 0x20) || (Value > 0x7E))
                    return false;
                Printable = true;
            }

            return Printable;
        }

        public override bool DetectImage(ImageData Image) => Parse(Image, false) != null;

        public override ContainedImage[] GetImages(ImageData Image)
        {
            var Firmware = Parse(Image, true);
            if ((Firmware == null) || (Firmware.Blocks == null))
                return Array.Empty<ContainedImage>();

            var Result = new List<ContainedImage>();
            var Used = new HashSet<string>();

            foreach (var Block in Firmware.Blocks)
            {
                var Name = String.IsNullOrEmpty(Block.Version)
                    ? Block.Name
                    : $"{Block.Name}_{Block.Version}";

                Name = Sanitize(Name);
                if (String.IsNullOrEmpty(Name))
                    Name = "block";

                var Unique = Name;
                var Suffix = 2;
                while (!Used.Add(Unique))
                    Unique = Name + "_" + (Suffix++);

                Result.Add(new ContainedImage(Unique, ImageKind.Unknown, null,
                    0, Block.Size, Block.Data,
                    CompressionType.IH_COMP_NONE, null,
                    $"Sercomm block {Block.Name} {Block.Version}"));
            }

            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image, false);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("container",
                Firmware.Type == SercommImage.Variant.Type1 ? "type1" : "type2");
            yield return new KeyValuePair<string, string>("firmware", Firmware.FirmwareVersion);
            yield return new KeyValuePair<string, string>("payload", Firmware.PayloadSize.ToString());
            yield return new KeyValuePair<string, string>("digest", Firmware.DigestValid ? "ok" : "mismatch");
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image, false);
            if (Firmware == null)
                return null;

            var Type = Firmware.Type == SercommImage.Variant.Type1 ? "type1" : "type2";
            var Digest = Firmware.DigestValid ? "" : ", digest mismatch";
            return $"Sercomm firmware {Type} v{Firmware.FirmwareVersion} " +
                $"(payload {Firmware.PayloadSize} bytes{Digest})";
        }

        private static string Sanitize(string Value)
        {
            if (String.IsNullOrEmpty(Value))
                return null;

            var Builder = new System.Text.StringBuilder(Value.Length);
            foreach (var Symbol in Value)
            {
                if ((Symbol >= 'a') && (Symbol <= 'z') || (Symbol >= 'A') && (Symbol <= 'Z') ||
                    (Symbol >= '0') && (Symbol <= '9') || (Symbol == '.') || (Symbol == '_') || (Symbol == '-'))
                    Builder.Append(Symbol);
                else
                    Builder.Append('_');
            }
            return Builder.ToString();
        }
    }
}
