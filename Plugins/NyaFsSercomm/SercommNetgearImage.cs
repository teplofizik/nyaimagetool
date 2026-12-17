using NyaFs.ImageFormat;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace NyaFsSercomm
{
    /// <summary>
    /// Netgear/Sercomm factory image built by OpenWrt firmware-utils
    /// mksercommfw (512-byte "sErCoMm" header + ZIP archive).
    ///
    /// Header:
    ///   0x000  "sErCoMm" (7)
    ///   0x007  version [0,1,0,0]
    ///   0x00B  hwID ASCII[34]
    ///   0x02D  hwVer ASCII[10]
    ///   0x037  swVer BE32
    ///   0x03F  "sErCoMm" (7)
    ///   0x1FF  checksum byte (so that the whole image sums to 0 mod 256)
    ///
    /// The ZIP usually contains a raw flash image with a 71-byte Sercomm
    /// footer; uImage and SquashFS are located inside it. Read-only.
    /// </summary>
    public sealed class SercommNetgearImage
    {
        public const int HeaderSize = 512;
        public const int FooterSize = 71;
        public const int MaxImageSize = 512 * 1024 * 1024;
        private static readonly byte[] Magic = Encoding.ASCII.GetBytes("sErCoMm");

        public sealed class Partition
        {
            public readonly string Name;
            public readonly int Offset;
            public readonly int Size;
            public readonly ImageKind Kind;
            public readonly string Description;

            public Partition(string Name, int Offset, int Size, ImageKind Kind, string Description)
            {
                this.Name = Name;
                this.Offset = Offset;
                this.Size = Size;
                this.Kind = Kind;
                this.Description = Description;
            }
        }

        public readonly bool Correct;
        public readonly string HardwareId;
        public readonly string HardwareVersion;
        public readonly uint SoftwareVersion;
        public readonly string ArchiveName;
        public readonly byte[] Firmware;
        public readonly bool HasFooter;
        public readonly Partition[] Partitions;

        private SercommNetgearImage(string HardwareId, string HardwareVersion, uint SoftwareVersion,
            string ArchiveName, byte[] Firmware, bool HasFooter, Partition[] Partitions)
        {
            this.HardwareId = HardwareId;
            this.HardwareVersion = HardwareVersion;
            this.SoftwareVersion = SoftwareVersion;
            this.ArchiveName = ArchiveName;
            this.Firmware = Firmware;
            this.HasFooter = HasFooter;
            this.Partitions = Partitions;
            Correct = true;
        }

        public static bool Detect(ImageData Data) => TryParse(Data) != null;

        public static SercommNetgearImage TryParse(ImageData Data)
        {
            if ((Data == null) || (Data.Length < HeaderSize + 4) || (Data.Length > MaxImageSize))
                return null;

            var Header = Data.ReadArray(0, HeaderSize);
            if (!Match(Header, 0, Magic) || !Match(Header, 0x3F, Magic))
                return null;
            if ((Header[7] != 0) || (Header[8] != 1) || (Header[9] != 0) || (Header[10] != 0))
                return null;

            var Sum = 0;
            foreach (var Value in Header)
                Sum = (Sum + Value) & 0xFF;
            Sum = (Sum - Header[0x1FF]) & 0xFF;
            var Body = Data.ReadArray(HeaderSize, Data.Length - HeaderSize);
            foreach (var Value in Body)
                Sum = (Sum + Value) & 0xFF;
            if (((Sum + Header[0x1FF]) & 0xFF) != 0)
                return null;

            var HwId = ReadAscii(Header, 0x0B, 34);
            var HwVer = ReadAscii(Header, 0x2D, 10);
            var SwVer = ReadBe32(Header, 0x37);

            byte[] Firmware = null;
            string ArchiveName = null;
            try
            {
                using (var Stream = new MemoryStream(Body, false))
                using (var Zip = new ZipArchive(Stream, ZipArchiveMode.Read, false))
                {
                    foreach (var Entry in Zip.Entries)
                    {
                        if (Entry.Length <= 0)
                            continue;
                        ArchiveName = Entry.FullName;
                        using (var Input = Entry.Open())
                        using (var Memory = new MemoryStream())
                        {
                            Input.CopyTo(Memory);
                            Firmware = Memory.ToArray();
                        }
                        break;
                    }
                }
            }
            catch
            {
                return null;
            }
            if (Firmware == null)
                return null;

            var HasFooter = (Firmware.Length >= FooterSize) &&
                Match(Firmware, Firmware.Length - FooterSize + 6, Magic);
            var End = HasFooter ? Firmware.Length - FooterSize : Firmware.Length;
            var Parts = BuildPartitions(Firmware, End);
            return new SercommNetgearImage(HwId, HwVer, SwVer, ArchiveName, Firmware, HasFooter, Parts);
        }

        private static Partition[] BuildPartitions(byte[] Raw, int End)
        {
            var KernelOffset = FindUImage(Raw, End);
            var RootfsOffset = (KernelOffset >= 0) ? FindSquashFs(Raw, End, KernelOffset + 64) : FindSquashFs(Raw, End, 0);
            var Result = new List<Partition>();

            if ((KernelOffset >= 0) && (RootfsOffset > KernelOffset))
            {
                Result.Add(new Partition("kernel", KernelOffset, RootfsOffset - KernelOffset,
                    ImageKind.Kernel, "Sercomm inner uImage"));
                Result.Add(new Partition("rootfs", RootfsOffset, End - RootfsOffset,
                    ImageKind.Unknown, "Sercomm inner SquashFS rootfs"));
                return Result.ToArray();
            }

            if (RootfsOffset > 0)
            {
                Result.Add(new Partition("rootfs", RootfsOffset, End - RootfsOffset,
                    ImageKind.Unknown, "Sercomm inner SquashFS rootfs"));
                return Result.ToArray();
            }

            Result.Add(new Partition("firmware", 0, End, ImageKind.Unknown, "Sercomm inner firmware"));
            return Result.ToArray();
        }

        private static int FindUImage(byte[] Data, int End)
        {
            for (var I = 0; I + 64 <= End; I += 4)
            {
                if ((Data[I] == 0x27) && (Data[I + 1] == 0x05) &&
                    (Data[I + 2] == 0x19) && (Data[I + 3] == 0x56))
                {
                    var Size = ReadBe32(Data, I + 12);
                    if ((Size > 0) && (I + 64L + Size <= End))
                        return I;
                }
            }
            return -1;
        }

        private static int FindSquashFs(byte[] Data, int End, int Start)
        {
            for (var I = Math.Max(0, Start); I + 4 <= End; I++)
            {
                if ((Data[I] == (byte)'h' && Data[I + 1] == (byte)'s' && Data[I + 2] == (byte)'q' && Data[I + 3] == (byte)'s') ||
                    (Data[I] == (byte)'s' && Data[I + 1] == (byte)'q' && Data[I + 2] == (byte)'s' && Data[I + 3] == (byte)'h'))
                    return I;
            }
            return -1;
        }

        private static string ReadAscii(byte[] Data, int Offset, int Length)
        {
            var End = Math.Min(Data.Length, Offset + Length);
            var Builder = new StringBuilder();
            for (var I = Offset; I < End; I++)
            {
                var Value = Data[I];
                if (Value == 0)
                    break;
                Builder.Append((Value >= 0x20 && Value <= 0x7E) ? (char)Value : '?');
            }
            return Builder.ToString();
        }

        private static bool Match(byte[] Data, int Offset, byte[] Needle)
        {
            if ((Offset < 0) || (Offset + Needle.Length > Data.Length))
                return false;
            for (var I = 0; I < Needle.Length; I++)
                if (Data[Offset + I] != Needle[I])
                    return false;
            return true;
        }

        private static uint ReadBe32(byte[] Data, int Offset) =>
            ((uint)Data[Offset] << 24) | ((uint)Data[Offset + 1] << 16) |
            ((uint)Data[Offset + 2] << 8) | Data[Offset + 3];
    }
}
