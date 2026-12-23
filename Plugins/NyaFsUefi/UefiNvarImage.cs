using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsUefi
{
    /// <summary>
    /// UEFI NVRAM variable store (NVAR) parser.
    ///
    /// A store is a plain sequence of text-free NVAR records starting at
    /// offset 0 (no store header), followed by erased/free space:
    ///   "NVAR" (4), TotalSize u16 LE, Reserved[3], Attributes u8
    /// Attributes bits (uefi-firmware-parser names):
    ///   0x01 RT, 0x02 DESC_ASCII, 0x04 GUID, 0x08 DATA, 0x10 EXTHDR,
    ///   0x20 HER, 0x40 AUTHWD, 0x80 VLD.
    /// Then optional 16-byte VendorGuid when GUID is set, otherwise one
    /// reserved byte; then either variable data directly (DATA attribute,
    /// data-only record) or the name (ASCII NUL-terminated when DESC_ASCII,
    /// else UTF-16LE NUL-terminated on an even offset) followed by data.
    /// Trailing bytes after the last parsed record are reported as free space.
    ///
    /// Reference: uefi-firmware-parser uefi_firmware/uefi.py
    /// (NVARVariableHeaderType / NVARVariable / NVARVariableStore), used as
    /// an independent oracle for the fixture.
    /// </summary>
    public sealed class UefiNvarImage
    {
        public const int MaxSize = 128 * 1024 * 1024;
        public const int HeaderSize = 10;
        public const int GuidSize = 16;
        public const string Magic = "NVAR";

        public sealed class Variable
        {
            public int Index;
            public int Offset;
            public int TotalSize;
            public byte Attributes;
            public bool HasGuid;
            public string Guid;
            public byte[] GuidBytes;
            public bool IsDataOnly;
            public bool IsAsciiName;
            public string Name;
            public byte[] NameBytes;
            public int NameOffset;
            public int DataOffset;
            public byte[] Data;
            public bool IsValid => (Attributes & 0x80) != 0;
        }

        public readonly byte[] Raw;
        public readonly Variable[] Variables;
        public readonly bool Complete;
        public readonly int FreeSpaceOffset;

        public int FreeSpaceLength => (Raw != null) ? Math.Max(0, Raw.Length - FreeSpaceOffset) : 0;

        private UefiNvarImage(byte[] Raw, Variable[] Variables, bool Complete, int FreeSpaceOffset)
        {
            this.Raw = Raw;
            this.Variables = Variables;
            this.Complete = Complete;
            this.FreeSpaceOffset = FreeSpaceOffset;
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static UefiNvarImage TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < HeaderSize) || (Data.Length > MaxSize))
                return null;
            if ((Data[0] != (byte)'N') || (Data[1] != (byte)'V') ||
                (Data[2] != (byte)'A') || (Data[3] != (byte)'R'))
                return null;

            var Variables = new List<Variable>();
            int Offset = 0;
            bool Complete = true;
            int Guard = 0;

            while (Offset + 4 <= Data.Length)
            {
                if (++Guard > Data.Length)
                {
                    Complete = false;
                    break;
                }
                if ((Data[Offset] != (byte)'N') || (Data[Offset + 1] != (byte)'V') ||
                    (Data[Offset + 2] != (byte)'A') || (Data[Offset + 3] != (byte)'R'))
                    break; // free space / erased tail

                if (Offset + HeaderSize > Data.Length)
                {
                    Complete = false;
                    break;
                }
                int TotalSize = Data[Offset + 4] | (Data[Offset + 5] << 8);
                if ((TotalSize < HeaderSize) || (Offset + TotalSize > Data.Length))
                {
                    Complete = false;
                    break;
                }
                int End = Offset + TotalSize;
                byte Attrs = Data[Offset + 9];
                bool HasGuid = (Attrs & 0x04) != 0;
                bool AsciiName = (Attrs & 0x02) != 0;
                bool DataOnly = (Attrs & 0x08) != 0;
                int Pos = Offset + HeaderSize;
                byte[] GuidBytes = null;
                string Guid = null;

                if (HasGuid)
                {
                    if (Pos + GuidSize > End)
                    {
                        Complete = false;
                        break;
                    }
                    GuidBytes = new byte[GuidSize];
                    Buffer.BlockCopy(Data, Pos, GuidBytes, 0, GuidSize);
                    Guid = new Guid(GuidBytes).ToString("D");
                    Pos += GuidSize;
                }
                else
                {
                    if (Pos + 1 > End)
                    {
                        Complete = false;
                        break;
                    }
                    Pos += 1; // parser increments by one when no GUID is present
                }

                string Name = null;
                byte[] NameBytes = null;
                int NameOffset = Pos;

                if (!DataOnly)
                {
                    if (AsciiName)
                    {
                        int Nul = -1;
                        for (int I = Pos; I < End; I++)
                            if (Data[I] == 0)
                            {
                                Nul = I;
                                break;
                            }
                        if (Nul < 0)
                        {
                            Complete = false;
                            break;
                        }
                        int Len = Nul - Pos;
                        NameBytes = new byte[Len];
                        if (Len > 0)
                            Buffer.BlockCopy(Data, Pos, NameBytes, 0, Len);
                        Pos = Nul + 1;
                        Name = DecodeLatin1(NameBytes);
                    }
                    else
                    {
                        int Zero = -1;
                        for (int I = Pos; (I + 1) < End; I += 2)
                            if ((Data[I] == 0) && (Data[I + 1] == 0))
                            {
                                Zero = I;
                                break;
                            }
                        if (Zero < 0)
                        {
                            Complete = false;
                            break;
                        }
                        int Len = Zero - Pos;
                        NameBytes = new byte[Len];
                        if (Len > 0)
                            Buffer.BlockCopy(Data, Pos, NameBytes, 0, Len);
                        Pos = Zero + 2;
                        try
                        {
                            Name = new UnicodeEncoding(false, true, true).GetString(NameBytes);
                        }
                        catch
                        {
                            Name = null;
                            Complete = false;
                        }
                        if (String.IsNullOrEmpty(Name))
                        {
                            Name = null;
                            Complete = false;
                        }
                    }
                }

                int DataLen = End - Pos;
                byte[] VarData = new byte[DataLen];
                if (DataLen > 0)
                    Buffer.BlockCopy(Data, Pos, VarData, 0, DataLen);

                Variables.Add(new Variable
                {
                    Index = Variables.Count,
                    Offset = Offset,
                    TotalSize = TotalSize,
                    Attributes = Attrs,
                    HasGuid = HasGuid,
                    Guid = Guid,
                    GuidBytes = GuidBytes,
                    IsDataOnly = DataOnly,
                    IsAsciiName = AsciiName,
                    Name = Name,
                    NameBytes = NameBytes,
                    NameOffset = NameOffset,
                    DataOffset = Pos,
                    Data = VarData
                });
                Offset = End;
            }

            if (Variables.Count == 0)
                return null;
            return new UefiNvarImage(Data, Variables.ToArray(), Complete, Offset);
        }

        private static string DecodeLatin1(byte[] Bytes)
        {
            if ((Bytes == null) || (Bytes.Length == 0))
                return null;
            var Builder = new StringBuilder(Bytes.Length);
            foreach (byte B in Bytes)
                Builder.Append((char)B);
            return Builder.ToString();
        }
    }
}
