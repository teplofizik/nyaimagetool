using NyaFs.Filesystem.Universal;
using NyaFs.ImageFormat;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsEBook
{
    /// <summary>
    /// Amazon Kindle update package (FB01/FB02/FB03 recovery, FC02/FD03 OTA V1,
    /// FC04/FD04/FL01 OTA V2, CB01 component, optionally wrapped in an SP01
    /// signature envelope).
    ///
    /// The payload is obfuscated with a fixed 256-byte substitution table and
    /// becomes a gzip-compressed tar archive after demunging. Format reference:
    /// NiLuJe/KindleTool (GPLv3), convert.c / kindle_tool.c / kindle_tool.h /
    /// kindle_table.h.
    /// </summary>
    public sealed class KindleUpdateImage
    {
        public const int RecoveryHeaderSize = 131072;
        public const int OtaV1HeaderSize = 64;

        private static readonly byte[] Gtop =
        {
            0xA7, 0xB7, 0x87, 0x97, 0xE7, 0xF7, 0xC7, 0xD7, 0x27, 0x37, 0x07, 0x17, 0x67, 0x77, 0x47, 0x57,
            0xA6, 0xB6, 0x86, 0x96, 0xE6, 0xF6, 0xC6, 0xD6, 0x26, 0x36, 0x06, 0x16, 0x66, 0x76, 0x46, 0x56,
            0xA5, 0xB5, 0x85, 0x95, 0xE5, 0xF5, 0xC5, 0xD5, 0x25, 0x35, 0x05, 0x15, 0x65, 0x75, 0x45, 0x55,
            0xA4, 0xB4, 0x84, 0x94, 0xE4, 0xF4, 0xC4, 0xD4, 0x24, 0x34, 0x04, 0x14, 0x64, 0x74, 0x44, 0x54,
            0xA3, 0xB3, 0x83, 0x93, 0xE3, 0xF3, 0xC3, 0xD3, 0x23, 0x33, 0x03, 0x13, 0x63, 0x73, 0x43, 0x53,
            0xA2, 0xB2, 0x82, 0x92, 0xE2, 0xF2, 0xC2, 0xD2, 0x22, 0x32, 0x02, 0x12, 0x62, 0x72, 0x42, 0x52,
            0xA1, 0xB1, 0x81, 0x91, 0xE1, 0xF1, 0xC1, 0xD1, 0x21, 0x31, 0x01, 0x11, 0x61, 0x71, 0x41, 0x51,
            0xA0, 0xB0, 0x80, 0x90, 0xE0, 0xF0, 0xC0, 0xD0, 0x20, 0x30, 0x00, 0x10, 0x60, 0x70, 0x40, 0x50,
            0xAF, 0xBF, 0x8F, 0x9F, 0xEF, 0xFF, 0xCF, 0xDF, 0x2F, 0x3F, 0x0F, 0x1F, 0x6F, 0x7F, 0x4F, 0x5F,
            0xAE, 0xBE, 0x8E, 0x9E, 0xEE, 0xFE, 0xCE, 0xDE, 0x2E, 0x3E, 0x0E, 0x1E, 0x6E, 0x7E, 0x4E, 0x5E,
            0xAD, 0xBD, 0x8D, 0x9D, 0xED, 0xFD, 0xCD, 0xDD, 0x2D, 0x3D, 0x0D, 0x1D, 0x6D, 0x7D, 0x4D, 0x5D,
            0xAC, 0xBC, 0x8C, 0x9C, 0xEC, 0xFC, 0xCC, 0xDC, 0x2C, 0x3C, 0x0C, 0x1C, 0x6C, 0x7C, 0x4C, 0x5C,
            0xAB, 0xBB, 0x8B, 0x9B, 0xEB, 0xFB, 0xCB, 0xDB, 0x2B, 0x3B, 0x0B, 0x1B, 0x6B, 0x7B, 0x4B, 0x5B,
            0xAA, 0xBA, 0x8A, 0x9A, 0xEA, 0xFA, 0xCA, 0xDA, 0x2A, 0x3A, 0x0A, 0x1A, 0x6A, 0x7A, 0x4A, 0x5A,
            0xA9, 0xB9, 0x89, 0x99, 0xE9, 0xF9, 0xC9, 0xD9, 0x29, 0x39, 0x09, 0x19, 0x69, 0x79, 0x49, 0x59,
            0xA8, 0xB8, 0x88, 0x98, 0xE8, 0xF8, 0xC8, 0xD8, 0x28, 0x38, 0x08, 0x18, 0x68, 0x78, 0x48, 0x58
        };

        private static readonly byte[] Ptog = BuildPtog();

        public bool Correct { get; private set; }
        public string Wrapper { get; private set; }
        public int SignatureCertificate { get; private set; }
        public int SignatureSize { get; private set; }
        public byte[] Signature { get; private set; }
        public string Magic { get; private set; }
        public string BundleType { get; private set; }
        public long HeaderOffset { get; private set; }
        public long PayloadOffset { get; private set; }
        public long PayloadSize { get; private set; }
        public ulong SourceRevision { get; private set; }
        public ulong TargetRevision { get; private set; }
        public ushort[] Devices { get; private set; }
        public string[] Metadata { get; private set; }
        public string HashHex { get; private set; }
        public uint Magic1 { get; private set; }
        public uint Magic2 { get; private set; }
        public uint Minor { get; private set; }
        public uint Platform { get; private set; }
        public uint HeaderRev { get; private set; }
        public uint Board { get; private set; }
        public uint Component { get; private set; }
        public uint Device { get; private set; }
        public bool Optional { get; private set; }
        public uint Critical { get; private set; }
        public uint Padding { get; private set; }

        private KindleUpdateImage()
        {
            Correct = true;
            Wrapper = "";
            SignatureCertificate = -1;
            Magic = "";
            BundleType = "";
            Devices = Array.Empty<ushort>();
            Metadata = Array.Empty<string>();
            HashHex = "";
        }

        public static byte DemungeByte(byte Value) => Gtop[Value];

        public static byte[] Demunge(byte[] Data)
        {
            if (Data == null)
                return null;
            var Result = new byte[Data.Length];
            for (var I = 0; I < Data.Length; I++)
                Result[I] = Gtop[Data[I]];
            return Result;
        }

        public static byte[] Munge(byte[] Data)
        {
            if (Data == null)
                return null;
            var Result = new byte[Data.Length];
            for (var I = 0; I < Data.Length; I++)
                Result[I] = Ptog[Data[I]];
            return Result;
        }

        public static KindleUpdateImage TryParse(byte[] Data) =>
            (Data == null) ? null : TryParse(new ImageData(Data));

        public static KindleUpdateImage TryParse(ImageData Image)
        {
            if (Image == null || Image.Length < 8)
                return null;

            try
            {
                var Result = new KindleUpdateImage();
                long Offset = 0;
                for (var Wrap = 0; Wrap < 4; Wrap++)
                {
                    byte[] First = Image.ReadArray(Offset, 4);
                    if (!Match(First, 0, "SP01"))
                        break;

                    if (Offset + 64 + 4 > Image.Length)
                        return null;
                    byte[] SigHead = Image.ReadArray(Offset, 64);
                    uint Cert = Le32(SigHead, 4);
                    int SigSize = (Cert == 0 || Cert == 1) ? 128 : ((Cert == 2) ? 256 : -1);
                    if (SigSize < 0 || Offset + 64 + SigSize + 4 > Image.Length)
                        return null;

                    Result.Wrapper = "SP01";
                    Result.SignatureCertificate = (int)Cert;
                    Result.SignatureSize = SigSize;
                    Result.Signature = Image.ReadArray(Offset + 64, SigSize);
                    Offset += 64 + SigSize;
                }

                byte[] MagicBytes = Image.ReadArray(Offset, 4);
                string Magic = Encoding.ASCII.GetString(MagicBytes);
                Result.Magic = Magic;
                Result.HeaderOffset = Offset;

                switch (Magic)
                {
                    case "FC04":
                    case "FD04":
                    case "FL01":
                        if (!ParseOtaV2(Result, Image, Offset))
                            return null;
                        break;
                    case "FC02":
                    case "FD03":
                        if (!ParseOtaV1(Result, Image, Offset))
                            return null;
                        break;
                    case "FB01":
                    case "FB02":
                        if (!ParseRecovery(Result, Image, Offset))
                            return null;
                        break;
                    case "FB03":
                        if (!ParseRecoveryV2(Result, Image, Offset))
                            return null;
                        break;
                    case "CB01":
                        if (!ParseComponent(Result, Image, Offset))
                            return null;
                        break;
                    default:
                        return null;
                }

                if (Result.PayloadSize <= 0)
                    return null;
                return Result;
            }
            catch
            {
                return null;
            }
        }

        private static bool ParseOtaV2(KindleUpdateImage Result, ImageData Image, long Offset)
        {
            if (Offset + 4 + 18 > Image.Length)
                return false;
            Result.BundleType = "OTA V2";
            byte[] First = Image.ReadArray(Offset + 4, 18);
            Result.SourceRevision = Le64(First, 0);
            Result.TargetRevision = Le64(First, 8);
            ushort NumDevices = Le16(First, 16);
            if (NumDevices > 1024)
                return false;

            long Pos = Offset + 22;
            if (Pos + NumDevices * 2L + 36 > Image.Length)
                return false;

            var Devices = new ushort[NumDevices];
            if (NumDevices > 0)
            {
                byte[] DevBytes = Image.ReadArray(Pos, NumDevices * 2);
                for (var I = 0; I < NumDevices; I++)
                    Devices[I] = Le16(DevBytes, I * 2);
                Pos += NumDevices * 2;
            }
            Result.Devices = Devices;

            byte[] Part2 = Image.ReadArray(Pos, 36);
            Pos += 36;
            Result.Critical = Part2[0];
            Result.Padding = Part2[1];
            byte[] Hash = new byte[32];
            Buffer.BlockCopy(Part2, 2, Hash, 0, 32);
            Result.HashHex = DecodeString(Hash);
            ushort NumMetadata = Le16(Part2, 34);
            if (NumMetadata > 1024)
                return false;

            var Metadata = new List<string>();
            for (var I = 0; I < NumMetadata; I++)
            {
                if (Pos + 2 > Image.Length)
                    return false;
                byte[] LenBytes = Image.ReadArray(Pos, 2);
                Pos += 2;
                int Len = (LenBytes[0] << 8) | LenBytes[1];
                if (Pos + Len > Image.Length)
                    return false;
                byte[] Raw = (Len > 0) ? Image.ReadArray(Pos, Len) : Array.Empty<byte>();
                Pos += Len;
                Metadata.Add(DecodeString(Raw));
            }
            Result.Metadata = Metadata.ToArray();
            Result.PayloadOffset = Pos;
            Result.PayloadSize = Image.Length - Pos;
            return true;
        }

        private static bool ParseOtaV1(KindleUpdateImage Result, ImageData Image, long Offset)
        {
            if (Offset + OtaV1HeaderSize > Image.Length)
                return false;
            Result.BundleType = "OTA V1";
            byte[] Head = Image.ReadArray(Offset + 4, 60);
            Result.SourceRevision = Le32(Head, 0);
            Result.TargetRevision = Le32(Head, 4);
            Result.Device = Le16(Head, 8);
            Result.Optional = Head[10] != 0;
            byte[] Hash = new byte[32];
            Buffer.BlockCopy(Head, 12, Hash, 0, 32);
            Result.HashHex = DecodeString(Hash);
            Result.PayloadOffset = Offset + OtaV1HeaderSize;
            Result.PayloadSize = Image.Length - Result.PayloadOffset;
            return true;
        }

        private static bool ParseRecovery(KindleUpdateImage Result, ImageData Image, long Offset)
        {
            if (Offset + RecoveryHeaderSize > Image.Length)
                return false;
            Result.BundleType = "Recovery";
            byte[] Head = Image.ReadArray(Offset + 4, 68);
            Result.Magic1 = Le32(Head, 44);
            Result.Magic2 = Le32(Head, 48);
            Result.Minor = Le32(Head, 52);
            Result.HashHex = DecodeString(Head, 12, 32);
            Result.HeaderRev = Le32(Head, 60);
            if (Result.HeaderRev == 2)
            {
                Result.TargetRevision = Le64(Head, 4);
                Result.Platform = Le32(Head, 56);
                Result.Board = Le32(Head, 64);
            }
            else
            {
                Result.Device = Le32(Head, 56);
            }
            Result.PayloadOffset = Offset + RecoveryHeaderSize;
            Result.PayloadSize = Image.Length - Result.PayloadOffset;
            return true;
        }

        private static bool ParseRecoveryV2(KindleUpdateImage Result, ImageData Image, long Offset)
        {
            if (Offset + RecoveryHeaderSize > Image.Length)
                return false;
            Result.BundleType = "Recovery V2";
            byte[] Head = Image.ReadArray(Offset + 4, 68);
            Result.TargetRevision = Le64(Head, 4);
            Result.HashHex = DecodeString(Head, 12, 32);
            Result.Magic1 = Le32(Head, 44);
            Result.Magic2 = Le32(Head, 48);
            Result.Minor = Le32(Head, 52);
            Result.Platform = Le32(Head, 56);
            Result.HeaderRev = Le32(Head, 60);
            Result.Board = Le32(Head, 64);
            Result.PayloadOffset = Offset + RecoveryHeaderSize;
            Result.PayloadSize = Image.Length - Result.PayloadOffset;
            return true;
        }

        private static bool ParseComponent(KindleUpdateImage Result, ImageData Image, long Offset)
        {
            if (Offset + RecoveryHeaderSize > Image.Length)
                return false;
            Result.BundleType = "Component";
            byte[] Head = Image.ReadArray(Offset + 4, 96);
            Result.SourceRevision = Le64(Head, 0);
            Result.TargetRevision = Le64(Head, 8);
            byte[] Hash = new byte[64];
            Buffer.BlockCopy(Head, 16, Hash, 0, 64);
            Result.HashHex = Encoding.ASCII.GetString(Hash).TrimEnd('\0');
            Result.Component = Le32(Head, 80);
            Result.Platform = Le32(Head, 84);
            Result.HeaderRev = Le32(Head, 88);
            uint NumDevices = Le32(Head, 92);
            if (NumDevices > 1024 || 96L + NumDevices * 2L > 131068)
                return false;
            var Devices = new ushort[NumDevices];
            if (NumDevices > 0)
            {
                byte[] DevBytes = Image.ReadArray(Offset + 4 + 96, (int)NumDevices * 2);
                for (var I = 0; I < NumDevices; I++)
                    Devices[I] = Le16(DevBytes, I * 2);
            }
            Result.Devices = Devices;
            Result.PayloadOffset = Offset + RecoveryHeaderSize;
            Result.PayloadSize = Image.Length - Result.PayloadOffset;
            return true;
        }

        private static string DecodeString(byte[] Data) => DecodeString(Data, 0, Data.Length);

        private static string DecodeString(byte[] Data, int Offset, int Length)
        {
            var Decoded = new byte[Length];
            for (var I = 0; I < Length; I++)
                Decoded[I] = Gtop[Data[Offset + I]];
            return Encoding.ASCII.GetString(Decoded).TrimEnd('\0');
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

        private static ushort Le16(byte[] Data, int Offset) =>
            (ushort)(Data[Offset] | (Data[Offset + 1] << 8));

        private static uint Le32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));

        private static ulong Le64(byte[] Data, int Offset) =>
            (ulong)Le32(Data, Offset) | ((ulong)Le32(Data, Offset + 4) << 32);

        private static byte[] BuildPtog()
        {
            var Inverted = new byte[256];
            for (var I = 0; I < 256; I++)
                Inverted[Gtop[I]] = (byte)I;
            return Inverted;
        }
    }

    /// <summary>
    /// Read-only random-access view that demunges (XOR/palette substitution) a
    /// Kindle payload window on the fly, so large updates don't need to be
    /// materialized until a reader actually asks for their bytes.
    /// </summary>
    public sealed class KindleDemungeStore : IRandomAccessStore
    {
        private readonly ImageData Source;
        private readonly long BaseOffset;
        private readonly long LengthValue;

        public KindleDemungeStore(ImageData Source, long Offset, long Length)
        {
            this.Source = Source ?? throw new ArgumentNullException(nameof(Source));
            BaseOffset = Offset;
            LengthValue = Length;
        }

        public long Length => LengthValue;

        public void Read(long Offset, byte[] Buffer, int BufferOffset, int Count)
        {
            if (Offset < 0 || Count < 0 || Offset + Count > LengthValue)
                throw new ArgumentOutOfRangeException(nameof(Offset));
            if (Count == 0)
                return;
            byte[] Raw = Source.ReadArray(BaseOffset + Offset, Count);
            for (var I = 0; I < Count; I++)
                Buffer[BufferOffset + I] = KindleUpdateImage.DemungeByte(Raw[I]);
        }

        public void Write(long Offset, byte[] Buffer, int BufferOffset, int Count) =>
            throw new NotSupportedException("Read-only store");

        public void Dispose() { }
    }
}
