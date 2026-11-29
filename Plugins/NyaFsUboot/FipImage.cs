using NyaFs.ImageFormat;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsUboot
{
    /// <summary>One image recorded in the FIP table of contents.</summary>
    public class FipEntry
    {
        public int Index;
        public string Name;
        public string Uuid;
        public long Offset;
        public long Size;
        public ulong Flags;
        public byte[] Data;
        public string Description;
    }

    /// <summary>
    /// ARM Trusted Firmware FIP (Firmware Image Package), also used by CVITEK CV1835.
    /// Layout: fip_toc_header_t (0x10) followed by fip_toc_entry_t[] (0x28 each); the
    /// zero UUID terminates the table. Payloads are addressed by absolute file offsets.
    /// Reference: include/tools_share/firmware_image_package.h from ARM Trusted Firmware.
    /// </summary>
    public class FipImage
    {
        public const uint TocHeaderName = 0xAA640001;
        public const uint TocSerialNumber = 0x12345678;
        public const int HeaderSize = 0x10;
        public const int EntrySize = 0x28;

        private const int MaxEntries = 256;
        private const int MaxFipSize = 256 * 1024 * 1024;

        private static readonly Dictionary<string, string> Uuids = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { "5ff9ec0b-4d22-3e4d-a544-c39d81c73f0a", "bl2" },
            { "9766fd3d-89be-e849-ae5d-78a140608213", "scp-bl2" },
            { "47d4086d-4cfe-9846-9b95-2950cbbd5a00", "bl31" },
            { "05d0e189-53dc-1347-8d2b-500a4b7a3e38", "bl32" },
            { "0b70c29b-2a5a-7840-9f65-0a5682738288", "bl32-extra1" },
            { "8ea87bb1-cfa2-3f4d-85fd-e7bba50220d9", "bl32-extra2" },
            { "d6d0eea7-fcea-d54b-9782-9934f234b6e4", "bl33" },
            { "08b8f1d9-c9cf-9349-a962-6fbc6b7265cc", "hw-config" },
            { "6c0458ff-af6b-7d4f-82ed-aa27bc69bfd2", "tb-fw-config" },
            { "9979814b-0376-fb46-8c8e-8d267f7859e0", "soc-fw-config" },
            { "26257c1a-dbc6-7f47-8d96-c4c4b0248021", "tos-fw-config" },
            { "28da9815-93e8-7e44-ac66-1aaf801550f9", "nt-fw-config" },
            { "5807e16a-8459-47be-8ed5-648e8ddab0e0", "fw-config" },
            { "862d1d72-f860-e411-920b-8be762160f24", "rot-key-cert" },
            { "827ee890-f860-e411-a1b4-777a21b4f94c", "trusted-key-cert" },
            { "1c67873d-5f63-e411-978d-27c0c7148abd", "non-trusted-world-key-cert" },
            { "024221a1-f860-e411-8d9b-f33c0e15a014", "scp-fw-key-cert" },
            { "8ab8becc-f960-e411-9ad0-eb4822d8dcf8", "soc-fw-key-cert" },
            { "9477d603-fb60-e411-85dd-b7105b8cee04", "trusted-os-fw-key-cert" },
            { "8ad5832a-fb60-e411-8aaf-df30bbc49859", "non-trusted-fw-key-cert" },
            { "d6e269ea-5d63-e411-8d8c-9fbabe9956a5", "trusted-boot-fw-cert" },
            { "44be6f04-5e63-e411-b28b-73d8eaae9656", "scp-fw-content-cert" },
            { "e2b20c20-5e63-e411-9ce8-abccf92bb666", "soc-fw-content-cert" },
            { "a49f4411-5e63-e411-8728-3f05722af33d", "trusted-os-fw-content-cert" },
            { "8ec4c1f3-5d63-e411-a7a9-87ee40b23fa7", "non-trusted-fw-content-cert" },
            { "776dfd44-8697-4c3b-91eb-c13e025a2a6f", "sip-secure-partition-content-cert" },
            { "ddcbbf4a-cad6-11ea-87d0-0242ac130003", "plat-secure-partition-content-cert" },
            { "60b3eb37-c1e5-ea41-9df3-19eda11f6801", "bl2u" },
            { "65922703-2f74-e644-8dff-579ac1ff0610", "scp-bl2u" },
            { "4f511d11-2be5-4e49-b4c5-83c2f715840a", "ns-bl2u" },
            { "71408ab2-18d6-874c-8b2e-c6dccd50f096", "fwu-cert" },
            { "36d83d85-761d-4daf-96f1-cd99d6569b00", "cca-content-cert" },
            { "52222d31-820f-494d-8bbc-ea6825d3c35a", "core-swd-key-cert" },
            { "d43cd902-5b9f-412e-8ac6-92b6d18be60d", "plat-key-cert" },
            { "6c0762a6-12f2-4b56-92cb-ba8f633606d9", "realm-monitor" }
        };

        public bool Correct { get; private set; }
        public string Error { get; private set; }
        public uint SerialNumber { get; private set; }
        public ulong HeaderFlags { get; private set; }
        public List<FipEntry> Entries { get; } = new List<FipEntry>();

        public FipImage(byte[] Raw)
        {
            Parse(Raw);
        }

        public static bool TryParse(ImageData Image, out FipImage Fip)
        {
            Fip = null;
            if ((Image == null) || !Image.CanMaterialize || (Image.Length < HeaderSize) || (Image.Length > MaxFipSize))
                return false;

            Fip = new FipImage(Image.ReadArray(0, (int)Image.Length));
            return Fip.Correct;
        }

        private void Parse(byte[] Raw)
        {
            if ((Raw == null) || (Raw.Length < HeaderSize))
                return;

            if (ReadU32(Raw, 0) != TocHeaderName)
                return;

            SerialNumber = ReadU32(Raw, 4);
            HeaderFlags = ReadU64(Raw, 8);

            var Position = HeaderSize;
            while ((Position + EntrySize <= Raw.Length) && (Entries.Count < MaxEntries))
            {
                var UuidBytes = new byte[16];
                Buffer.BlockCopy(Raw, Position, UuidBytes, 0, 16);
                if (IsZero(UuidBytes))
                    break;

                var Offset = (long)ReadU64(Raw, Position + 16);
                var Size = (long)ReadU64(Raw, Position + 24);
                var Flags = ReadU64(Raw, Position + 32);

                if ((Offset < HeaderSize) || (Size <= 0) || (Offset > Raw.Length) || (Size > Raw.Length - Offset))
                    break;

                var Uuid = FormatUuid(UuidBytes);
                var Name = Uuids.ContainsKey(Uuid) ? Uuids[Uuid] : null;
                var Data = new byte[Size];
                Buffer.BlockCopy(Raw, (int)Offset, Data, 0, (int)Size);

                if ((Name == null) && (Data.Length >= 4) && (Data[0] == 0x30) && (Data[1] == 0x82))
                    Name = "cert" + Entries.Count;

                var Entry = new FipEntry
                {
                    Index = Entries.Count,
                    Name = Name ?? ("entry" + Entries.Count),
                    Uuid = Uuid,
                    Offset = Offset,
                    Size = Size,
                    Flags = Flags,
                    Data = Data,
                    Description = (Name == null) ? "uuid " + Uuid : null
                };

                Entries.Add(Entry);
                Position += EntrySize;
            }

            Correct = Entries.Count > 0;
        }

        private static bool IsZero(byte[] Data)
        {
            foreach (var B in Data)
                if (B != 0)
                    return false;

            return true;
        }

        private static string FormatUuid(byte[] Uuid)
        {
            var Builder = new StringBuilder(36);
            for (var I = 0; I < 16; I++)
            {
                if ((I == 4) || (I == 6) || (I == 8) || (I == 10))
                    Builder.Append('-');
                Builder.Append(Uuid[I].ToString("x2"));
            }
            return Builder.ToString();
        }

        private static uint ReadU32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));

        private static ulong ReadU64(byte[] Data, int Offset)
        {
            ulong Result = 0;
            for (var I = 0; I < 8; I++)
                Result |= (ulong)Data[Offset + I] << (8 * I);
            return Result;
        }
    }
}
