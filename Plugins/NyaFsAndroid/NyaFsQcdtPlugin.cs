using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsAndroid
{
    /// <summary>Qualcomm QCDT device-tree table (old MSM boot/dt images). Read-only.</summary>
    public sealed class NyaFsQcdtPlugin : CompositeImagePlugin
    {
        public override string Description => "Qualcomm QCDT device-tree table (old MSM boot/dt images). Read-only.";

        public NyaFsQcdtPlugin() : base("image.qcdt", "qcdt")
        {
        }

        public override string DisplayName => "Qualcomm QCDT device trees";
        public override string[] Aliases => new[] { "qcdt", "qualcomm-qcdt", "dtb-table" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 100;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private QcdtImage CacheImage;

        private QcdtImage Parse(ImageData Image)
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

                QcdtImage Parsed = null;
                try
                {
                    Parsed = QcdtImage.TryParse(Image.ReadArray(0, Image.Length));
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
            var Qcdt = Parse(Image);
            if (Qcdt == null)
                return Array.Empty<ContainedImage>();

            var Result = new List<ContainedImage>();
            for (var I = 0; I < Qcdt.Entries.Length; I++)
            {
                var Entry = Qcdt.Entries[I];
                if ((Entry.Content == null) || (Entry.Content.Length == 0))
                    continue;

                Result.Add(new ContainedImage("dtb" + I, ImageKind.Devtree, null,
                    -1, Entry.Content.Length, Entry.Content, CompressionType.IH_COMP_NONE, null,
                    "QCDT platform " + Entry.PlatformId + ", variant " + Entry.VariantId));
            }
            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Qcdt = Parse(Image);
            if (Qcdt == null)
                yield break;

            yield return new KeyValuePair<string, string>("version", Qcdt.Version.ToString());
            yield return new KeyValuePair<string, string>("dtbs", Qcdt.NumDtbs.ToString());
            for (var I = 0; I < Qcdt.Entries.Length; I++)
            {
                var Entry = Qcdt.Entries[I];
                var Text = "platform " + Entry.PlatformId + ", variant " + Entry.VariantId;
                if (Qcdt.Version > 1)
                    Text += ", subtype " + Entry.SubtypeId;
                Text += ", soc-rev 0x" + Entry.SocRevision.ToString("x");
                if (Qcdt.Version > 2)
                    Text += ", pmics " + String.Join(",", Entry.Pmics);
                Text += ", offset 0x" + Entry.Offset.ToString("x") + ", size " + Entry.Size;
                yield return new KeyValuePair<string, string>("dtb/" + I, Text);
            }
        }

        public override string ReadDescription(ImageData Image)
        {
            var Qcdt = Parse(Image);
            if (Qcdt == null)
                return null;

            return "Qualcomm QCDT v" + Qcdt.Version + " (" + Qcdt.NumDtbs + " device trees)";
        }
    }
}
