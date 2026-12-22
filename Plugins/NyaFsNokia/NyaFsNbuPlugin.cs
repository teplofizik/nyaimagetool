using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsNokia
{
    /// <summary>
    /// Nokia NBU backup container. Read-only: binary backups expose every TOC
    /// section as a lazy child; UTF-16LE VMSG backups expose messages.txt.
    /// </summary>
    public sealed class NyaFsNbuPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "Nokia NBU backup container. Read-only: binary backups expose every TOC section as a lazy child; UTF-16LE " +
            "VMSG backups expose messages.txt.";

        public NyaFsNbuPlugin() : base("image.nbu", "nbu")
        {
        }

        public override string DisplayName => "Nokia NBU backup";
        public override string[] Aliases => new[] { "nbu", "nokia-nbu", "nokia-backup" };
        public override string[] Extensions => new[] { ".nbu" };
        public override int Priority => 100;
        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;
        public override DetectionCapabilities DetectCapabilities =>
            DetectionCapabilities.Magic | DetectionCapabilities.Extension | DetectionCapabilities.ExplicitFormat;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private NbuImage CacheImage;

        private NbuImage Parse(ImageData Image)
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

                NbuImage Parsed = null;
                try
                {
                    if ((Image.Length >= 2) && (Image.Length <= NbuImage.MaxSize))
                        Parsed = NbuImage.TryParse(Image.ReadArray(0, Image.Length));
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

        public override bool DetectImage(ImageData Image)
        {
            var Nbu = Parse(Image);
            if (Nbu == null)
                return false;

            // The text form carries an unambiguous marker. Binary backups have
            // no magic, so only accept them by extension or when the TOC has a
            // plausible (numeric) IMEI; this keeps random images from being
            // misdetected as backups.
            if (Nbu.IsText)
                return true;

            var Source = Image.SourceName;
            if (!String.IsNullOrEmpty(Source) &&
                Source.EndsWith(".nbu", StringComparison.OrdinalIgnoreCase))
                return true;

            var Digits = 0;
            foreach (var Ch in Nbu.Imei ?? "")
                if ((Ch >= '0') && (Ch <= '9'))
                    Digits++;

            return (Digits >= 14) && (Digits <= 17);
        }

        public override ContainedImage[] GetImages(ImageData Image)
        {
            var Nbu = Parse(Image);
            if (Nbu == null)
                return Array.Empty<ContainedImage>();

            var Result = new List<ContainedImage>();
            var Used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (Nbu.IsText)
            {
                var Bytes = Encoding.UTF8.GetBytes(Nbu.Text);
                Result.Add(new ContainedImage("messages.txt", ImageKind.Unknown, null,
                    0, Bytes.Length, null,
                    CompressionType.IH_COMP_NONE, null,
                    "Nokia VMSG message backup (UTF-8)", null,
                    false, true, new ImageData(Bytes, "")));
                return Result.ToArray();
            }

            foreach (var Section in Nbu.Sections)
            {
                var Name = $"section{Section.Index}_{Section.Name.Replace('/', '_').Replace(' ', '_')}";
                var Unique = Name;
                var Suffix = 2;
                while (!Used.Add(Unique))
                    Unique = Name + "_" + (Suffix++);

                Result.Add(new ContainedImage(Unique, ImageKind.Unknown, null,
                    Section.Offset, Section.Size, null,
                    CompressionType.IH_COMP_NONE, null,
                    $"{Section.Name} @0x{Section.Offset:x} size={Section.Size} guid={BitConverter.ToString(Section.Guid).Replace("-", "")}", null,
                    false, false, Image.Window(Section.Offset, Section.Size, "")));
            }

            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Nbu = Parse(Image);
            if (Nbu == null)
                yield break;

            yield return new KeyValuePair<string, string>("type", Nbu.IsText ? "VMSG text backup" : "binary backup");
            if (Nbu.IsText)
            {
                yield return new KeyValuePair<string, string>("messages", CountMessages(Nbu.Text).ToString());
                yield break;
            }

            yield return new KeyValuePair<string, string>("backup-time", Nbu.BackupTime.ToString("yyyy-MM-dd HH:mm:ss"));
            yield return new KeyValuePair<string, string>("imei", Nbu.Imei);
            yield return new KeyValuePair<string, string>("model", Nbu.Model);
            yield return new KeyValuePair<string, string>("phone-name", Nbu.PhoneName);
            yield return new KeyValuePair<string, string>("firmware", Nbu.Firmware);
            yield return new KeyValuePair<string, string>("language", Nbu.Language);
            yield return new KeyValuePair<string, string>("sections", Nbu.Sections.Length.ToString());

            foreach (var Section in Nbu.Sections)
                yield return new KeyValuePair<string, string>($"section{Section.Index}",
                    $"{Section.Name} @0x{Section.Offset:x} size={Section.Size}");
        }

        public override string ReadDescription(ImageData Image)
        {
            var Nbu = Parse(Image);
            if (Nbu == null)
                return null;

            return Nbu.IsText
                ? $"Nokia VMSG backup ({CountMessages(Nbu.Text)} messages)"
                : $"Nokia NBU backup ({Nbu.Sections.Length} sections, {Nbu.Model})";
        }

        private static int CountMessages(string Text)
        {
            var Count = 0;
            var Pos = 0;
            while ((Pos = Text.IndexOf("BEGIN:VMSG", Pos, StringComparison.Ordinal)) >= 0)
            {
                Count++;
                Pos += 10;
            }
            return Count;
        }
    }
}
