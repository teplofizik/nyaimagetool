using NyaFs.ImageFormat;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsGarmin
{
    /// <summary>
    /// Garmin RGN firmware update container (older watches/Handhelds).
    /// Header: "KpGr" + u16 LE version (100 = 1.00). Records:
    /// u32 size, u8 type, payload; types 'D' (data version u16), 'A' (app
    /// version u16 + builder/date/time cstrings), 'R' (u16 region id,
    /// u32 delay, u32 region size, region bytes). Reference: jack898/rgntool
    /// and memotech Garmin RGN format notes.
    /// </summary>
    public sealed class GarminRgnImage
    {
        public sealed class Region
        {
            public int Index;
            public ushort Id;
            public uint Delay;
            public long Offset;
            public long Size;
            public string Name;
        }

        public bool Correct { get; private set; }
        public ushort FormatVersion { get; private set; }
        public ushort DataVersion { get; private set; }
        public ushort AppVersion { get; private set; }
        public string Builder { get; private set; }
        public string BuildDate { get; private set; }
        public string BuildTime { get; private set; }
        public Region[] Regions { get; private set; }

        private GarminRgnImage()
        {
            Correct = true;
            Builder = "";
            BuildDate = "";
            BuildTime = "";
            Regions = Array.Empty<Region>();
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static GarminRgnImage TryParse(byte[] Data) =>
            (Data == null) ? null : TryParse(new ImageData(Data));

        public static GarminRgnImage TryParse(ImageData Image)
        {
            if (Image == null || Image.Length < 6)
                return null;

            try
            {
                byte[] Head = Image.ReadArray(0, 6);
                if (Head[0] != (byte)'K' || Head[1] != (byte)'p' || Head[2] != (byte)'G' || Head[3] != (byte)'r')
                    return null;
                ushort Version = Le16(Head, 4);
                if (Version != 100)
                    return null;

                var Result = new GarminRgnImage { FormatVersion = Version };
                var Regions = new List<Region>();
                long Pos = 6;
                while (Pos < Image.Length)
                {
                    if (Pos + 5 > Image.Length)
                        return null;
                    byte[] Rec = Image.ReadArray(Pos, 5);
                    uint Size = Le32(Rec, 0);
                    byte Type = Rec[4];
                    Pos += 5;
                    if (Pos + Size > Image.Length)
                        return null;

                    if (Type == (byte)'D')
                    {
                        if (Size < 2)
                            return null;
                        Result.DataVersion = Le16(Image.ReadArray(Pos, 2), 0);
                    }
                    else if (Type == (byte)'A')
                    {
                        if (Size < 2)
                            return null;
                        byte[] Data = Image.ReadArray(Pos, (int)Size);
                        Result.AppVersion = Le16(Data, 0);
                        int Cur = 2;
                        Result.Builder = ReadCString(Data, ref Cur);
                        Result.BuildDate = ReadCString(Data, ref Cur);
                        Result.BuildTime = ReadCString(Data, ref Cur);
                    }
                    else if (Type == (byte)'R')
                    {
                        if (Size < 10)
                            return null;
                        byte[] RegionHead = Image.ReadArray(Pos, 10);
                        ushort Id = Le16(RegionHead, 0);
                        uint Delay = Le32(RegionHead, 2);
                        uint RegionSize = Le32(RegionHead, 6);
                        if (10L + RegionSize > Size)
                            return null;
                        Regions.Add(new Region
                        {
                            Index = Regions.Count,
                            Id = Id,
                            Delay = Delay,
                            Offset = Pos + 10,
                            Size = RegionSize,
                            Name = RegionName(Id)
                        });
                    }
                    Pos += Size;
                }

                if (Pos != Image.Length || Regions.Count == 0)
                    return null;
                Result.Regions = Regions.ToArray();
                return Result;
            }
            catch
            {
                return null;
            }
        }

        private static string ReadCString(byte[] Data, ref int Offset)
        {
            if (Offset >= Data.Length)
                return "";
            int End = Offset;
            while (End < Data.Length && Data[End] != 0)
                End++;
            string Result = Encoding.UTF8.GetString(Data, Offset, End - Offset);
            Offset = Math.Min(End + 1, Data.Length);
            return Result;
        }

        private static string RegionName(ushort Id)
        {
            switch (Id)
            {
                case 0: return "rgn";
                case 3: return "img";
                case 10: return "dskimg";
                case 12: return "boot";
                case 14: return "fw_all";
                case 16: return "logo";
                case 17: return "voice";
                case 78: return "zip_img_rgn";
                case 85: return "fw_all2";
                case 86: return "texts";
                case 93: return "gmaptz";
                case 97: return "speech";
                case 146:
                case 148: return "sqlite";
                case 245:
                case 251:
                case 253:
                case 255: return "update";
                default: return "region";
            }
        }

        private static ushort Le16(byte[] Data, int Offset) =>
            (ushort)(Data[Offset] | (Data[Offset + 1] << 8));

        private static uint Le32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));
    }
}
