using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// RISC OS FileCore new-map (E+/big map) structures: boot block at
    /// 0xC00, 60-byte disc record, zoned allocation map with zone and cross
    /// checks, 64-byte "SBPr"/"oven" big directories and file attribute bits.
    /// </summary>
    public static class AcornAdfsNewMapFormat
    {
        public const int BootBlockOffset = 0xC00;
        public const int BootBlockSize = 512;
        public const int DiscRecordOffset = 0x1C0;
        public const int DiscRecordSize = 60;
        public const int Zone0HeaderBits = 480;
        public const int BigDirMinSize = 2048;
        public const int BigDirMaxSize = 4 * 1024 * 1024;
        public const int BigDirEntrySize = 28;
        public const int MaxIdLen = 21;
        public const int MaxNameLen = 255;
        public const int MaxDepth = 64;

        public static ushort ReadU16(byte[] D, int O) =>
            BinaryPrimitives.ReadUInt16LittleEndian(D.AsSpan(O, 2));
        public static uint ReadU32(byte[] D, int O) =>
            BinaryPrimitives.ReadUInt32LittleEndian(D.AsSpan(O, 4));
        public static void WriteU16(byte[] D, int O, ushort V) =>
            BinaryPrimitives.WriteUInt16LittleEndian(D.AsSpan(O, 2), V);
        public static void WriteU32(byte[] D, int O, uint V) =>
            BinaryPrimitives.WriteUInt32LittleEndian(D.AsSpan(O, 4), V);

        public static bool IsValidSectorSize(int SecSize) =>
            (SecSize == 512) || (SecSize == 1024) ||
            (SecSize == 2048) || (SecSize == 4096);

        public static bool TryEncodeName(string Name, out byte[] Bytes)
        {
            Bytes = null;
            if (String.IsNullOrEmpty(Name) || (Name == ".") || (Name == ".."))
                return false;
            var List = new List<byte>(Name.Length);
            foreach (char C in Name)
            {
                if (C > 0xFF)
                    return false;
                byte B = (byte)C;
                if ((B < 0x20) || (B == 0x7F) || (B == (byte)'/'))
                    return false;
                List.Add(B);
            }
            if ((List.Count < 1) || (List.Count > MaxNameLen))
                return false;
            Bytes = List.ToArray();
            return true;
        }

        public static string DecodeName(byte[] Bytes)
        {
            foreach (byte B in Bytes)
                if ((B < 0x20) || (B == 0x7F) || (B == (byte)'/'))
                    throw new InvalidOperationException("Invalid ADFS new-map file name");
            return Encoding.Latin1.GetString(Bytes);
        }

        public static byte BootChecksum(byte[] Block, int Offset, int Length)
        {
            int Sum = 0;
            int Carry = 0;
            for (int I = 0; I < Length - 1; I++)
            {
                Sum += Block[Offset + I] + Carry;
                Carry = 0;
                if (Sum > 0xFF)
                {
                    Sum &= 0xFF;
                    Carry = 1;
                }
            }
            return (byte)Sum;
        }

        public static string ReadPadded(byte[] Data, int Offset, int Length)
        {
            int End = Math.Min(Data.Length, Offset + Length);
            while ((End > Offset) &&
                ((Data[End - 1] == 0) || (Data[End - 1] == (byte)' ')))
                End--;
            return Encoding.Latin1.GetString(Data, Offset, End - Offset);
        }

        public static uint DirCheckWords(byte[] Data, int Offset, int WordCount,
            uint Acc)
        {
            for (int I = 0; I < WordCount; I++)
            {
                uint W = ReadU32(Data, Offset + I * 4);
                Acc = W ^ ((Acc >> 13) | (Acc << 19));
            }
            return Acc;
        }

        public static uint DirCheckBytes(byte[] Data, int Offset, int Count,
            uint Acc)
        {
            for (int I = 0; I < Count; I++)
            {
                uint B = Data[Offset + I];
                Acc = B ^ ((Acc >> 13) | (Acc << 19));
            }
            return Acc;
        }

        public static byte FoldCheck(uint Acc) =>
            (byte)((Acc & 0xFF) ^ ((Acc >> 8) & 0xFF) ^
                ((Acc >> 16) & 0xFF) ^ ((Acc >> 24) & 0xFF));

        public static byte CalcZoneCheck(byte[] Data, int ZoneStart,
            int SecSize)
        {
            uint S0 = 0, S1 = 0, S2 = 0, S3 = 0;
            int Rover = ZoneStart + SecSize - 4;
            while (Rover > ZoneStart)
            {
                S0 += Data[Rover + 0] + (S3 >> 8); S3 &= 0xFF;
                S1 += Data[Rover + 1] + (S0 >> 8); S0 &= 0xFF;
                S2 += Data[Rover + 2] + (S1 >> 8); S1 &= 0xFF;
                S3 += Data[Rover + 3] + (S2 >> 8); S2 &= 0xFF;
                Rover -= 4;
            }
            S0 += (S3 >> 8);
            S1 += Data[Rover + 1] + (S0 >> 8);
            S2 += Data[Rover + 2] + (S1 >> 8);
            S3 += Data[Rover + 3] + (S2 >> 8);
            return (byte)((S0 ^ S1 ^ S2 ^ S3) & 0xFF);
        }

        public static int ZoneBits(AdfsNewMapRecord R, int Zone)
        {
            int Bpzm = R.SecSize * 8 - R.ZoneSpare;
            return (Zone == 0) ? (Bpzm - Zone0HeaderBits) : Bpzm;
        }

        public static int ZoneStartBit(AdfsNewMapRecord R, int Zone)
        {
            int Bpzm = R.SecSize * 8 - R.ZoneSpare;
            return (Zone == 0) ? 0 : (Zone * Bpzm - Zone0HeaderBits);
        }

        public static bool GetMapBit(byte[] Map, int MapOffset, int SecSize,
            int Zone, int Bit)
        {
            int Off = MapOffset + Zone * SecSize +
                ((Zone == 0) ? 64 : 4) + (Bit >> 3);
            if ((Off < 0) || (Off >= Map.Length))
                return false;
            return ((Map[Off] >> (Bit & 7)) & 1) != 0;
        }

        public static void SetMapBit(byte[] Map, int MapOffset, int SecSize,
            int Zone, int Bit, bool Value)
        {
            int Off = MapOffset + Zone * SecSize +
                ((Zone == 0) ? 64 : 4) + (Bit >> 3);
            if ((Off < 0) || (Off >= Map.Length))
                return;
            if (Value)
                Map[Off] |= (byte)(1 << (Bit & 7));
            else
                Map[Off] &= (byte)(0xFF ^ (1 << (Bit & 7)));
        }

        public static uint FileMode(byte Attr)
        {
            bool Locked = (Attr & 0x04) != 0;
            uint Mode = 0;
            if ((Attr & 0x01) != 0) Mode |= 0x100; // owner read
            if (((Attr & 0x02) != 0) && !Locked) Mode |= 0x80; // owner write
            if ((Attr & 0x10) != 0) Mode |= 0x24; // public read
            if (((Attr & 0x20) != 0) && !Locked) Mode |= 0x12; // public write
            if ((Attr & 0x0B) == 0) Mode |= 0x100;
            return Mode;
        }

        public static byte DeriveAccess(uint Mode, bool IsDir)
        {
            byte A = 0;
            if ((Mode & 0x100) != 0) A |= 0x01;
            if ((Mode & 0x80) != 0) A |= 0x02;
            if ((Mode & 0x92) == 0) A |= 0x04;
            if (IsDir) A |= 0x08;
            if ((Mode & 0x24) != 0) A |= 0x10;
            if ((Mode & 0x12) != 0) A |= 0x20;
            if ((A & 0x33) == 0) A |= 0x01;
            return A;
        }
    }

    public sealed class AdfsNewMapRecord
    {
        public byte Log2SecSize;
        public byte SecsPerTrack;
        public byte Heads;
        public byte Density;
        public byte IdLen;
        public byte Log2Bpmb;
        public byte Skew;
        public byte BootOption;
        public byte LowSector;
        public ushort NZones;
        public ushort ZoneSpare;
        public uint Root;
        public ulong DiscSize;
        public ushort DiscId;
        public string DiscName = "";
        public uint DiscType;
        public byte Log2Share;
        public byte BigFlag;
        public uint FormatVersion;
        public uint RootSize;

        public int SecSize => 1 << Log2SecSize;
        public int Bpmb => 1 << Log2Bpmb;

        public static bool TryParse(byte[] Block, int Offset,
            out AdfsNewMapRecord R)
        {
            R = null;
            if ((Block == null) || (Offset < 0) ||
                (Offset + AcornAdfsNewMapFormat.DiscRecordSize > Block.Length))
                return false;
            var D = new AdfsNewMapRecord
            {
                Log2SecSize = Block[Offset + 0],
                SecsPerTrack = Block[Offset + 1],
                Heads = Block[Offset + 2],
                Density = Block[Offset + 3],
                IdLen = Block[Offset + 4],
                Log2Bpmb = Block[Offset + 5],
                Skew = Block[Offset + 6],
                BootOption = Block[Offset + 7],
                LowSector = Block[Offset + 8],
                NZones = (ushort)(Block[Offset + 9] | (Block[Offset + 42] << 8)),
                ZoneSpare = AcornAdfsNewMapFormat.ReadU16(Block, Offset + 10),
                Root = AcornAdfsNewMapFormat.ReadU32(Block, Offset + 12),
                DiscSize = AcornAdfsNewMapFormat.ReadU32(Block, Offset + 16) |
                    ((ulong)AcornAdfsNewMapFormat.ReadU32(Block, Offset + 36) << 32),
                DiscId = AcornAdfsNewMapFormat.ReadU16(Block, Offset + 20),
                DiscName = AcornAdfsNewMapFormat.ReadPadded(Block, Offset + 22, 10),
                DiscType = AcornAdfsNewMapFormat.ReadU32(Block, Offset + 32),
                Log2Share = Block[Offset + 40],
                BigFlag = Block[Offset + 41],
                FormatVersion = AcornAdfsNewMapFormat.ReadU32(Block, Offset + 44),
                RootSize = AcornAdfsNewMapFormat.ReadU32(Block, Offset + 48)
            };
            if (!AcornAdfsNewMapFormat.IsValidSectorSize(D.SecSize) ||
                (D.Log2Bpmb < 7) || (D.Log2Bpmb > 25) ||
                ((D.BigFlag & 1) == 0) || (D.FormatVersion != 1) ||
                (D.NZones < 2) || (D.ZoneSpare == 0) ||
                ((D.SecSize * 8 - D.ZoneSpare) <= 0) ||
                (D.IdLen < 1) || (D.IdLen > AcornAdfsNewMapFormat.MaxIdLen) ||
                (D.Root == 0) || (D.DiscSize == 0) ||
                (D.RootSize < AcornAdfsNewMapFormat.BigDirMinSize) ||
                (D.RootSize > AcornAdfsNewMapFormat.BigDirMaxSize) ||
                ((D.RootSize % AcornAdfsNewMapFormat.BigDirMinSize) != 0))
                return false;
            R = D;
            return true;
        }

        public byte[] Build()
        {
            byte[] B = new byte[AcornAdfsNewMapFormat.DiscRecordSize];
            B[0] = Log2SecSize; B[1] = SecsPerTrack; B[2] = Heads;
            B[3] = Density; B[4] = IdLen; B[5] = Log2Bpmb;
            B[6] = Skew; B[7] = BootOption; B[8] = LowSector;
            B[9] = (byte)(NZones & 0xFF);
            AcornAdfsNewMapFormat.WriteU16(B, 10, ZoneSpare);
            AcornAdfsNewMapFormat.WriteU32(B, 12, Root);
            AcornAdfsNewMapFormat.WriteU32(B, 16, (uint)(DiscSize & 0xFFFFFFFF));
            AcornAdfsNewMapFormat.WriteU16(B, 20, DiscId);
            for (int I = 0; I < 10; I++)
                B[22 + I] = (byte)' ';
            if (!String.IsNullOrEmpty(DiscName))
            {
                byte[] N = Encoding.Latin1.GetBytes(DiscName);
                Array.Copy(N, 0, B, 22, Math.Min(10, N.Length));
            }
            AcornAdfsNewMapFormat.WriteU32(B, 32, DiscType);
            AcornAdfsNewMapFormat.WriteU32(B, 36, (uint)(DiscSize >> 32));
            B[40] = Log2Share; B[41] = BigFlag;
            B[42] = (byte)((NZones >> 8) & 0xFF);
            B[43] = 0;
            AcornAdfsNewMapFormat.WriteU32(B, 44, FormatVersion);
            AcornAdfsNewMapFormat.WriteU32(B, 48, RootSize);
            return B;
        }
    }
}
