using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace NyaFsDLink
{
    /// <summary>
    /// Tenvis camera firmware PK2 container (GM812x/Hi351x/DM365).
    ///
    /// 28-byte header: "PK2\0", camera type, creation timestamp, version[4],
    /// reserved[8], section count. Each section has a 24-byte header
    /// ("FILE" or "CMD\0", MD5[16], payload size), followed by:
    ///   FILE: u32 filename length, filename (incl. NUL), u32 data length,
    ///         data XORed with xortab[j % 8] (per 4000-byte chunk),
    ///         MD5 covers [name length][name][data length][plain data];
    ///   CMD:  plaintext command bytes XORed the same way, MD5 = MD5(plain).
    /// Algorithm/format: dose.0wnz.at/ipcams/tenvis_pack.c (leecher@dose.0wnz.at).
    /// </summary>
    public sealed class TenvisPk2Image
    {
        public const int HeaderSize = 28;
        public const int SectionHeaderSize = 24;
        public const int XorChunkSize = 4000;
        public const int MaxSections = 1024;

        private static readonly byte[] Magic = { (byte)'P', (byte)'K', (byte)'2', 0 };
        private static readonly byte[] XorTab = { 0xA1, 0x83, 0x24, 0x78, 0xB3, 0x41, 0x43, 0x56 };

        public sealed class Section
        {
            public int Index;
            public string Kind;
            public string Name;
            public byte[] Data;
            public bool HashOk;
        }

        public readonly bool Correct;
        public readonly uint CameraType;
        public readonly string CameraName;
        public readonly uint Creation;
        public readonly byte[] Version;
        public readonly uint Reserved;
        public readonly int NumSections;
        public readonly Section[] Sections;

        private TenvisPk2Image(uint CameraType, uint Creation, byte[] Version, uint Reserved,
            int NumSections, Section[] Sections)
        {
            this.CameraType = CameraType;
            this.CameraName = CameraNameFor(CameraType);
            this.Creation = Creation;
            this.Version = Version;
            this.Reserved = Reserved;
            this.NumSections = NumSections;
            this.Sections = Sections;
            Correct = true;
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static string CameraNameFor(uint Type)
        {
            switch (Type)
            {
                case 8126: return "GM8126";
                case 8128: return "GM8128";
                case 3516: return "Hi3516";
                case 0: return "Hi3510";
                case 365: return "DM365";
                case 3512: return "Hi3512";
                default: return Type.ToString();
            }
        }

        public static TenvisPk2Image TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < HeaderSize + SectionHeaderSize) ||
                !DLinkCrypto.StartsWith(Data, 0, Magic))
                return null;

            var CameraType = ReadLe32(Data, 4);
            var Creation = ReadLe32(Data, 8);
            var Version = new byte[4];
            Buffer.BlockCopy(Data, 12, Version, 0, 4);
            var Reserved = ReadLe32(Data, 16); // 8 reserved bytes: keep low dword as field
            var Count = ReadLe32(Data, 24);
            if ((Count == 0) || (Count > MaxSections))
                return null;

            var Cursor = HeaderSize;
            var Sections = new List<Section>((int)Count);
            for (var I = 0; I < (int)Count; I++)
            {
                if (Cursor + SectionHeaderSize > Data.Length)
                    return null;
                var Kind = Encoding.ASCII.GetString(Data, Cursor, 4).TrimEnd('\0');
                var Hash = new byte[16];
                Buffer.BlockCopy(Data, Cursor + 4, Hash, 0, 16);
                var PayloadSize = ReadLe32(Data, Cursor + 20);
                Cursor += SectionHeaderSize;

                if (IsKind(Kind, "FILE"))
                {
                    if (Cursor + 4 > Data.Length)
                        return null;
                    var NameLength = ReadLe32(Data, Cursor);
                    if ((NameLength == 0) || (NameLength > 4096) ||
                        (long)Cursor + 4 + NameLength + 4 > Data.Length)
                        return null;
                    var NameOffset = Cursor + 4;
                    var NameBytes = new byte[NameLength];
                    Buffer.BlockCopy(Data, NameOffset, NameBytes, 0, (int)NameLength);
                    var NameEnd = Array.IndexOf(NameBytes, (byte)0);
                    if (NameEnd < 0)
                        NameEnd = NameBytes.Length;
                    var Name = Encoding.UTF8.GetString(NameBytes, 0, NameEnd);
                    if (Name.Length == 0)
                        return null;

                    var DataLengthOffset = NameOffset + (int)NameLength;
                    var DataLength = ReadLe32(Data, DataLengthOffset);
                    var CipherOffset = DataLengthOffset + 4;
                    if ((ulong)NameLength + 8 + DataLength != PayloadSize ||
                        (long)CipherOffset + DataLength > Data.Length)
                        return null;

                    var Plain = new byte[(int)DataLength];
                    Decrypt(Data, CipherOffset, (int)DataLength, Plain, 0);

                    bool HashOk;
                    using (var Md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5))
                    {
                        Md5.AppendData(Data, Cursor, 4 + (int)NameLength + 4);
                        Md5.AppendData(Plain);
                        HashOk = SameBytes(Md5.GetHashAndReset(), Hash);
                    }
                    if (!HashOk)
                        return null;

                    Sections.Add(new Section
                    {
                        Index = I, Kind = "FILE", Name = Name,
                        Data = Plain, HashOk = HashOk
                    });
                    Cursor = (int)(CipherOffset + DataLength);
                }
                else if (IsKind(Kind, "CMD"))
                {
                    if ((long)Cursor + PayloadSize > Data.Length)
                        return null;
                    var Plain = new byte[(int)PayloadSize];
                    Decrypt(Data, Cursor, (int)PayloadSize, Plain, 0);
                    bool HashOk;
                    using (var Md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5))
                    {
                        Md5.AppendData(Plain);
                        HashOk = SameBytes(Md5.GetHashAndReset(), Hash);
                    }
                    if (!HashOk)
                        return null;

                    var End = Array.IndexOf(Plain, (byte)0);
                    if (End < 0)
                        End = Plain.Length;
                    var Command = Encoding.UTF8.GetString(Plain, 0, End);
                    Sections.Add(new Section
                    {
                        Index = I, Kind = "CMD", Name = Command,
                        Data = Plain, HashOk = HashOk
                    });
                    Cursor += (int)PayloadSize;
                }
                else
                {
                    return null;
                }
            }

            return new TenvisPk2Image(CameraType, Creation, Version, Reserved, (int)Count, Sections.ToArray());
        }

        private static bool IsKind(string Kind, string Expected)
        {
            if (Kind == "CMD " || Kind == "CMD") return Expected == "CMD";
            return Kind == Expected;
        }

        private static void Decrypt(byte[] Data, int Offset, int Length, byte[] Output, int OutputOffset)
        {
            for (var I = 0; I < Length; I++)
                Output[OutputOffset + I] = (byte)(Data[Offset + I] ^ XorTab[(I % XorChunkSize) % XorTab.Length]);
        }

        private static bool SameBytes(byte[] A, byte[] B)
        {
            if ((A == null) || (B == null) || (A.Length != B.Length))
                return false;
            for (var I = 0; I < A.Length; I++)
                if (A[I] != B[I])
                    return false;
            return true;
        }

        private static uint ReadLe32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));
    }
}
