using NyaFs.ImageFormat;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace NyaFsGoldshell
{
    /// <summary>
    /// Goldshell firmware containers:
    ///  - `.cpb`: 512-byte header (file name + gzip length at 0x80), gzip tar
    ///    with `firmware.ius` + `firmware.ius.sig`, then a signature trailer;
    ///  - `.ius`: `+ius` header (version string, 16-byte section records at
    ///    0x20) with sections at `(flags &amp; 0xFFFFFF) * 512`; sections are
    ///    `+isi` bootloader wrappers (`uboot0`), legacy uImage kernels/ramdisks,
    ///    SquashFS rootfs or boot scripts.
    /// </summary>
    public sealed class GoldshellFirmwareImage
    {
        public enum FormatKind { Cpb, Ius }

        public sealed class Section
        {
            public string Name;
            public string Kind;
            public long Offset;
            public long Size;
            public string Description;
        }

        public sealed class TarEntry
        {
            public string Name;
            public byte[] Data;
        }

        public bool Correct { get; private set; }
        public FormatKind Kind { get; private set; }
        public string FileName { get; private set; }
        public long GzipSize { get; private set; }
        public long TrailerSize { get; private set; }
        public string Version { get; private set; }
        public Section[] Sections { get; private set; }

        private GoldshellFirmwareImage()
        {
            Correct = true;
            Sections = Array.Empty<Section>();
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static GoldshellFirmwareImage TryParse(byte[] Data) =>
            (Data == null) ? null : TryParse(new ImageData(Data));

        public static GoldshellFirmwareImage TryParse(ImageData Image)
        {
            if (Image == null || Image.Length < 0x20)
                return null;

            try
            {
                byte[] First = Image.ReadArray(0, 4);
                if (Match(First, 0, "+ius"))
                    return ParseIus(Image);

                if (Image.Length >= 0x204)
                {
                    byte[] Head = Image.ReadArray(0, 0x204);
                    if (Head[0x200] == 0x1F && Head[0x201] == 0x8B && Head[0x202] == 0x08)
                    {
                        uint Gzip = Le32(Head, 0x80);
                        if (Gzip > 0 && 0x200L + Gzip <= Image.Length)
                        {
                            string Name = DecodeName(Head, 0, 128);
                            if (!String.IsNullOrEmpty(Name))
                            {
                                return new GoldshellFirmwareImage
                                {
                                    Kind = FormatKind.Cpb,
                                    FileName = Name,
                                    GzipSize = Gzip,
                                    TrailerSize = Image.Length - 0x200L - Gzip
                                };
                            }
                        }
                    }
                }
                return null;
            }
            catch
            {
                return null;
            }
        }

        private static GoldshellFirmwareImage ParseIus(ImageData Image)
        {
            byte[] Head = Image.ReadArray(0, 0x20);
            if (!Match(Head, 0, "+ius"))
                return null;

            uint Count = Le32(Head, 0x1C);
            if (Count == 0 || Count > 64 || 0x20L + Count * 16L > Image.Length)
                return null;

            byte[] Table = Image.ReadArray(0, 0x20 + (int)Count * 16);
            string Version = DecodeName(Table, 0x10, 8) ?? "";
            var Sections = new List<Section>();
            for (var I = 0; I < Count; I++)
            {
                int Pos = 0x20 + I * 16;
                uint Flags = Le32(Table, Pos);
                uint Extra = Le32(Table, Pos + 8);
                uint Size = Le32(Table, Pos + 12);
                long Offset = (Flags & 0x00FFFFFFu) * 0x200L;
                if (Size == 0 || Offset < 0x200 || Offset + Size > Image.Length)
                    continue;

                int SniffLen = (int)Math.Min(Size, 0x100L);
                byte[] Sniff = Image.ReadArray(Offset, SniffLen);
                string BaseName = "section" + I;
                string SectionKind = "raw";
                long ContentOffset = Offset;
                long ContentSize = Size;
                string Description = $"Goldshell IUS section {I}";

                if (SniffLen >= 0x80 && Match(Sniff, 0, "+isi") && Size >= 0x200)
                {
                    string IsiName = DecodeName(Sniff, 0x40, 64);
                    BaseName = String.IsNullOrEmpty(IsiName) ? "uboot" : IsiName;
                    SectionKind = "isi";
                    ContentOffset = Offset + 0x200;
                    ContentSize = Size - 0x200;
                    Description = $"Goldshell +isi bootloader '{BaseName}' ({ContentSize} bytes)";
                }
                else if (SniffLen >= 64 && Sniff[0] == 0x27 && Sniff[1] == 0x05 && Sniff[2] == 0x19 && Sniff[3] == 0x56)
                {
                    int Type = Sniff[30];
                    string UName = DecodeName(Sniff, 32, 32) ?? "";
                    BaseName = (Type == 2) ? "kernel" : ((Type == 3) ? "ramdisk" : "uImage");
                    SectionKind = "uImage";
                    Description = $"Goldshell uImage section {I} (type {Type}, '{UName}', {Size} bytes)";
                }
                else if (SniffLen >= 4 && ((Sniff[0] == 'h' && Sniff[1] == 's' && Sniff[2] == 'q' && Sniff[3] == 's') ||
                                          (Sniff[0] == 's' && Sniff[1] == 'q' && Sniff[2] == 's' && Sniff[3] == 'h')))
                {
                    BaseName = "rootfs.squashfs";
                    SectionKind = "squashfs";
                    Description = $"Goldshell SquashFS rootfs section {I} ({Size} bytes)";
                }
                else if (LooksLikeScript(Sniff))
                {
                    BaseName = "boot.script";
                    SectionKind = "script";
                    Description = $"Goldshell boot configuration script section {I} ({Size} bytes)";
                }
                else
                {
                    BaseName = "section" + I;
                    Description = $"Goldshell raw section {I} (flags 0x{Flags:x8}, extra 0x{Extra:x8}, {Size} bytes)";
                }

                Sections.Add(new Section
                {
                    Name = BaseName,
                    Kind = SectionKind,
                    Offset = ContentOffset,
                    Size = ContentSize,
                    Description = Description
                });
            }

            if (Sections.Count == 0)
                return null;

            return new GoldshellFirmwareImage
            {
                Kind = FormatKind.Ius,
                Version = Version,
                Sections = Sections.ToArray()
            };
        }

        public List<TarEntry> ReadCpbTar(ImageData Image)
        {
            var Result = new List<TarEntry>();
            if (Kind != FormatKind.Cpb || GzipSize <= 0 || GzipSize > Int32.MaxValue)
                return Result;

            byte[] Compressed = Image.ReadArray(0x200, (int)GzipSize);
            using (var Input = new MemoryStream(Compressed, false))
            using (var Gz = new GZipStream(Input, CompressionMode.Decompress))
            using (var Output = new MemoryStream())
            {
                Gz.CopyTo(Output);
                byte[] Tar = Output.ToArray();
                int Pos = 0;
                while (Pos + 512 <= Tar.Length)
                {
                    bool Zero = true;
                    for (var I = 0; I < 512; I++)
                    {
                        if (Tar[Pos + I] != 0)
                        {
                            Zero = false;
                            break;
                        }
                    }
                    if (Zero)
                        break;

                    string Name = DecodeTarName(Tar, Pos, 100);
                    string Prefix = DecodeTarName(Tar, Pos + 345, 155);
                    if (!String.IsNullOrEmpty(Prefix))
                        Name = Prefix.TrimEnd('/') + "/" + Name;
                    string SizeText = Encoding.ASCII.GetString(Tar, Pos + 124, 12).Trim('\0', ' ');
                    long Size = 0;
                    if (!String.IsNullOrEmpty(SizeText))
                    {
                        try { Size = Convert.ToInt64(SizeText, 8); }
                        catch { Size = 0; }
                    }
                    char Type = (char)Tar[Pos + 156];
                    int DataPos = Pos + 512;
                    if ((Type == '0' || Type == '\0' || Type == '7') && Size > 0 && DataPos + Size <= Tar.Length)
                    {
                        var Data = new byte[(int)Size];
                        Buffer.BlockCopy(Tar, DataPos, Data, 0, (int)Size);
                        Result.Add(new TarEntry
                        {
                            Name = Name.TrimStart('.', '/').Replace('\\', '/'),
                            Data = Data
                        });
                    }
                    long Next = DataPos + ((Size + 511) / 512) * 512;
                    if (Next <= Pos)
                        break;
                    Pos = (int)Next;
                    if (Pos < 0 || Pos > Tar.Length)
                        break;
                }
            }
            return Result;
        }

        private static bool LooksLikeScript(byte[] Data)
        {
            if (Data == null || Data.Length < 8)
                return false;
            int Printable = 0;
            int Limit = Math.Min(Data.Length, 64);
            for (var I = 0; I < Limit; I++)
            {
                byte B = Data[I];
                if (B == 0)
                    break;
                if ((B >= 0x20 && B < 0x7F) || B == '\n' || B == '\r' || B == '\t')
                    Printable++;
                else
                    return false;
            }
            if (Printable < 8)
                return false;
            string Text = Encoding.ASCII.GetString(Data, 0, Limit);
            return Text.StartsWith("items.", StringComparison.Ordinal) ||
                   Text.StartsWith("#!", StringComparison.Ordinal) ||
                   Text.IndexOf('\n') >= 0;
        }

        private static string DecodeName(byte[] Data, int Offset, int MaxLength)
        {
            int Len = 0;
            while (Len < MaxLength && Offset + Len < Data.Length && Data[Offset + Len] != 0)
                Len++;
            if (Len == 0)
                return null;
            for (var I = 0; I < Len; I++)
            {
                byte B = Data[Offset + I];
                if (B < 0x20 || B > 0x7E)
                    return null;
            }
            return Encoding.ASCII.GetString(Data, Offset, Len);
        }

        private static string DecodeTarName(byte[] Data, int Offset, int MaxLength)
        {
            int Len = 0;
            while (Len < MaxLength && Offset + Len < Data.Length && Data[Offset + Len] != 0)
                Len++;
            return Encoding.UTF8.GetString(Data, Offset, Len).Trim();
        }

        private static bool Match(byte[] Data, int Offset, string Value)
        {
            if (Data == null || Offset < 0 || Offset + Value.Length > Data.Length)
                return false;
            for (var I = 0; I < Value.Length; I++)
                if (Data[Offset + I] != (byte)Value[I])
                    return false;
            return true;
        }

        private static uint Le32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));
    }
}
