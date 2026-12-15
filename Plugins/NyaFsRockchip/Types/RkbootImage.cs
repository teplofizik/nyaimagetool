using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsRockchip
{
    /// <summary>
    /// Rockchip RKBoot (MiniLoaderAll) image, used by `rkdeveloptool db` and
    /// embedded at the start of RKFW updates.
    ///
    /// Packed little-endian header (0x66 bytes):
    ///   0x00  u32 tag ("BOOT", also "LDR " accepted)
    ///   0x04  u16 header size
    ///   0x06  u32 version
    ///   0x0A  u32 merge version
    ///   0x0E  u16 year, u8 month/day/hour/minute/second
    ///   0x15  u32 support chip (ASCII like "B013" in newer loaders)
    ///   0x19  u8 471 entry count, u32 471 table offset, u8 471 entry size
    ///   0x1F  u8 472 entry count, u32 472 table offset, u8 472 entry size
    ///   0x25  u8 loader entry count, u32 loader table offset, u8 entry size
    ///   0x2B  u8 sign flag ('S'), u8 rc4 flag, u8 reserved[57]
    ///
    /// Entry (0x39 bytes):
    ///   0x00 u8 size, 0x01 u32 type, 0x05 UCS2[20] name,
    ///   0x2D u32 data offset, 0x31 u32 data size, 0x35 u32 delay
    ///
    /// The last 4 bytes hold a CRC32 over everything before them (MSB-first,
    /// polynomial 0x04C10DB7, init 0) — the rkdeveloptool variant.
    /// </summary>
    public sealed class RkbootImage
    {
        public const int HeaderSize = 0x66;
        public const int EntrySize = 0x39;
        public const int CrcSize = 4;
        public const int MaxSize = 256 * 1024 * 1024;

        private const uint TagBoot = 0x544F4F42; // "BOOT"
        private const uint TagLoader = 0x2052444C; // "LDR "

        public enum Group
        {
            E471,
            E472,
            Loader
        }

        public sealed class Entry
        {
            public Group Group;
            public int Type;
            public string Name;
            public uint DataOffset;
            public uint DataSize;
            public uint Delay;
        }

        public readonly bool Correct;
        public readonly uint Tag;
        public readonly int HeaderLength;
        public readonly uint Version;
        public readonly uint MergeVersion;
        public readonly string ReleaseTime;
        public readonly string Chip;
        public readonly bool SignFlag;
        public readonly bool Rc4Flag;
        public readonly bool CrcValid;
        public readonly Entry[] Entries;

        private RkbootImage(uint Tag, int HeaderLength, uint Version, uint MergeVersion,
            string ReleaseTime, string Chip, bool SignFlag, bool Rc4Flag, bool CrcValid, Entry[] Entries)
        {
            this.Tag = Tag;
            this.HeaderLength = HeaderLength;
            this.Version = Version;
            this.MergeVersion = MergeVersion;
            this.ReleaseTime = ReleaseTime;
            this.Chip = Chip;
            this.SignFlag = SignFlag;
            this.Rc4Flag = Rc4Flag;
            this.CrcValid = CrcValid;
            this.Entries = Entries;
            Correct = true;
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        /// <summary>Cheap check: tag + sane header size, no CRC.</summary>
        public static bool HasSignature(byte[] Head) =>
            (Head != null) && (Head.Length >= HeaderSize) &&
            ((ReadU32(Head, 0) == TagBoot) || (ReadU32(Head, 0) == TagLoader)) &&
            (ReadU16(Head, 4) >= HeaderSize) && (ReadU16(Head, 4) <= 0x400);

        public static RkbootImage TryParse(byte[] Data, bool VerifyCrc = true)
        {
            if ((Data == null) || (Data.Length < HeaderSize + CrcSize) || (Data.Length > MaxSize))
                return null;
            if (!HasSignature(Data))
                return null;

            var Tag = ReadU32(Data, 0);
            var HeaderLength = ReadU16(Data, 4);
            var Version = ReadU32(Data, 6);
            var MergeVersion = ReadU32(Data, 0x0A);

            var Year = ReadU16(Data, 0x0E);
            var Month = Data[0x10];
            var Day = Data[0x11];
            var Hour = Data[0x12];
            var Minute = Data[0x13];
            var Second = Data[0x14];

            var ChipRaw = ReadU32(Data, 0x15);
            var SignFlag = Data[0x2B] == (byte)'S';
            var Rc4Flag = Data[0x2C] != 0;

            var Entries = new List<Entry>();
            if (!ReadGroup(Data, Group.E471, Data[0x19], ReadU32(Data, 0x1A), Data[0x1E], Entries))
                return null;
            if (!ReadGroup(Data, Group.E472, Data[0x1F], ReadU32(Data, 0x20), Data[0x24], Entries))
                return null;
            if (!ReadGroup(Data, Group.Loader, Data[0x25], ReadU32(Data, 0x26), Data[0x2A], Entries))
                return null;
            if (Entries.Count == 0)
                return null;

            var CrcValid = false;
            if (VerifyCrc)
            {
                var Stored = ReadU32(Data, Data.Length - CrcSize);
                CrcValid = Crc32(Data, Data.Length - CrcSize) == Stored;
                if (!CrcValid)
                    return null;
            }

            var Time = $"{Year:D4}-{Month:D2}-{Day:D2} {Hour:D2}:{Minute:D2}:{Second:D2}";
            return new RkbootImage(Tag, HeaderLength, Version, MergeVersion, Time,
                ChipString(ChipRaw), SignFlag, Rc4Flag, CrcValid, Entries.ToArray());
        }

        private static bool ReadGroup(byte[] Data, Group Group, int Count, uint Offset, int EntryLength,
            List<Entry> Entries)
        {
            if (Count == 0)
                return true;
            if ((Count > 32) || (EntryLength < 0x39) || (EntryLength > 0x200))
                return false;

            var End = (long)Offset + (long)Count * EntryLength;
            if ((Offset < HeaderSize) || (End > Data.Length - CrcSize))
                return false;

            for (var I = 0; I < Count; I++)
            {
                var Base = (int)(Offset + (uint)(I * EntryLength));
                var Entry = new Entry
                {
                    Group = Group,
                    Type = (int)ReadU32(Data, Base + 1),
                    Name = ReadUcs2(Data, Base + 5, 20),
                    DataOffset = ReadU32(Data, Base + 0x2D),
                    DataSize = ReadU32(Data, Base + 0x31),
                    Delay = ReadU32(Data, Base + 0x35)
                };

                if ((Entry.DataSize > 0) &&
                    ((long)Entry.DataOffset + Entry.DataSize > Data.Length - CrcSize))
                    return false;

                Entries.Add(Entry);
            }

            return true;
        }

        private static string ChipString(uint Value)
        {
            var Bytes = new[]
            {
                (byte)(Value & 0xFF), (byte)((Value >> 8) & 0xFF),
                (byte)((Value >> 16) & 0xFF), (byte)((Value >> 24) & 0xFF)
            };

            var Builder = new StringBuilder(4);
            foreach (var Byte in Bytes)
            {
                if ((Byte < 0x20) || (Byte > 0x7E))
                    return "0x" + Value.ToString("x8");
                Builder.Append((char)Byte);
            }
            return Builder.ToString();
        }

        private static string ReadUcs2(byte[] Data, int Offset, int MaxChars)
        {
            var Builder = new StringBuilder(MaxChars);
            for (var I = 0; I < MaxChars; I++)
            {
                var Position = Offset + I * 2;
                if (Position + 1 >= Data.Length)
                    break;
                var Value = (char)(Data[Position] | (Data[Position + 1] << 8));
                if (Value == 0)
                    break;
                if ((Value < 0x20) || (Value > 0x7E))
                    break;
                Builder.Append(Value);
            }
            return Builder.ToString();
        }

        /// <summary>rkdeveloptool CRC32: MSB-first, poly 0x04C10DB7, init 0, no final xor.</summary>
        private static uint Crc32(byte[] Data, int Length)
        {
            var Table = GetTable();
            uint Accumulator = 0;
            for (var I = 0; I < Length; I++)
                Accumulator = (Accumulator << 8) ^ Table[((Accumulator >> 24) ^ Data[I]) & 0xFF];
            return Accumulator;
        }

        private static uint[] CrcTable;

        private static uint[] GetTable()
        {
            if (CrcTable != null)
                return CrcTable;

            var Table = new uint[256];
            for (uint I = 0; I < 256; I++)
            {
                var Value = I << 24;
                for (var Bit = 0; Bit < 8; Bit++)
                    Value = ((Value & 0x80000000) != 0)
                        ? (Value << 1) ^ 0x04C10DB7
                        : Value << 1;
                Table[I] = Value;
            }
            CrcTable = Table;
            return Table;
        }

        private static ushort ReadU16(byte[] Data, int Offset) =>
            (ushort)(Data[Offset] | (Data[Offset + 1] << 8));

        private static uint ReadU32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));
    }
}
