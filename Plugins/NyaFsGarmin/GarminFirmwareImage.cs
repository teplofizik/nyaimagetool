using NyaFs.ImageFormat;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsGarmin
{
    /// <summary>
    /// Garmin firmware update container (.GCD), version 100.
    /// Header: "GARMIN" + u16 LE version (100); record stream: u16 LE id,
    /// u16 LE length, payload. Known records: checksum (1), filler (2),
    /// main header (3), text (5), descriptor types (6), descriptor data (7),
    /// firmware chunks (header id = firmware id, XOR with descriptor xor key),
    /// end (0xFFFF, len 0). Reference: rbran/gcd-rs (MIT).
    /// </summary>
    public sealed class GarminFirmwareImage
    {
        public sealed class Chunk
        {
            public long Offset;
            public int Size;
        }

        public sealed class FirmwareBlock
        {
            public int Index;
            public ushort Id;
            public long Size;
            public int XorKey;
            public ushort Hwid;
            public ushort VersionSw;
            public ushort VersionId12;
            public ushort VersionId20;
            public ushort VersionId21;
            public uint FirmwareAddr;
            public Chunk[] Chunks;
        }

        private sealed class DescriptorType
        {
            public int Kind;
            public int Id;
            public int DataLength;
        }

        public bool Correct { get; private set; }
        public ushort FormatVersion { get; private set; }
        public string PartNumber { get; private set; }
        public string[] Texts { get; private set; }
        public FirmwareBlock[] Blocks { get; private set; }

        private GarminFirmwareImage()
        {
            Correct = true;
            PartNumber = "";
            Texts = Array.Empty<string>();
            Blocks = Array.Empty<FirmwareBlock>();
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static GarminFirmwareImage TryParse(byte[] Data) =>
            (Data == null) ? null : TryParse(new ImageData(Data));

        public static GarminFirmwareImage TryParse(ImageData Image)
        {
            if (Image == null || Image.Length < 12)
                return null;

            try
            {
                byte[] Header = Image.ReadArray(0, 8);
                if (Header[0] != (byte)'G' || Header[1] != (byte)'A' || Header[2] != (byte)'R' ||
                    Header[3] != (byte)'M' || Header[4] != (byte)'I' || Header[5] != (byte)'N')
                    return null;
                ushort Version = Le16(Header, 6);
                if (Version != 100)
                    return null;

                var Result = new GarminFirmwareImage { FormatVersion = Version };
                var Texts = new List<string>();
                var Blocks = new List<FirmwareBlock>();
                DescriptorType[] DescTypes = null;
                FirmwareBlock Current = null;
                long CurrentRemaining = 0;
                long Pos = 8;
                bool Ended = false;

                while (Pos < Image.Length)
                {
                    if (Pos + 4 > Image.Length)
                        return null;
                    byte[] Rec = Image.ReadArray(Pos, 4);
                    ushort Id = Le16(Rec, 0);
                    ushort Len = Le16(Rec, 2);
                    Pos += 4;
                    if (Pos + Len > Image.Length)
                        return null;

                    if (Id == 0xFFFF)
                    {
                        if (Len != 0)
                            return null;
                        Ended = true;
                        break;
                    }

                    if (Id == 1)
                    {
                        // Checksum record (the original parser checks the running byte sum).
                        Pos += Len;
                        continue;
                    }
                    if (Id == 2)
                    {
                        // Filler (zeros).
                        Pos += Len;
                        continue;
                    }
                    if (Id == 3)
                    {
                        byte[] Main = Image.ReadArray(Pos, Len);
                        Pos += Len;
                        Result.PartNumber = Convert.ToHexString(Main);
                        continue;
                    }
                    if (Id == 5)
                    {
                        byte[] Text = Image.ReadArray(Pos, Len);
                        Pos += Len;
                        Texts.Add(Encoding.UTF8.GetString(Text));
                        continue;
                    }
                    if (Id == 6)
                    {
                        byte[] Types = Image.ReadArray(Pos, Len);
                        Pos += Len;
                        DescTypes = ParseDescriptorTypes(Types);
                        if (DescTypes == null)
                            return null;
                        continue;
                    }
                    if (Id == 7)
                    {
                        if (DescTypes == null)
                            return null;
                        byte[] Desc = Image.ReadArray(Pos, Len);
                        Pos += Len;
                        var Parsed = ParseDescriptorData(Desc, DescTypes);
                        if (Parsed == null)
                            return null;

                        byte Xor = 0;
                        ushort? FwId = null;
                        uint? FwLen = null;
                        var Block = new FirmwareBlock { Index = Blocks.Count };
                        foreach (var Item in Parsed)
                        {
                            if (Item.Kind == 0 && Item.Id == 10)
                                Xor = (byte)Item.Value;
                            else if (Item.Kind == 1 && Item.Id == 10)
                                FwId = (ushort)Item.Value;
                            else if (Item.Kind == 2 && Item.Id == 21)
                                FwLen = (uint)Item.Value;
                            else if (Item.Kind == 2 && (Item.Id == 23 || Item.Id == 24 || Item.Id == 25))
                                FwLen = (uint)Item.Value;
                            else if (Item.Kind == 1 && Item.Id == 9)
                                Block.Hwid = (ushort)Item.Value;
                            else if (Item.Kind == 1 && Item.Id == 13)
                                Block.VersionSw = (ushort)Item.Value;
                            else if (Item.Kind == 1 && Item.Id == 12)
                                Block.VersionId12 = (ushort)Item.Value;
                            else if (Item.Kind == 1 && Item.Id == 20)
                                Block.VersionId20 = (ushort)Item.Value;
                            else if (Item.Kind == 1 && Item.Id == 21)
                                Block.VersionId21 = (ushort)Item.Value;
                            else if (Item.Kind == 2 && Item.Id == 26)
                                Block.FirmwareAddr = (uint)Item.Value;
                        }
                        if (!FwId.HasValue || !FwLen.HasValue || FwLen.Value > Int32.MaxValue)
                            return null;

                        Block.Id = FwId.Value;
                        Block.Size = FwLen.Value;
                        Block.XorKey = Xor;
                        Block.Chunks = Array.Empty<Chunk>();
                        Current = Block;
                        CurrentRemaining = Block.Size;
                        Blocks.Add(Block);
                        continue;
                    }

                    // Unknown record id: firmware data chunk. Its record id must
                    // equal the current descriptor's firmware id.
                    if (Current == null || Id != Current.Id || Len > CurrentRemaining)
                        return null;
                    var Chunks = new List<Chunk>(Current.Chunks)
                    {
                        new Chunk { Offset = Pos, Size = Len }
                    };
                    Current.Chunks = Chunks.ToArray();
                    Pos += Len;
                    CurrentRemaining -= Len;
                }

                if (!Ended)
                    return null;
                foreach (var Block in Blocks)
                {
                    long Total = 0;
                    foreach (var Chunk in Block.Chunks)
                        Total += Chunk.Size;
                    if (Total != Block.Size)
                        return null;
                }
                if (Blocks.Count == 0)
                    return null;

                Result.Texts = Texts.ToArray();
                Result.Blocks = Blocks.ToArray();
                return Result;
            }
            catch
            {
                return null;
            }
        }

        private static DescriptorType[] ParseDescriptorTypes(byte[] Data)
        {
            var List = new List<DescriptorType>();
            int Pos = 0;
            bool Ended = false;
            while (Pos < Data.Length)
            {
                if (Pos + 2 > Data.Length)
                    return null;
                ushort Value = Le16(Data, Pos);
                Pos += 2;
                int Kind = Value >> 12;
                int Id = Value & 0x0FFF;
                int Len;
                switch (Kind)
                {
                    case 0: Len = 1; break;
                    case 1: Len = 2; break;
                    case 2: Len = 4; break;
                    case 3: Len = 8; break;
                    case 4:
                        if (Pos + 2 > Data.Length)
                            return null;
                        Len = Le16(Data, Pos);
                        Pos += 2;
                        break;
                    case 5:
                        Len = 0;
                        Ended = true;
                        break;
                    default:
                        return null;
                }
                List.Add(new DescriptorType { Kind = Kind, Id = Id, DataLength = Len });
                if (Kind == 5)
                {
                    if (Pos != Data.Length)
                        return null;
                    break;
                }
            }
            return (List.Count == 0 || !Ended) ? null : List.ToArray();
        }

        private struct DescriptorValue
        {
            public int Kind;
            public int Id;
            public ulong Value;
        }

        private static List<DescriptorValue> ParseDescriptorData(byte[] Data, DescriptorType[] Types)
        {
            var List = new List<DescriptorValue>();
            int Pos = 0;
            foreach (var Type in Types)
            {
                if (Pos + Type.DataLength > Data.Length)
                    return null;
                ulong V = 0;
                for (var I = 0; I < Type.DataLength && I < 8; I++)
                    V |= (ulong)Data[Pos + I] << (8 * I);
                List.Add(new DescriptorValue { Kind = Type.Kind, Id = Type.Id, Value = V });
                Pos += Type.DataLength;
            }
            return (Pos == Data.Length) ? List : null;
        }

        public byte[] ReadBlock(ImageData Image, FirmwareBlock Block)
        {
            if (Image == null || Block == null || Block.Size < 0 || Block.Size > Int32.MaxValue)
                return null;
            var Result = new byte[(int)Block.Size];
            int Pos = 0;
            foreach (var Chunk in Block.Chunks)
            {
                if (Chunk.Size < 0 || Pos + Chunk.Size > Result.Length)
                    return null;
                byte[] Raw = Image.ReadArray(Chunk.Offset, Chunk.Size);
                for (var I = 0; I < Raw.Length; I++)
                {
                    byte B = (byte)(Raw[I] ^ Block.XorKey);
                    if (Block.Id == 0x05A5)
                        B = (byte)(B ^ 0x76);
                    Result[Pos++] = B;
                }
            }
            return (Pos == Result.Length) ? Result : null;
        }

        private static ushort Le16(byte[] Data, int Offset) =>
            (ushort)(Data[Offset] | (Data[Offset + 1] << 8));
    }
}
