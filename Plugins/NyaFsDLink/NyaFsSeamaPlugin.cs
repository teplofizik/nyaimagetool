using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsDLink
{
    /// <summary>
    /// D-Link SEAMA firmware. Each record with an image is exposed as a child so
    /// the pipeline can detect LZMA/uboot/SquashFS inside. Read-only.
    /// </summary>
    public class NyaFsSeamaPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "D-Link SEAMA firmware. Each record with an image is exposed as a child so the pipeline can detect " +
            "LZMA/uboot/SquashFS inside. Read-only.";

        public NyaFsSeamaPlugin() : base("image.seama", "seama")
        {
        }

        public override string DisplayName => "SEAMA firmware";
        public override string[] Aliases => new[] { "dlink-seama" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 100;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private SeamaImage CacheImage;

        private SeamaImage Parse(ImageData Image)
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

                var Parsed = SeamaImage.TryParse(Image);

                CacheRaw = Raw;
                CacheSource = (Raw == null) ? Image : null;
                CacheOffset = Image.Offset;
                CacheLength = Image.Length;
                CacheImage = Parsed;

                return Parsed;
            }
        }

        public override bool DetectImage(ImageData Image) => SeamaImage.Detect(Image);

        public override ContainedImage[] GetImages(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return Array.Empty<ContainedImage>();

            var Result = new List<ContainedImage>();
            var Index = 0;

            foreach (var Record in Firmware.Records)
            {
                if ((Record.Image == null) || (Record.Image.Length == 0))
                    continue;

                Index++;
                var RootOffset = FindSquashFs(Record.Image);
                if (RootOffset > 0)
                {
                    var Kernel = new byte[RootOffset];
                    var Root = new byte[Record.Image.Length - RootOffset];
                    Buffer.BlockCopy(Record.Image, 0, Kernel, 0, Kernel.Length);
                    Buffer.BlockCopy(Record.Image, RootOffset, Root, 0, Root.Length);
                    Result.Add(new ContainedImage("kernel", ImageKind.Kernel, null,
                        -1, Kernel.Length, Kernel,
                        CompressionType.IH_COMP_NONE, null, "SEAMA kernel before rootfs", null,
                        false, false));
                    Result.Add(new ContainedImage("rootfs", ImageKind.Unknown, null,
                        -1, Root.Length, Root,
                        CompressionType.IH_COMP_NONE, null, "SEAMA rootfs", null,
                        false, false));
                    continue;
                }

                var Name = (Index == 1) ? "image" : "image" + Index;
                var Description = String.IsNullOrEmpty(Record.Metadata)
                    ? "SEAMA image"
                    : Record.Metadata;

                Result.Add(new ContainedImage(Name, ImageKind.Unknown, null,
                    -1, Record.Image.Length, Record.Image,
                    CompressionType.IH_COMP_NONE, null, Description, null,
                    false, false));
            }

            return Result.ToArray();
        }

        private static int FindSquashFs(byte[] Data)
        {
            for (var I = 4; I + 96 <= Data.Length; I++)
            {
                var Le = Data[I] == (byte)'h' && Data[I + 1] == (byte)'s' && Data[I + 2] == (byte)'q' && Data[I + 3] == (byte)'s';
                var Be = Data[I] == (byte)'s' && Data[I + 1] == (byte)'q' && Data[I + 2] == (byte)'s' && Data[I + 3] == (byte)'h';
                var BeLzma = Data[I] == (byte)'q' && Data[I + 1] == (byte)'s' && Data[I + 2] == (byte)'h' && Data[I + 3] == (byte)'s';
                var LeLzma = Data[I] == (byte)'s' && Data[I + 1] == (byte)'h' && Data[I + 2] == (byte)'s' && Data[I + 3] == (byte)'q';
                if (!Le && !Be && !BeLzma && !LeLzma)
                    continue;
                if (!LooksLikeSquashFs(Data, I, Be || BeLzma))
                    continue;
                return I;
            }
            return -1;
        }

        private static bool LooksLikeSquashFs(byte[] Data, int Offset, bool BigEndian)
        {
            if (Offset + 96 > Data.Length)
                return false;
            var Block = BigEndian ? ReadBe32(Data, Offset + 12) : ReadLe32(Data, Offset + 12);
            var Major = BigEndian ? ReadBe16(Data, Offset + 28) : ReadLe16(Data, Offset + 28);
            var Minor = BigEndian ? ReadBe16(Data, Offset + 30) : ReadLe16(Data, Offset + 30);
            if (Major == 4)
            {
                if ((Block < 4096) || (Block > 1048576) || ((Block & (Block - 1)) != 0))
                    return false;
                return (Minor == 0);
            }
            if ((Major >= 1) && (Major <= 3) && (Minor == 0))
            {
                var Used = BigEndian ? ReadBe32(Data, Offset + 8) : ReadLe32(Data, Offset + 8);
                return (Used >= 0x1000) && ((long)Offset + Used <= Data.Length);
            }
            return false;
        }

        private static ushort ReadBe16(byte[] Data, int Offset) => (ushort)((Data[Offset] << 8) | Data[Offset + 1]);
        private static ushort ReadLe16(byte[] Data, int Offset) => (ushort)(Data[Offset] | (Data[Offset + 1] << 8));
        private static uint ReadBe32(byte[] Data, int Offset) =>
            ((uint)Data[Offset] << 24) | ((uint)Data[Offset + 1] << 16) | ((uint)Data[Offset + 2] << 8) | Data[Offset + 3];
        private static uint ReadLe32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("records", Firmware.Records.Length.ToString());

            for (var I = 0; I < Firmware.Records.Length; I++)
            {
                var Record = Firmware.Records[I];
                yield return new KeyValuePair<string, string>("record" + (I + 1),
                    "meta='" + Record.Metadata + "', image=" + ((Record.Image != null) ? Record.Image.Length : 0) +
                    ((Record.Md5 != null) ? ", md5=" + Convert.ToHexString(Record.Md5).ToLowerInvariant() : ""));
            }
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            var Images = 0;
            foreach (var Record in Firmware.Records)
                if ((Record.Image != null) && (Record.Image.Length > 0))
                    Images++;

            return "SEAMA firmware (" + Images + " image" + ((Images == 1) ? "" : "s") + ")";
        }
    }
}
