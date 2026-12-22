using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsUboot
{
    /// <summary>NXP i.MX8QM/QXP HAB boot container (image.imx8, read-only).</summary>
    public sealed class NyaFsImx8ImagePlugin : CompositeImagePlugin
    {
        public override string Description => "NXP i.MX8QM/QXP HAB boot container (image.imx8, read-only).";

        public NyaFsImx8ImagePlugin() : base("image.imx8", "imx8")
        {
        }

        public override string DisplayName => "NXP i.MX8 HAB boot container";
        public override string[] Aliases => new[] { "imx8image", "imx8", "imx8-ahab", "imx8-container", "imx8qm", "imx8qx" };
        public override string[] Extensions => new[] { ".imx8" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 110;
        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private static Imx8Image Parse(ImageData Image)
        {
            if ((Image == null) || !Image.CanMaterialize || (Image.Length > Imx8Image.MaxParseSize))
                return null;
            try { return Imx8Image.TryParse(Image.Materialize()); }
            catch { return null; }
        }

        public override bool DetectImage(ImageData Image)
        {
            if ((Image == null) || (Image.Length < Imx8Image.HeaderMinSize) ||
                (Image.Length > Imx8Image.MaxParseSize))
                return false;
            try
            {
                var Prefix = Image.ReadArray(0, (int)Math.Min(Image.Length, 0x400));
                return Imx8Image.LooksLike(Prefix, Image.Length);
            }
            catch { return false; }
        }

        public override ContainedImage[] GetImages(ImageData Image)
        {
            var Img = Parse(Image);
            if (Img == null)
                return Array.Empty<ContainedImage>();
            var Result = new List<ContainedImage>();
            foreach (var Container in Img.Containers)
            {
                foreach (var Entry in Container.Images)
                {
                    if (Entry.Size == 0)
                        continue;
                    Result.Add(new ContainedImage(Entry.ImageName, ImageKind.Unknown, null,
                        Entry.AbsoluteOffset, Entry.Size, null, CompressionType.IH_COMP_NONE,
                        null, $"i.MX8 container {Container.Index} image {Entry.Index} ({Entry.Label}, " +
                        $"type={Entry.Type}, core={Entry.CoreId}, hash-sha{Entry.HashAlgorithm} " +
                        $"{(Entry.HashValid ? "ok" : "bad")})", null, false, Result.Count == 0,
                        Image.Window(Entry.AbsoluteOffset, Entry.Size, "")));
                }
            }
            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Img = Parse(Image);
            if (Img == null)
                yield break;
            yield return new KeyValuePair<string, string>("containers", Img.Containers.Count.ToString());
            foreach (var Container in Img.Containers)
            {
                yield return new KeyValuePair<string, string>($"container{Container.Index}",
                    $"version={Container.Version}, length={Container.Length}, offset=0x{Container.Offset:x}, " +
                    $"flags=0x{Container.Flags:x}, sw=0x{Container.SwVersion:x4}, fuse=0x{Container.FuseVersion:x2}, " +
                    $"images={Container.NumImages}, sigblk=0x{Container.SigBlkOffset:x}");
                foreach (var Entry in Container.Images)
                {
                    yield return new KeyValuePair<string, string>(
                        $"c{Container.Index}_i{Entry.Index}",
                        $"{Entry.Label}, type={Entry.Type}, core={Entry.CoreId}, offset=0x{Entry.Offset:x}, " +
                        $"abs=0x{Entry.AbsoluteOffset:x}, size=0x{Entry.Size:x}, dst=0x{Entry.Dst:x}, " +
                        $"entry=0x{Entry.Entry:x}, hab=0x{Entry.HabFlags:x8}, meta=0x{Entry.Meta:x8}, " +
                        $"hash=sha{Entry.HashAlgorithm}, hash-valid={(Entry.HashValid ? "true" : "false")}");
                }
            }
        }

        public override string ReadDescription(ImageData Image)
        {
            var Img = Parse(Image);
            if (Img == null)
                return null;
            int Count = 0;
            foreach (var Container in Img.Containers)
                Count += Container.Images.Count;
            return $"NXP i.MX8 boot container ({Img.Containers.Count} containers, {Count} images)";
        }
    }
}
