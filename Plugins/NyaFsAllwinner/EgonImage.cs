using NyaFs.ImageFormat;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAllwinner
{
    /// <summary>
    /// Allwinner eGON boot image (`eGON.BT0`), the `full_img.fex` container used by
    /// LiveSuit/FEL. Starts with an ARM branch, then the eGON header at 0x04.
    /// The parser exposes `boot0`, the Android `boot` image, the SquashFS `rootfs`,
    /// the JFFS2 `data` partition and any JPEG splash images embedded in the tail.
    ///
    /// Format reference: linux-sunxi EGON docs and keowu/sjcam's eGON parser.
    /// Read-only.
    /// </summary>
    public sealed class EgonImage
    {
        public const int HeaderSize = 96;
        public const uint StampValue = 0x5F0A6C39;
        private static readonly byte[] Magic = Encoding.ASCII.GetBytes("eGON.BT0");
        private static readonly byte[] AndroidMagic = Encoding.ASCII.GetBytes("ANDROID!");
        private static readonly byte[] JpegMagic = { 0xFF, 0xD8, 0xFF };
        private static readonly byte[] SquashFsMagic = Encoding.ASCII.GetBytes("hsqs");
        private static readonly byte[] SquashFsMagicBe = Encoding.ASCII.GetBytes("sqsh");

        public sealed class Partition
        {
            public readonly string Name;
            public readonly long Offset;
            public readonly long Size;
            public readonly string Type;

            public Partition(string Name, long Offset, long Size, string Type)
            {
                this.Name = Name;
                this.Offset = Offset;
                this.Size = Size;
                this.Type = Type;
            }
        }

        public readonly bool Correct;
        public readonly ImageData Raw;
        public readonly uint Branch;
        public readonly uint Checksum;
        public readonly uint Boot0Length;
        public readonly Partition[] Partitions;

        private EgonImage(ImageData Raw, uint Branch, uint Checksum, uint Boot0Length,
            Partition[] Partitions)
        {
            this.Raw = Raw;
            this.Branch = Branch;
            this.Checksum = Checksum;
            this.Boot0Length = Boot0Length;
            this.Partitions = Partitions;
            Correct = true;
        }

        public static bool Detect(ImageData Data) => TryParse(Data) != null;

        public static EgonImage TryParse(ImageData Data)
        {
            if ((Data == null) || (Data.Length < HeaderSize) || (Data.Length < 20))
                return null;

            var Header = Data.ReadArray(0, HeaderSize);
            if (!StartsWith(Header, 4, Magic))
                return null;

            var Branch = ReadLe32(Header, 0);
            var Checksum = ReadLe32(Header, 0x0C);
            var Boot0Length = ReadLe32(Header, 0x10);
            if ((Boot0Length < HeaderSize) || (Boot0Length > Data.Length))
                return null;

            var Result = new List<Partition>();

            // Android boot image at one of the usual eGON offsets.
            long BootOffset = -1;
            foreach (var Candidate in new long[] { 0x40000, 0x20000, 0x8000 })
            {
                if ((Candidate + 0x40 <= Data.Length) &&
                    StartsWith(Data.ReadArray(Candidate, 8), 0, AndroidMagic))
                {
                    BootOffset = Candidate;
                    break;
                }
            }

            if (BootOffset >= 0)
            {
                var Size = GetAndroidBootSize(Data, BootOffset);
                if ((Size <= 0) || (BootOffset + Size > Data.Length))
                    Size = Math.Min(0x200000, Data.Length - BootOffset);
                Result.Add(new Partition("boot", BootOffset, Size, "android_boot"));
            }

            // SquashFS root filesystem.
            for (long Offset = 0x100000; Offset + 4 <= Math.Min(Data.Length, 0x800000L); Offset += 0x1000)
            {
                if (Offset + 0x60 > Data.Length)
                    break;

                var Head = Data.ReadArray(Offset, 4);
                var LittleEndian = StartsWith(Head, 0, SquashFsMagic);
                if (!LittleEndian && !StartsWith(Head, 0, SquashFsMagicBe))
                    continue;

                var Super = Data.ReadArray(Offset, 0x60);
                var BytesUsed = LittleEndian ? ReadLe64(Super, 0x28) : ReadBe64(Super, 0x28);
                var Size = (long)((BytesUsed + 0xFFF) & ~0xFFFUL);
                if ((Size <= 0) || (Offset + Size > Data.Length))
                    Size = Data.Length - Offset;
                Result.Add(new Partition("rootfs", Offset, Size, "squashfs"));
                break;
            }

            // JFFS2 data partition near the end of the 8 MiB flash.
            for (long Offset = 0x700000; Offset + 2 <= Math.Min(Data.Length, 0x800000L); Offset += 0x10000)
            {
                var Magic16 = ReadLe16(Data.ReadArray(Offset, 2), 0);
                if ((Magic16 != 0x1985) && (Magic16 != 0x8519))
                    continue;

                long End = Data.Length;
                foreach (var P in Result)
                    if ((P.Offset > Offset) && (P.Offset < End))
                        End = P.Offset;
                Result.Add(new Partition("data", Offset, End - Offset, "jffs2"));
                break;
            }

            // JPEG splash images in the tail.
            var Splash = 0;
            for (long Offset = 0x780000; Offset + 3 <= Math.Min(Data.Length, 0x800000L); Offset += 0x10000)
            {
                if (!StartsWith(Data.ReadArray(Offset, 3), 0, JpegMagic))
                    continue;

                var End = FindJpegEnd(Data, Offset);
                if ((End <= Offset) || (End > Data.Length))
                    continue;
                Splash++;
                Result.Add(new Partition("splash_" + Splash, Offset, End - Offset, "jpeg"));
            }

            Result.Sort((A, B) => A.Offset.CompareTo(B.Offset));
            return new EgonImage(Data, Branch, Checksum, Boot0Length, Result.ToArray());
        }

        private static long GetAndroidBootSize(ImageData Data, long Offset)
        {
            if (Offset + 0x40 > Data.Length)
                return 0;

            // Read the v2 header too (dtb_size lives at 0x670) when the file is long enough.
            var Available = Data.Length - Offset;
            var Header = Data.ReadArray(Offset, Math.Min(0x680L, Available));
            var Kernel = ReadLe32(Header, 8);
            var Ramdisk = ReadLe32(Header, 16);
            var Second = ReadLe32(Header, 24);
            var Page = ReadLe32(Header, 36);
            var Version = ReadLe32(Header, 40);
            if ((Page < 512) || (Page > 0x10000))
                Page = 2048;

            long Total = Page;
            Total += Align(Kernel, Page);
            Total += Align(Ramdisk, Page);
            Total += Align(Second, Page);

            // In v0/v1 offset 0x28 is not the dtb size (it is header_version for v1).
            if ((Version >= 2) && (Header.Length >= 0x674))
                Total += Align(ReadLe32(Header, 0x670), Page);

            return Total;
        }

        private static long Align(long Value, long Alignment) =>
            (Value + Alignment - 1) / Alignment * Alignment;

        private static long FindJpegEnd(ImageData Data, long Offset)
        {
            var Limit = Math.Min(Data.Length, Offset + 10 * 1024 * 1024L);
            const int Chunk = 64 * 1024;

            var Pos = Offset + 3;
            while (Pos + 1 < Limit)
            {
                var Buffer = Data.ReadArray(Pos, Math.Min(Chunk, Limit - Pos));
                for (var I = 0; I + 1 < Buffer.Length; I++)
                    if ((Buffer[I] == 0xFF) && (Buffer[I + 1] == 0xD9))
                        return Pos + I + 2;

                if (Buffer.Length < 2)
                    break;
                Pos += Buffer.Length - 1; // keep one byte so a split marker is still seen
            }
            return -1;
        }

        private static bool StartsWith(byte[] Data, int Offset, byte[] Needle)
        {
            if (Offset + Needle.Length > Data.Length)
                return false;
            for (var I = 0; I < Needle.Length; I++)
                if (Data[Offset + I] != Needle[I])
                    return false;
            return true;
        }

        private static ushort ReadLe16(byte[] Data, int Offset) =>
            (ushort)(Data[Offset] | (Data[Offset + 1] << 8));

        private static uint ReadLe32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));

        private static ulong ReadLe64(byte[] Data, int Offset) =>
            ReadLe32(Data, Offset) | ((ulong)ReadLe32(Data, Offset + 4) << 32);

        private static uint ReadBe32(byte[] Data, int Offset) =>
            (uint)((Data[Offset] << 24) | (Data[Offset + 1] << 16) | (Data[Offset + 2] << 8) | Data[Offset + 3]);

        private static ulong ReadBe64(byte[] Data, int Offset) =>
            ((ulong)ReadBe32(Data, Offset) << 32) | ReadBe32(Data, Offset + 4);
    }
}
