using NyaFs.ImageFormat;
using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace NyaFsDLink
{
    /// <summary>
    /// Hikvision digicap.dav firmware (HKWS, HK20 and HK20/HK30).
    ///
    /// The outer header and HKWS section headers are obfuscated with a 16-byte
    /// repeating XOR table. Old firmware (HKWS) is a single XOR layer with an
    /// inline file table; newer HK20/HK30 firmware adds an AES-256-ECB file
    /// table (and AES-256-ECB file payloads) protected by a platform key that is
    /// derived from a 32-byte platform seed. Public platform seeds are taken
    /// from the MIT-licensed hiktools project (MatrixEditor/hiktools).
    /// Reference: hiktools/fmod/{digicap,crypto,keys}.py.
    /// </summary>
    public sealed class HikvisionFirmwareImage
    {
        public static readonly byte[] KeyXor =
        {
            0xBA, 0xCD, 0xBC, 0xFE, 0xD6, 0xCA, 0xDD, 0xD3,
            0xBA, 0xB9, 0xA3, 0xAB, 0xBF, 0xCB, 0xB5, 0xBE
        };

        public sealed class FileEntry
        {
            public string Name;
            public long Offset;
            public long Size;
            public uint Checksum;
            public bool Encrypted;
            public string Section;
        }

        public sealed class SectionInfo
        {
            public string Kind;
            public long Offset;
            public long Size;
            public int FileCount;
            public string Platform;
            public bool Encrypted;
        }

        private sealed class PlatformKey
        {
            public string Name;
            public byte[] HeaderSeed;
            public byte[] FileSeed;
        }

        // Public platform seeds from MatrixEditor/hiktools (MIT), hiktools/fmod/keys.py.
        private static readonly PlatformKey[] PlatformKeys =
        {
            new PlatformKey
            {
                Name = "R6",
                HeaderSeed = Hex("b64ec50866c49b757f1b2726a3755f2252abdfe9fbbb151e247d0d806ae425db"),
                FileSeed = Hex("bddc070b81fc4e47d03a7ed04c5b58d072e7215d4ad4634754b2e5b68732bd37")
            },
            new PlatformKey
            {
                Name = "hikpack_id2",
                HeaderSeed = Hex("603c7268b77d53005f05544dec4b744396d903188e3d68bcb1a490fad9e88cc2"),
                FileSeed = Hex("234fc53e974aef14e6039d4ff08e2accebf0ea2c9135f91685295a781fe631d4")
            },
            new PlatformKey
            {
                Name = "E3S_h2",
                HeaderSeed = Hex("e5bf668f7d8cdb8d381fab7977bb72765d2d2ff2c9b4f71adec1f5743e42d08e"),
                FileSeed = Hex("918da7b326690e5271942d6ccd1cd6821dd925515e988dd40d9875f1dad0b13d")
            },
            new PlatformKey
            {
                Name = "E3S_alt",
                HeaderSeed = Hex("51e846d70b8e23dace1609463af2b2f14a2157409f4931bd50e440ff76a60a4d"),
                FileSeed = Hex("81ecaeb20c6f8de0fde3d4afb4ace90a9cb0e59d19d3b7b70034a4243cf39754")
            }
        };

        private static readonly byte[][] KnownFileNames =
        {
            Encoding.ASCII.GetBytes("hroot.img"),
            Encoding.ASCII.GetBytes("basebin"),
            Encoding.ASCII.GetBytes("WebUI"),
            Encoding.ASCII.GetBytes("webui"),
            Encoding.ASCII.GetBytes("LiteOS"),
            Encoding.ASCII.GetBytes("db.jffs2"),
            Encoding.ASCII.GetBytes("ipc_db"),
            Encoding.ASCII.GetBytes("_cfgUpgClass"),
            Encoding.ASCII.GetBytes("_cfgUpgSecPls"),
            Encoding.ASCII.GetBytes("dsp.img"),
            Encoding.ASCII.GetBytes("logo.img"),
            Encoding.ASCII.GetBytes("baseparam"),
            Encoding.ASCII.GetBytes("davinci"),
            Encoding.ASCII.GetBytes("uImage"),
            Encoding.ASCII.GetBytes("rootfs"),
            Encoding.ASCII.GetBytes("config"),
            Encoding.ASCII.GetBytes("kernel"),
            Encoding.ASCII.GetBytes("system.img"),
            Encoding.ASCII.GetBytes("user.img"),
            Encoding.ASCII.GetBytes("romfs"),
            Encoding.ASCII.GetBytes("cramfs"),
            Encoding.ASCII.GetBytes("digicap"),
            Encoding.ASCII.GetBytes("dvrboot"),
            Encoding.ASCII.GetBytes("hImage"),
            Encoding.ASCII.GetBytes("hModule")
        };

        public bool Correct { get; private set; }
        public string Layout { get; private set; }
        public bool Encrypted { get; private set; }
        public string Platform { get; private set; }
        public long ImageSize { get; private set; }
        public FileEntry[] Files { get; private set; }
        public SectionInfo[] Sections { get; private set; }
        public int OuterHeaderLength { get; private set; }
        public int InlineFileCount { get; private set; }
        private byte[] FileKey;

        private HikvisionFirmwareImage()
        {
            Correct = true;
            Files = Array.Empty<FileEntry>();
            Sections = Array.Empty<SectionInfo>();
            Layout = "";
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static HikvisionFirmwareImage TryParse(byte[] Data) =>
            (Data == null) ? null : TryParse(new ImageData(Data));

        public static HikvisionFirmwareImage TryParse(ImageData Image)
        {
            if (Image == null || Image.Length < 0x40)
                return null;

            try
            {
                byte[] Head = ReadDecoded(Image, 0, 0x40);
                if (HasMagic(Head, "SWKH"))
                    return ParseHkws(Image);
                if (HasMagic(Head, "02KH"))
                    return ParseHk20(Image);
                return null;
            }
            catch
            {
                return null;
            }
        }

        private static HikvisionFirmwareImage ParseHkws(ImageData Image)
        {
            var Sec = ParseSwkhSection(Image, 0, out var Info);
            if (Sec == null || Sec.Count == 0)
                return null;

            var Result = new HikvisionFirmwareImage
            {
                Layout = "HKWS",
                ImageSize = Image.Length,
                Files = Sec.ToArray(),
                Sections = new[] { Info }
            };
            return Result;
        }

        private static HikvisionFirmwareImage ParseHk20(ImageData Image)
        {
            byte[] Head = ReadDecoded(Image, 0, 0x20);
            uint HeaderLen = Le32(Head, 8);
            uint InlineFiles = Le32(Head, 12);
            uint SectionCount = Le32(Head, 0x14);
            if (HeaderLen < 0x20 || HeaderLen > Image.Length || HeaderLen > (16u << 20) || SectionCount > 64 || InlineFiles > 4096)
                return null;

            var Files = new List<FileEntry>();
            var Sections = new List<SectionInfo>();
            bool Encrypted = false;
            string Platform = null;
            byte[] FileKey = null;

            if (InlineFiles > 0)
            {
                if ((long)0x40 + (long)InlineFiles * 44 > HeaderLen)
                    return null;
                byte[] Header = ReadDecoded(Image, 0, (int)HeaderLen);
                for (int I = 0; I < InlineFiles; I++)
                {
                    var Entry = ParseEntry(Header, 0x40 + I * 44, 0, HeaderLen, Image.Length, "HK20", false);
                    if (Entry == null)
                        return null;
                    Files.Add(Entry);
                }
            }

            long Cur = HeaderLen;
            for (int I = 0; I < SectionCount; I++)
            {
                if (Cur + 0x10 > Image.Length)
                {
                    if (I == 0 && Files.Count == 0)
                        return null;
                    break;
                }

                byte[] SecHead = ReadDecoded(Image, Cur, 0x10);
                if (HasMagic(SecHead, "SWKH"))
                {
                    var SecFiles = ParseSwkhSection(Image, Cur, out var Info);
                    if (SecFiles == null || SecFiles.Count == 0)
                    {
                        if (I == 0 && Files.Count == 0)
                            return null;
                        break;
                    }
                    Files.AddRange(SecFiles);
                    Sections.Add(Info);
                    if (Info.Size <= 0 || Cur + Info.Size <= Cur)
                        break;
                    Cur += Info.Size;
                }
                else if (HasMagic(SecHead, "03KH"))
                {
                    uint BodySize = Le32(SecHead, 8);
                    if (BodySize == 0 || BodySize > (64u << 20) || Cur + 16L + BodySize > Image.Length)
                    {
                        if (I == 0 && Files.Count == 0)
                            return null;
                        break;
                    }

                    byte[] Body = Image.ReadArray(Cur + 16, BodySize);
                    string FoundPlatform = null;
                    byte[] FoundKey = null;
                    List<FileEntry> FoundFiles = null;
                    foreach (var Key in PlatformKeys)
                    {
                        byte[] Plain = AesEcbDecryptPadded(Body, GenAesKey(Key.HeaderSeed));
                        if (!ContainsKnownName(Plain))
                            continue;
                        var Entries = ParseHk30Entries(Plain, Cur, 16L + BodySize, Image.Length);
                        if (Entries.Count == 0)
                            continue;
                        FoundPlatform = Key.Name;
                        FoundKey = GenAesKey(Key.FileSeed);
                        FoundFiles = Entries;
                        break;
                    }

                    Encrypted = true;
                    if (FoundPlatform == null)
                    {
                        Sections.Add(new SectionInfo
                        {
                            Kind = "HK30",
                            Offset = Cur,
                            Size = 16 + (long)BodySize,
                            FileCount = 0,
                            Platform = null,
                            Encrypted = true
                        });
                        break;
                    }

                    Platform = FoundPlatform;
                    FileKey = FoundKey;
                    long SecEnd = Cur + 16 + (long)BodySize;
                    foreach (var Entry in FoundFiles)
                    {
                        Entry.Section = "HK30";
                        Entry.Encrypted = true;
                        Files.Add(Entry);
                        if (Entry.Offset + Entry.Size > SecEnd)
                            SecEnd = Entry.Offset + Entry.Size;
                    }
                    Sections.Add(new SectionInfo
                    {
                        Kind = "HK30",
                        Offset = Cur,
                        Size = SecEnd - Cur,
                        FileCount = FoundFiles.Count,
                        Platform = FoundPlatform,
                        Encrypted = true
                    });
                    Cur = SecEnd;
                }
                else
                {
                    if (I == 0 && Files.Count == 0)
                        return null;
                    break;
                }
            }

            if (Files.Count == 0 && Sections.Count == 0)
                return null;

            var Kinds = new List<string>();
            foreach (var Sec in Sections)
            {
                if (!Kinds.Contains(Sec.Kind))
                    Kinds.Add(Sec.Kind);
            }
            string Layout = (Kinds.Count == 0) ? "HK20" : "HK20+" + String.Join("+", Kinds);

            var Result = new HikvisionFirmwareImage
            {
                Layout = Layout,
                ImageSize = Image.Length,
                Encrypted = Encrypted,
                Platform = Platform,
                OuterHeaderLength = (int)HeaderLen,
                InlineFileCount = (int)InlineFiles,
                Files = Files.ToArray(),
                Sections = Sections.ToArray()
            };
            Result.FileKey = FileKey;
            return Result;
        }

        private static List<FileEntry> ParseSwkhSection(ImageData Image, long Base, out SectionInfo Info)
        {
            Info = null;
            long Remaining = Image.Length - Base;
            if (Base < 0 || Remaining < 0x40)
                return null;

            byte[] Head = ReadDecoded(Image, Base, 0x40);
            if (!HasMagic(Head, "SWKH"))
                return null;

            uint HeaderLen = Le32(Head, 8);
            uint FileCount = Le32(Head, 12);
            if (HeaderLen < 0x40 || HeaderLen > Remaining || HeaderLen > (16u << 20))
                return null;
            if (FileCount == 0 || FileCount > 4096 || (long)0x40 + (long)FileCount * 44 > HeaderLen)
                return null;

            byte[] Header = ReadDecoded(Image, Base, (int)HeaderLen);
            var Files = new List<FileEntry>();
            long End = Base + HeaderLen;
            for (int I = 0; I < FileCount; I++)
            {
                var Entry = ParseEntry(Header, 0x40 + I * 44, Base, HeaderLen, Image.Length, "HKWS", false);
                if (Entry == null)
                    return null;
                Files.Add(Entry);
                if (Entry.Offset + Entry.Size > End)
                    End = Entry.Offset + Entry.Size;
            }

            Info = new SectionInfo
            {
                Kind = "HKWS",
                Offset = Base,
                Size = End - Base,
                FileCount = Files.Count,
                Encrypted = false
            };
            return Files;
        }

        private static FileEntry ParseEntry(byte[] Header, int Pos, long Base, uint HeaderLen, long ImageLength, string Section, bool Encrypted)
        {
            string Name = DecodeName(Header, Pos, 32);
            if (Name == null)
                return null;

            uint RelOffset = Le32(Header, Pos + 32);
            uint Length = Le32(Header, Pos + 36);
            uint Checksum = Le32(Header, Pos + 40);
            if (RelOffset < HeaderLen)
                return null;
            if ((long)RelOffset + Length > ImageLength - Base)
                return null;
            if (Length > Int32.MaxValue)
                return null;

            return new FileEntry
            {
                Name = Name,
                Offset = Base + RelOffset,
                Size = Length,
                Checksum = Checksum,
                Encrypted = Encrypted,
                Section = Section
            };
        }

        private static List<FileEntry> ParseHk30Entries(byte[] Plain, long SectionBase, long MinRelativeOffset, long ImageLength)
        {
            var Result = new List<FileEntry>();
            for (int Off = 0xF0; Off + 0x2C <= Plain.Length; Off += 0x40)
            {
                string Name = DecodeName(Plain, Off, 32);
                if (Name == null)
                    continue;

                uint RelOffset = Le32(Plain, Off + 32);
                uint Length = Le32(Plain, Off + 36);
                uint Checksum = Le32(Plain, Off + 40);
                if (RelOffset < MinRelativeOffset)
                    continue;
                long Absolute = SectionBase + RelOffset;
                if (Absolute + Length > ImageLength)
                    continue;
                if (Length > Int32.MaxValue)
                    continue;

                Result.Add(new FileEntry
                {
                    Name = Name,
                    Offset = Absolute,
                    Size = Length,
                    Checksum = Checksum,
                    Encrypted = true,
                    Section = "HK30"
                });
            }
            return Result;
        }

        public byte[] DecryptPayload(FileEntry Entry, byte[] Ciphertext)
        {
            if (Entry == null || !Entry.Encrypted)
                return Ciphertext;
            if (FileKey == null)
                return null;
            return AesEcbDecryptPadded(Ciphertext, FileKey, Entry.Size);
        }

        public static byte[] GenAesKey(byte[] Seed)
        {
            if (Seed == null || Seed.Length != 32)
                throw new ArgumentException("Platform seed must be exactly 32 bytes");
            var Result = new byte[32];
            for (int I = 0; I < 32; I++)
            {
                int Ch = Seed[I];
                int V = (((I * I) & 0xFF) + ((Ch * Ch) & 0xFF) + ((Ch % 32) & 0xFF) + ((Ch * 32 * I) & 0xFF)) & 0xFF;
                Result[I] = (byte)((V ^ Ch) & 0xFF);
            }
            return Result;
        }

        public static byte[] AesEcbDecryptPadded(byte[] Data, byte[] Key, long Truncate = -1)
        {
            if (Data == null || Data.Length == 0)
                return Array.Empty<byte>();

            int PaddedLength = (Data.Length + 15) & ~15;
            byte[] Input = Data;
            if (PaddedLength != Data.Length)
            {
                Input = new byte[PaddedLength];
                Buffer.BlockCopy(Data, 0, Input, 0, Data.Length);
            }

            byte[] Plain;
            using (var Cipher = Aes.Create())
            {
                Cipher.KeySize = 256;
                Cipher.Mode = CipherMode.ECB;
                Cipher.Padding = PaddingMode.None;
                Cipher.Key = Key;
                using (var Decryptor = Cipher.CreateDecryptor())
                    Plain = Decryptor.TransformFinalBlock(Input, 0, Input.Length);
            }

            if (Truncate >= 0)
            {
                int Wanted = (int)Math.Min(Truncate, Plain.Length);
                if (Wanted == 0)
                    return Array.Empty<byte>();
                if (Wanted != Plain.Length)
                {
                    var Trimmed = new byte[Wanted];
                    Buffer.BlockCopy(Plain, 0, Trimmed, 0, Wanted);
                    return Trimmed;
                }
            }
            return Plain;
        }

        private static byte[] ReadDecoded(ImageData Image, long Offset, int Length)
        {
            byte[] Data = Image.ReadArray(Offset, Length);
            for (int I = 0; I < Data.Length; I++)
                Data[I] ^= KeyXor[(I + (I >> 4)) & 0xF];
            return Data;
        }

        private static bool HasMagic(byte[] Data, string Magic)
        {
            if (Data == null || Data.Length < 4)
                return false;
            for (int I = 0; I < 4; I++)
            {
                if (Data[I] != (byte)Magic[I])
                    return false;
            }
            return true;
        }

        private static string DecodeName(byte[] Data, int Offset, int MaxLength)
        {
            int Length = 0;
            while (Length < MaxLength && Data[Offset + Length] != 0)
                Length++;
            if (Length == 0)
                return null;
            for (int I = 0; I < Length; I++)
            {
                byte B = Data[Offset + I];
                if (B < 0x20 || B > 0x7E)
                    return null;
            }
            return Encoding.ASCII.GetString(Data, Offset, Length);
        }

        private static bool ContainsKnownName(byte[] Data)
        {
            foreach (var Needle in KnownFileNames)
            {
                if (IndexOf(Data, Needle) >= 0)
                    return true;
            }
            return false;
        }

        private static int IndexOf(byte[] Data, byte[] Needle)
        {
            if (Needle.Length == 0 || Data.Length < Needle.Length)
                return -1;
            int Limit = Data.Length - Needle.Length;
            for (int I = 0; I <= Limit; I++)
            {
                if (Data[I] != Needle[0])
                    continue;
                int J = 1;
                while (J < Needle.Length && Data[I + J] == Needle[J])
                    J++;
                if (J == Needle.Length)
                    return I;
            }
            return -1;
        }

        private static uint Le32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));

        private static byte[] Hex(string Value)
        {
            var Result = new byte[Value.Length / 2];
            for (int I = 0; I < Result.Length; I++)
                Result[I] = Convert.ToByte(Value.Substring(I * 2, 2), 16);
            return Result;
        }
    }
}
