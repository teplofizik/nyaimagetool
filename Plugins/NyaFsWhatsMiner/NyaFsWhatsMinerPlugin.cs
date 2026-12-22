using System;
using System.Collections.Generic;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;

namespace NyaFsWhatsMiner
{
    /// <summary>
    /// MicroBT WhatsMiner all-in-one firmware package (`Whatsminer-M*x-all-*.bin`).
    /// Read-only: exposes the per-model payloads as opaque children.
    /// </summary>
    public class NyaFsWhatsMinerPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "MicroBT WhatsMiner all-in-one firmware package (`Whatsminer-M*x-all-*.bin`). Read-only: exposes the " +
            "per-model payloads as opaque children.";

        public NyaFsWhatsMinerPlugin() : base("image.whatsminer", "whatsminer")
        {
        }

        public override string DisplayName => "WhatsMiner firmware package";
        public override string[] Aliases => new[] { "wm", "wmbin", "microbt", "whatsminer-bin" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 100;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        public override bool DetectImage(ImageData Image) => WhatsMinerImage.Detect(Image);

        public override ContainedImage[] GetImages(ImageData Image)
        {
            var Package = WhatsMinerImage.TryParse(Image);
            if (Package == null)
                return Array.Empty<ContainedImage>();

            var Result = new List<ContainedImage>();
            foreach (var Payload in Package.Payloads)
            {
                Result.Add(new ContainedImage(
                    Payload.Name,
                    ImageKind.Unknown,
                    null,
                    Payload.Offset,
                    Payload.Size,
                    null,
                    CompressionType.IH_COMP_NONE,
                    null,
                    "WhatsMiner model payload",
                    null,
                    false,
                    false,
                    Image.Window(Payload.Offset, Payload.Size, ""),
                    -1));
            }

            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Package = WhatsMinerImage.TryParse(Image);
            if (Package == null)
                yield break;

            yield return new KeyValuePair<string, string>("packages", Package.Payloads.Length.ToString());
            yield return new KeyValuePair<string, string>("records", Package.RecordCount.ToString());
            yield return new KeyValuePair<string, string>("timestamp", Package.Timestamp.ToString());

            if (Package.Timestamp != 0)
                yield return new KeyValuePair<string, string>("date",
                    DateTimeOffset.FromUnixTimeSeconds(Package.Timestamp).ToString("yyyy-MM-dd"));
        }

        public override string ReadDescription(ImageData Image)
        {
            var Package = WhatsMinerImage.TryParse(Image);
            if (Package == null)
                return null;

            var Date = (Package.Timestamp != 0)
                ? ", " + DateTimeOffset.FromUnixTimeSeconds(Package.Timestamp).ToString("yyyy-MM-dd")
                : "";

            return "WhatsMiner firmware pack (" + Package.Payloads.Length + " payloads" + Date + ")";
        }
    }
}
