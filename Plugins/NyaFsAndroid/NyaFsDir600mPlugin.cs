using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsAndroid
{
    /// <summary>D-Link DIR-600M web-UI firmware container. Read-only.</summary>
    public sealed class NyaFsDir600mPlugin : CompositeImagePlugin
    {
        public override string Description => "D-Link DIR-600M web-UI firmware container. Read-only.";

        public NyaFsDir600mPlugin() : base("image.dlink-dir600m", "dlink-dir600m")
        {
        }

        public override string DisplayName => "D-Link DIR-600M firmware";
        public override string[] Aliases => new[] { "dir600m", "dir-600m", "dlink-dir600m" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 100;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private Dir600mImage CacheImage;

        private Dir600mImage Parse(ImageData Image)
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

                Dir600mImage Parsed = null;
                try
                {
                    Parsed = Dir600mImage.TryParse(Image.ReadArray(0, Image.Length));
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
            var Dir = Parse(Image);
            if (Dir == null)
                return Array.Empty<ContainedImage>();

            var Result = new List<ContainedImage>();
            foreach (var Stream in Dir.Streams)
            {
                if ((Stream.Content == null) || (Stream.Content.Length == 0))
                    continue;

                Result.Add(new ContainedImage("stream" + Stream.Index.ToString("00") + ".bin", ImageKind.Unknown, null,
                    -1, Stream.Content.Length, Stream.Content, CompressionType.IH_COMP_NONE, null,
                    "DIR-600M web stream " + Stream.Index));
            }
            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Dir = Parse(Image);
            if (Dir == null)
                yield break;

            yield return new KeyValuePair<string, string>("date", Dir.Date);
            yield return new KeyValuePair<string, string>("name", Dir.Name);
            yield return new KeyValuePair<string, string>("header-size", "0x" + Dir.HeaderSize.ToString("x"));
            yield return new KeyValuePair<string, string>("streams", Dir.Streams.Length.ToString());
            foreach (var Stream in Dir.Streams)
                yield return new KeyValuePair<string, string>("stream/" + Stream.Index,
                    "0x" + Stream.Offset.ToString("x") + ", " + Stream.DecompressedSize + " bytes");
        }

        public override string ReadDescription(ImageData Image)
        {
            var Dir = Parse(Image);
            if (Dir == null)
                return null;

            return "D-Link DIR-600M (" + Dir.Streams.Length + " LZMA streams)";
        }
    }
}
