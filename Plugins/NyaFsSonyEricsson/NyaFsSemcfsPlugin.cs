using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsSonyEricsson
{
    /// <summary>
    /// Sony Ericsson semcfs (DB2020 FS image version 26). The raw segment image is
    /// normalized through its block maps and the FAT12/FAT16 partitions found in
    /// the result are exposed as children. Read-only.
    /// </summary>
    public sealed class NyaFsSemcfsPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "Sony Ericsson semcfs (DB2020 FS image version 26). The raw segment image is normalized through its block " +
            "maps and the FAT12/FAT16 partitions found in the result are exposed as children. Read-only.";

        public NyaFsSemcfsPlugin() : base("image.semcfs", "semcfs")
        {
        }

        public override string DisplayName => "Sony Ericsson semcfs filesystem";
        public override string[] Aliases => new[] { "semcfs", "se-semcfs", "se-fs", "sony-ericsson-fs" };
        public override int Priority => 110;

        public override bool SupportWrite => false;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private SemcfsImage CacheImage;

        private SemcfsImage Parse(ImageData Image)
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

                SemcfsImage Parsed = null;
                try
                {
                    if ((Image.Length >= 0x200) && (Image.Length <= SemcfsImage.MaxImageSize))
                        Parsed = SemcfsImage.TryParse(Image.Materialize());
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

        private SemcfsImage ParseBytes(byte[] Data)
        {
            if (Data == null)
                return null;

            lock (CacheLock)
            {
                if (ReferenceEquals(CacheRaw, Data))
                    return CacheImage;

                SemcfsImage Parsed = null;
                try
                {
                    Parsed = SemcfsImage.TryParse(Data);
                }
                catch
                {
                    Parsed = null;
                }

                CacheRaw = Data;
                CacheSource = null;
                CacheOffset = 0;
                CacheLength = Data.Length;
                CacheImage = Parsed;

                return Parsed;
            }
        }

        public override bool DetectImage(ImageData Image) => Parse(Image) != null;

        /// <summary>
        /// The default filesystem of a semcfs image is partition #1 (the phone root).
        /// Other partitions stay available as <see cref="GetImages"/> children.
        /// </summary>
        public override NyaFs.ImageFormat.Elements.Fs.Reader.Reader GetFilesystemReader(byte[] Data)
        {
            var Fs = ParseBytes(Data);
            if ((Fs == null) || (Fs.Partitions.Length == 0))
                return null;

            var Part = Fs.Partitions[0];
            foreach (var Candidate in Fs.Partitions)
            {
                if (Candidate.Primary)
                {
                    Part = Candidate;
                    break;
                }
            }

            byte[] Volume;
            if (Part.Volume != null)
            {
                Volume = Part.Volume;
            }
            else
            {
                Volume = new byte[Part.Size];
                Buffer.BlockCopy(Fs.Logical, (int)Part.BootOffset, Volume, 0, (int)Part.Size);
            }

            var Reader = new NyaFs.ImageFormat.Elements.Fs.Reader.BaseFsReader(
                NyaFs.ImageFormat.Types.FsType.Fat,
                new NyaFs.Filesystem.Fat.FatFsReader(Volume));

            // The segment is reached after the individual BABE blocks, some of which
            // may accidentally look like a filesystem (a theme tar). The real root
            // partition replaces the blob filesystem instead of merging into it.
            return new ReplaceFsReader(Reader);
        }

        private sealed class ReplaceFsReader : NyaFs.ImageFormat.Elements.Fs.Reader.Reader
        {
            private readonly NyaFs.ImageFormat.Elements.Fs.Reader.Reader Inner;

            public ReplaceFsReader(NyaFs.ImageFormat.Elements.Fs.Reader.Reader Inner)
            {
                this.Inner = Inner;
            }

            public override void ReadToFs(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Dst)
            {
                Dst.Fs.Root.Items.Clear();
                Inner.ReadToFs(Dst);
            }
        }

        public override ContainedImage[] GetImages(ImageData Image)
        {
            var Fs = Parse(Image);
            if (Fs == null)
                return Array.Empty<ContainedImage>();

            var Result = new List<ContainedImage>();
            foreach (var Part in Fs.Partitions)
            {
                var Content = (Part.Volume != null)
                    ? new ImageData(Part.Volume, "")
                    : new ImageData(Fs.Logical, Part.BootOffset, Part.Size, "");
                var Description = $"{Part.Type} partition #{Part.Index}" +
                    (String.IsNullOrEmpty(Part.Label) ? "" : $" ({Part.Label})") +
                    (Part.Volume != null ? $" block=0x{Part.LogicalBlock:x}" : $" @0x{Part.BootOffset:x}");

                Result.Add(new ContainedImage($"partition{Part.Index}", ImageKind.Filesystem, null,
                    Part.BootOffset, Part.Size, null,
                    CompressionType.IH_COMP_NONE, null,
                    Description, null,
                    false, Part.Primary, Content));
            }

            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Fs = Parse(Image);
            if (Fs == null)
                yield break;

            var Version = (Fs.Version == SemcfsImage.VersionDb3150)
                ? "DB3150 (0-based)"
                : Fs.Version.ToString();
            yield return new KeyValuePair<string, string>("version", Version);
            yield return new KeyValuePair<string, string>("segments", Fs.Segments.Length.ToString());
            yield return new KeyValuePair<string, string>("maps", Fs.MapCount.ToString());
            yield return new KeyValuePair<string, string>("logical-size", Fs.LogicalSize.ToString());
            yield return new KeyValuePair<string, string>("max-block", Fs.MaxLogicalBlock.ToString());
            yield return new KeyValuePair<string, string>("partitions", Fs.Partitions.Length.ToString());

            foreach (var Part in Fs.Partitions)
                yield return new KeyValuePair<string, string>($"partition{Part.Index}",
                    $"{Part.Type} @0x{Part.BootOffset:x} size={Part.Size}" +
                    (String.IsNullOrEmpty(Part.Label) ? "" : $" label={Part.Label}"));
        }
    }
}
