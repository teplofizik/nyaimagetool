using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsDLink
{
    /// <summary>
    /// Appro / D-Link B2X encrypted firmware (DNR-202L and Appro DMS/LC/NVR/PVR
    /// cameras). The B2X stream XORs each 16-bit word with a rotating machine
    /// code and the next word; the decrypted image has a 16-byte UPDATE_GLOBAL
    /// header followed by 32-byte UPDATE_SECTION entries pointing at section
    /// data by absolute file offset. Algorithm/table: dose.0wnz.at/ipcams/
    /// appro_decrypt.c + appro_unpack.c (public unpackers by leecher@dose.0wnz.at).
    /// </summary>
    public sealed class ApproB2xImage
    {
        public const int GlobalSize = 16;
        public const int SectionEntrySize = 32;

        private static readonly KeyEntry[] KnownMachines =
        {
            new KeyEntry("DMS-3011", 0x1234),
            new KeyEntry("DMS-3014", 0x1240),
            new KeyEntry("LC-7211", 0x5678),
            new KeyEntry("LC-7213", 0x1588),
            new KeyEntry("LC-7214", 0x1688),
            new KeyEntry("LC-7215", 0x1788),
            new KeyEntry("NVR-2018", 0x1250),
            new KeyEntry("NVR-2028", 0x1260),
            new KeyEntry("DMS-3016", 0x2234),
            new KeyEntry("PVR-3031", 0x1270),
            new KeyEntry("LC-7224", 0x1689),
            new KeyEntry("LC-7225", 0x1789),
            new KeyEntry("DMS-3009", 0x2235),
            new KeyEntry("DMS-3004", 0x2236),
            new KeyEntry("DNR-202L", 0x3300)
        };

        private sealed class KeyEntry
        {
            public readonly string Model;
            public readonly int MachineCode;

            public KeyEntry(string Model, int MachineCode)
            {
                this.Model = Model;
                this.MachineCode = MachineCode;
            }
        }

        public sealed class Section
        {
            public int Index;
            public uint Shift;
            public uint Offset;
            public uint Size;
            public byte Group;
            public byte Flags;
            public string FileName;
            public byte[] Data;
        }

        public readonly bool Correct;
        public readonly string Model;
        public readonly int MachineCode;
        public readonly uint Base;
        public readonly ushort Checksum;
        public readonly ushort Type;
        public readonly uint Reserved;
        public readonly Section[] Sections;

        private ApproB2xImage(string Model, int MachineCode, uint Base, ushort Checksum, ushort Type,
            uint Reserved, Section[] Sections)
        {
            this.Model = Model;
            this.MachineCode = MachineCode;
            this.Base = Base;
            this.Checksum = Checksum;
            this.Type = Type;
            this.Reserved = Reserved;
            this.Sections = Sections;
            Correct = true;
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static ApproB2xImage TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < GlobalSize + SectionEntrySize + 4))
                return null;

            foreach (var Entry in KnownMachines)
            {
                // Decrypt the first words to inspect the global header cheaply.
                var Prefix = DecryptPrefix(Data, Entry.MachineCode, GlobalSize);
                if ((Prefix == null) || (Prefix.Length < GlobalSize))
                    continue;

                var Count = ReadLe32(Prefix, 0);
                if ((Count == 0) || (Count > 64))
                    continue;
                var HeaderSize = (ulong)GlobalSize + (ulong)Count * SectionEntrySize;
                if (HeaderSize > (ulong)Data.Length)
                    continue;

                var Plain = Decrypt(Data, Entry.MachineCode);
                if (Plain == null)
                    continue;

                var Base = ReadLe32(Plain, 4);
                var Checksum = ReadLe16(Plain, 8);
                var Type = ReadLe16(Plain, 10);
                var Reserved = ReadLe32(Plain, 12);
                var Sections = new List<Section>((int)Count);
                var Ok = true;
                for (var I = 0; I < (int)Count; I++)
                {
                    var Pos = GlobalSize + I * SectionEntrySize;
                    var Shift = ReadLe32(Plain, Pos);
                    var Offset = ReadLe32(Plain, Pos + 4);
                    var Size = ReadLe32(Plain, Pos + 8);
                    var Group = Plain[Pos + 12];
                    var Flags = Plain[Pos + 13];
                    var Name = ReadCString(Plain, Pos + 16, 16);
                    if ((Name == null) || ((ulong)Shift + Size > (ulong)Plain.Length) ||
                        (Shift < HeaderSize) || (Size == 0))
                    {
                        Ok = false;
                        break;
                    }

                    var Content = new byte[(int)Size];
                    Buffer.BlockCopy(Plain, (int)Shift, Content, 0, (int)Size);
                    Sections.Add(new Section
                    {
                        Index = I,
                        Shift = Shift,
                        Offset = Offset,
                        Size = Size,
                        Group = Group,
                        Flags = Flags,
                        FileName = Name,
                        Data = Content
                    });
                }

                if (!Ok)
                    continue;

                return new ApproB2xImage(Entry.Model, Entry.MachineCode, Base, Checksum, Type, Reserved,
                    Sections.ToArray());
            }

            return null;
        }

        private static byte[] DecryptPrefix(byte[] Data, int MachineCode, int MaxBytes)
        {
            var Words = Data.Length / 2;
            if (Words < 2)
                return null;
            var MaxOutputWords = Math.Min(Words - 1, MaxBytes / 2);
            var Output = new byte[MaxOutputWords * 2];
            int Crypt = MachineCode & 0xFFFF;
            var Cur = ReadLe16(Data, 0);
            for (var I = 0; I < MaxOutputWords; I++)
            {
                var Next = ReadLe16(Data, (I + 1) * 2);
                var Out = (ushort)(Cur ^ Crypt ^ Next);
                WriteLe16(Output, I * 2, Out);
                Crypt = ((Crypt & 1) != 0) ? ((Crypt >> 1) | 0x8000) : (Crypt >> 1);
                Cur = Next;
            }
            return Output;
        }

        private static byte[] Decrypt(byte[] Data, int MachineCode)
        {
            var Words = Data.Length / 2;
            if (Words < 2)
                return null;
            var Output = new byte[(Words - 1) * 2];
            int Crypt = MachineCode & 0xFFFF;
            var Cur = ReadLe16(Data, 0);
            for (var I = 0; I < Words - 1; I++)
            {
                var Next = ReadLe16(Data, (I + 1) * 2);
                var Out = (ushort)(Cur ^ Crypt ^ Next);
                WriteLe16(Output, I * 2, Out);
                Crypt = ((Crypt & 1) != 0) ? ((Crypt >> 1) | 0x8000) : (Crypt >> 1);
                Cur = Next;
            }
            return Output;
        }

        private static string ReadCString(byte[] Data, int Offset, int MaxLength)
        {
            var Builder = new StringBuilder();
            for (var I = 0; I < MaxLength; I++)
            {
                var C = Data[Offset + I];
                if (C == 0)
                    break;
                if ((C < 0x20) || (C > 0x7E) || (C == '/') || (C == '\\'))
                    return null;
                Builder.Append((char)C);
            }
            return (Builder.Length == 0) ? null : Builder.ToString();
        }

        private static ushort ReadLe16(byte[] Data, int Offset) =>
            (ushort)(Data[Offset] | (Data[Offset + 1] << 8));

        private static uint ReadLe32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));

        private static void WriteLe16(byte[] Data, int Offset, ushort Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
        }
    }
}
