using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsMcuImage
{
    /// <summary>
    /// Raw (headerless) CPU firmware detector. Read-only, no children: it
    /// classifies ARM Cortex-M / ARM32 / AArch64 / RISC-V / MIPS / PowerPC / AVR
    /// firmware by its vector table or reset stub and reports load/entry/SP hints.
    /// </summary>
    public sealed class NyaFsCpuFirmwarePlugin : CompositeImagePlugin
    {
        public override string Description =>
            "Raw (headerless) CPU firmware detector. Read-only, no children: it classifies ARM Cortex-M / ARM32 / " +
            "AArch64 / RISC-V / MIPS / PowerPC / AVR firmware by its vector table or reset stub and reports " +
            "load/entry/SP hints.";

        public NyaFsCpuFirmwarePlugin() : base("image.cpu-firmware", "cpu-firmware")
        {
        }

        public override string DisplayName => "Raw CPU firmware (ARM/RISC-V/MIPS/PPC/AVR)";
        public override string[] Aliases => new[] { "cpu", "cpu-firmware", "baremetal", "firmware-arch" };
        public override DetectionCapabilities DetectCapabilities =>
            DetectionCapabilities.Magic | DetectionCapabilities.ExplicitFormat;

        // Low priority: weak heuristics must never shadow real containers/magic formats.
        public override int Priority => -10;

        public override bool SupportWrite => false;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private CpuFirmwareImage CacheImage;

        private CpuFirmwareImage Parse(ImageData Image)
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

                CpuFirmwareImage Parsed = null;
                try
                {
                    Parsed = CpuFirmwareImage.TryParse(Image);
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

        public override ContainedImage[] GetImages(ImageData Image) =>
            Array.Empty<ContainedImage>();

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("confidence", Firmware.Confidence);
            yield return new KeyValuePair<string, string>("arch", Firmware.Architecture);
            yield return new KeyValuePair<string, string>("family", Firmware.FamilyTag);
            yield return new KeyValuePair<string, string>("endian", Firmware.Endianness);

            if (Firmware.LoadAddress >= 0)
                yield return new KeyValuePair<string, string>("load", $"0x{Firmware.LoadAddress:x}");

            if (Firmware.EntryOffset >= 0)
            {
                if (Firmware.LoadAddress >= 0)
                    yield return new KeyValuePair<string, string>("entry", $"0x{Firmware.EntryPoint:x}");
                else
                    yield return new KeyValuePair<string, string>("entry-offset", $"0x{Firmware.EntryOffset:x}");
            }

            if (Firmware.HasStackPointer)
                yield return new KeyValuePair<string, string>("stack", $"0x{Firmware.StackPointer:x}");

            if (Firmware.Thumb)
                yield return new KeyValuePair<string, string>("thumb", "true");

            if (Firmware.Vectors > 0)
                yield return new KeyValuePair<string, string>("vectors", Firmware.Vectors.ToString());
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            var Sb = new StringBuilder();
            if (Firmware.IsWeak)
                Sb.Append("Candidate (weak heuristics): ");
            Sb.Append(Firmware.Cpu);
            if (!String.IsNullOrEmpty(Firmware.Family))
                Sb.Append(" (").Append(Firmware.Family).Append(')');

            if (Firmware.LoadAddress >= 0)
                Sb.Append($", load=0x{Firmware.LoadAddress:x}");
            if (Firmware.EntryOffset >= 0)
            {
                if (Firmware.LoadAddress >= 0)
                    Sb.Append($", entry=0x{Firmware.EntryPoint:x}");
                else
                    Sb.Append($", entry=+0x{Firmware.EntryOffset:x}");
            }
            if (Firmware.HasStackPointer)
                Sb.Append($", SP=0x{Firmware.StackPointer:x}");
            if (Firmware.Vectors > 0)
                Sb.Append($", {Firmware.Vectors} core vectors");

            return Sb.ToString();
        }
    }
}
