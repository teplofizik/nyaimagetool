using NyaFs.ImageFormat;
using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace NyaFsSony
{
    /// <summary>
    /// Sony camera firmware update (the `FirmwareData_*.dat` file produced by the
    /// official updater). The DAT container holds a `UDTRFIRM` FDAT payload that is
    /// encrypted with a per-SoC crypter. This implementation supports the 3rd
    /// generation double-AES crypter (`CXD90014`, used by the A6000/A6300 family)
    /// and exposes the inner `firmware.tar` and `updater.img` (cramfs).
    ///
    /// Format reference: ma1co/fwtool.py (MIT), `fwtool/sony/dat.py` and
    /// `fwtool/sony/fdat.py`. Read-only: the package is signed only by CRC32 and
    /// is never rebuilt here.
    /// </summary>
    public sealed class SonyDatImage
    {
        public const int DatHeaderSize = 8;
        public const int EncryptedBlockSize = 1024;
        public const int FdatHeaderSize = 0x200;
        public const int MaxFileSystems = 28;

        private const uint DatDataVersion = 0x0100;
        private const uint DatProtocolVersion = 0x0100;

        private static readonly byte[] DatMagic =
        {
            0x89, 0x55, 0x46, 0x55, 0x0D, 0x0A, 0x1A, 0x0A
        };

        private static readonly byte[] FdatMagic = Encoding.ASCII.GetBytes("UDTRFIRM");
        private static readonly byte[] FdatVersion = Encoding.ASCII.GetBytes("0100");

        // AES-ECB keys from fwtool.py (MIT). key_aes is shared with CXD4132.
        private static readonly byte[] KeyAes =
        {
            0xE3, 0xB0, 0xC4, 0x42, 0x98, 0xFC, 0x1C, 0x14,
            0x9A, 0xFB, 0xF4, 0xC8, 0x99, 0x6F, 0xB9, 0x24
        };

        private static readonly byte[] KeyCxd90014 =
        {
            0xE8, 0xB0, 0x88, 0x6D, 0x97, 0x18, 0x4F, 0x1F,
            0x65, 0xC7, 0x67, 0xF7, 0x93, 0x99, 0x65, 0xBF
        };

        public readonly bool Correct;
        public readonly ImageData Raw;
        public readonly bool IsLens;
        public readonly uint DataVersion;
        public readonly uint ProtocolVersion;
        public readonly (int Vid, int Pid)[] NormalUsbDescriptors = Array.Empty<(int, int)>();
        public readonly (int Vid, int Pid)[] UpdaterUsbDescriptors = Array.Empty<(int, int)>();
        public readonly string Crypter = "CXD90014";
        public readonly uint FdatChecksum;
        public readonly byte VersionMajor;
        public readonly byte VersionMinor;
        public readonly int Model;
        public readonly int Region;
        public readonly long FirmwareOffset;
        public readonly long FirmwareSize;
        public readonly long UpdaterOffset;
        public readonly long UpdaterSize;
        public readonly byte[] FirmwareTar;
        public readonly byte[] UpdaterImg;

        private SonyDatImage(ImageData Raw, bool IsLens, uint DataVersion, uint ProtocolVersion,
            (int, int)[] Normal, (int, int)[] Updater, uint FdatChecksum,
            byte VersionMajor, byte VersionMinor, int Model, int Region,
            long FirmwareOffset, long FirmwareSize, long UpdaterOffset, long UpdaterSize,
            byte[] FirmwareTar, byte[] UpdaterImg)
        {
            this.Raw = Raw;
            this.IsLens = IsLens;
            this.DataVersion = DataVersion;
            this.ProtocolVersion = ProtocolVersion;
            this.NormalUsbDescriptors = Normal;
            this.UpdaterUsbDescriptors = Updater;
            this.FdatChecksum = FdatChecksum;
            this.VersionMajor = VersionMajor;
            this.VersionMinor = VersionMinor;
            this.Model = Model;
            this.Region = Region;
            this.FirmwareOffset = FirmwareOffset;
            this.FirmwareSize = FirmwareSize;
            this.UpdaterOffset = UpdaterOffset;
            this.UpdaterSize = UpdaterSize;
            this.FirmwareTar = FirmwareTar;
            this.UpdaterImg = UpdaterImg;
            Correct = true;
        }

        public string Version => VersionMajor + "." + VersionMinor.ToString("x2");
        public bool IsAccessory => (Model & 0xFF0000) == 0xA00000;

        private sealed class Chunks
        {
            public readonly Dictionary<string, (long Offset, long Size)> Items =
                new Dictionary<string, (long, long)>(StringComparer.Ordinal);
            public long DendOffset = -1;
        }

        /// <summary>
        /// Fast check used by the inspector: DAT magic, chunk structure and the
        /// first FDAT block. The full decrypt/CRC check runs in <see cref="TryParse"/>.
        /// </summary>
        public static bool Probe(ImageData Data)
        {
            var Chunks = ReadChunks(Data);
            if ((Chunks == null) || !Chunks.Items.ContainsKey("DATV") || !Chunks.Items.ContainsKey("FDAT"))
                return false;

            var Fdat = Chunks.Items["FDAT"];
            if ((Fdat.Size < EncryptedBlockSize) || (Fdat.Size % EncryptedBlockSize != 0))
                return false;

            try
            {
                var Plain = DecryptFdatBlock(Data, Fdat.Offset, 0);
                return (Plain != null) && StartsWith(Plain, 4, FdatMagic);
            }
            catch
            {
                return false;
            }
        }

        public static bool Detect(ImageData Data) => Probe(Data);

        public static SonyDatImage TryParse(ImageData Data)
        {
            var Chunks = ReadChunks(Data);
            if ((Chunks == null) || (Chunks.DendOffset < 0))
                return null;

            // DAT trailing CRC32 covers everything before the DEND chunk header.
            var StoredCrc = ReadBe32(Data.ReadArray(Chunks.DendOffset + 8, 4), 0);
            var CalculatedCrc = Crc32(Data, 0, Chunks.DendOffset);
            if (StoredCrc != CalculatedCrc)
                return null;

            if (!Chunks.Items.TryGetValue("DATV", out var Datv) ||
                !Chunks.Items.TryGetValue("PROV", out var Prov) ||
                !Chunks.Items.TryGetValue("UDID", out var Udid) ||
                !Chunks.Items.TryGetValue("FDAT", out var Fdat))
                return null;

            var DatvData = Data.ReadArray(Datv.Offset, Datv.Size);
            if (DatvData.Length < 4)
                return null;
            var DataVersion = ReadBe16(DatvData, 0);
            var IsLensValue = ReadBe16(DatvData, 2);
            if ((DataVersion != DatDataVersion) || (IsLensValue > 1))
                return null;

            var ProvData = Data.ReadArray(Prov.Offset, Prov.Size);
            if ((ProvData.Length < 2) || (ReadBe16(ProvData, 0) != DatProtocolVersion))
                return null;

            var UdidData = Data.ReadArray(Udid.Offset, Udid.Size);
            if (UdidData.Length < 4)
                return null;
            var DescriptorCount = ReadBe32(UdidData, 0);
            if ((DescriptorCount > 256) || (UdidData.Length < 4 + DescriptorCount * 8))
                return null;

            var Normal = new List<(int, int)>();
            var Updater = new List<(int, int)>();
            for (var I = 0; I < DescriptorCount; I++)
            {
                var Base = 4 + I * 8;
                var Pid = ReadBe16(UdidData, Base);
                var Vid = ReadBe16(UdidData, Base + 2);
                var Mode = UdidData[Base + 4];
                if (Mode == 1)
                    Normal.Add((Vid, Pid));
                else if (Mode == 2)
                    Updater.Add((Vid, Pid));
                else
                    return null;
            }

            if ((Fdat.Size < EncryptedBlockSize) || (Fdat.Size % EncryptedBlockSize != 0) ||
                (Fdat.Size > Int32.MaxValue))
                return null;

            var Plain = DecryptFdat(Data, Fdat.Offset, Fdat.Size);
            if (Plain == null)
                return null;

            if (Plain.Length < FdatHeaderSize)
                return null;
            if (!StartsWith(Plain, 0, FdatMagic))
                return null;
            if (!StartsWith(Plain, 0x0C, FdatVersion))
                return null;
            if ((Plain[0x10] != (byte)'U') || (Plain[0x14] != (byte)'N'))
                return null;

            var FdatChecksum = ReadLe32(Plain, 0x08);
            if (Crc32(Plain, 0x0C, FdatHeaderSize - 0x0C) != FdatChecksum)
                return null;

            var VersionMinor = Plain[0x20];
            var VersionMajor = Plain[0x21];
            var Model = (int)ReadLe32(Plain, 0x24);
            var Region = (int)ReadLe32(Plain, 0x28);
            var FirmwareOffset = ReadLe32(Plain, 0x30);
            var FirmwareSize = ReadLe32(Plain, 0x34);

            long UpdaterOffset = -1;
            long UpdaterSize = 0;
            for (var I = 0; I < MaxFileSystems; I++)
            {
                var Base = 0x40 + I * 0x10;
                if (Base + 0x10 > FdatHeaderSize)
                    break;
                if (Plain[Base] != (byte)'U')
                    continue;
                UpdaterOffset = ReadLe32(Plain, Base + 4);
                UpdaterSize = ReadLe32(Plain, Base + 8);
                break;
            }

            if ((FirmwareOffset < FdatHeaderSize) || (FirmwareSize <= 0) ||
                (FirmwareOffset + FirmwareSize > Plain.Length))
                return null;
            if ((UpdaterOffset < FdatHeaderSize) || (UpdaterSize <= 0) ||
                (UpdaterOffset + UpdaterSize > Plain.Length))
                return null;

            var FirmwareTar = new byte[FirmwareSize];
            var UpdaterImg = new byte[UpdaterSize];
            Buffer.BlockCopy(Plain, (int)FirmwareOffset, FirmwareTar, 0, FirmwareTar.Length);
            Buffer.BlockCopy(Plain, (int)UpdaterOffset, UpdaterImg, 0, UpdaterImg.Length);

            return new SonyDatImage(Data, IsLensValue == 1, DataVersion, ReadBe16(ProvData, 0),
                Normal.ToArray(), Updater.ToArray(), FdatChecksum, VersionMajor, VersionMinor,
                Model, Region, FirmwareOffset, FirmwareSize, UpdaterOffset, UpdaterSize,
                FirmwareTar, UpdaterImg);
        }

        private static Chunks ReadChunks(ImageData Data)
        {
            if ((Data == null) || (Data.Length < DatHeaderSize + 8))
                return null;

            var Header = Data.ReadArray(0, DatHeaderSize);
            if (!StartsWith(Header, 0, DatMagic))
                return null;

            var Result = new Chunks();
            long Offset = DatHeaderSize;
            while (Offset + 8 <= Data.Length)
            {
                var ChunkHeader = Data.ReadArray(Offset, 8);
                var Size = ReadBe32(ChunkHeader, 0);
                var Type = Encoding.ASCII.GetString(ChunkHeader, 4, 4);
                Offset += 8;

                if (Size > Data.Length - Offset)
                    return null;

                Result.Items[Type] = (Offset, Size);

                if (Type == "DEND")
                {
                    Result.DendOffset = Offset - 8;
                    if (Size < 4)
                        return null;
                    return Result;
                }

                Offset += Size;
            }

            return null;
        }

        private static byte[] DecryptFdat(ImageData Data, long Offset, long Length)
        {
            using var Aes1 = Aes.Create();
            Aes1.Mode = CipherMode.ECB;
            Aes1.Padding = PaddingMode.None;
            Aes1.Key = KeyAes;

            using var Aes2 = Aes.Create();
            Aes2.Mode = CipherMode.ECB;
            Aes2.Padding = PaddingMode.None;
            Aes2.Key = KeyCxd90014;

            var BlockCount = (int)(Length / EncryptedBlockSize);
            using var Output = new MemoryStream(BlockCount * (EncryptedBlockSize - 4));

            for (var I = 0; I < BlockCount; I++)
            {
                var Plain = DecryptBlock(Data, Offset + I * EncryptedBlockSize, I, Aes1, Aes2);
                if (Plain == null)
                    return null;

                var Checksum = ReadLe16(Plain, 0);
                var SizeAndEnd = ReadLe16(Plain, 2);
                var Size = SizeAndEnd & 0x7FFF;
                var End = (SizeAndEnd & 0x8000) != 0;

                if (Sum16Le(Plain, 2, EncryptedBlockSize - 2) != Checksum)
                    return null;
                if (End != (I == BlockCount - 1))
                    return null;
                if (Size > EncryptedBlockSize - 4)
                    return null;

                Output.Write(Plain, 4, Size);
            }

            return Output.ToArray();
        }

        private static byte[] DecryptFdatBlock(ImageData Data, long Offset, int Index)
        {
            using var Aes1 = Aes.Create();
            Aes1.Mode = CipherMode.ECB;
            Aes1.Padding = PaddingMode.None;
            Aes1.Key = KeyAes;

            using var Aes2 = Aes.Create();
            Aes2.Mode = CipherMode.ECB;
            Aes2.Padding = PaddingMode.None;
            Aes2.Key = KeyCxd90014;

            return DecryptBlock(Data, Offset, Index, Aes1, Aes2);
        }

        private static byte[] DecryptBlock(ImageData Data, long Offset, int Index,
            Aes Aes1, Aes Aes2)
        {
            if (Offset + EncryptedBlockSize > Data.Length)
                return null;

            var Encrypted = Data.ReadArray(Offset, EncryptedBlockSize);
            var First = Aes1.DecryptEcb(Encrypted, PaddingMode.None);
            var Second = Aes2.DecryptEcb(First, PaddingMode.None);

            var Plain = new byte[EncryptedBlockSize];
            if (Index == 0)
            {
                Buffer.BlockCopy(First, 0, Plain, 0, 512);
                Buffer.BlockCopy(Second, 512, Plain, 512, EncryptedBlockSize - 512);
            }
            else
            {
                Buffer.BlockCopy(Second, 0, Plain, 0, EncryptedBlockSize);
            }

            return Plain;
        }

        private static uint Sum16Le(byte[] Data, int Offset, int Length)
        {
            uint Sum = 0;
            for (var I = 0; I + 1 < Length; I += 2)
                Sum += (uint)(Data[Offset + I] | (Data[Offset + I + 1] << 8));
            return Sum & 0xFFFF;
        }

        private static bool StartsWith(byte[] Data, int Offset, byte[] Needle)
        {
            if (Offset + Needle.Length > Data.Length)
                return false;
            for (var I = 0; I < Needle.Length; I++)
                if (Data[Offset + I] != Needle[I])
                    return false;
            return true;
        }

        private static ushort ReadBe16(byte[] Data, int Offset) =>
            (ushort)((Data[Offset] << 8) | Data[Offset + 1]);

        private static ushort ReadLe16(byte[] Data, int Offset) =>
            (ushort)(Data[Offset] | (Data[Offset + 1] << 8));

        private static uint ReadBe32(byte[] Data, int Offset) =>
            (uint)((Data[Offset] << 24) | (Data[Offset + 1] << 16) | (Data[Offset + 2] << 8) | Data[Offset + 3]);

        private static uint ReadLe32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));

        private static readonly uint[] CrcTable = BuildCrcTable();

        private static uint Crc32(ImageData Data, long Offset, long Length)
        {
            const int ChunkSize = 1 << 20;
            var Crc = 0xFFFFFFFFu;
            long Position = 0;
            while (Position < Length)
            {
                var Count = (int)Math.Min(ChunkSize, Length - Position);
                var Chunk = Data.ReadArray(Offset + Position, Count);
                for (var I = 0; I < Count; I++)
                    Crc = CrcTable[(Crc ^ Chunk[I]) & 0xFF] ^ (Crc >> 8);
                Position += Count;
            }
            return Crc ^ 0xFFFFFFFFu;
        }

        private static uint Crc32(byte[] Data, int Offset, int Length)
        {
            var Crc = 0xFFFFFFFFu;
            for (var I = 0; I < Length; I++)
                Crc = CrcTable[(Crc ^ Data[Offset + I]) & 0xFF] ^ (Crc >> 8);
            return Crc ^ 0xFFFFFFFFu;
        }

        private static uint[] BuildCrcTable()
        {
            var Table = new uint[256];
            for (uint I = 0; I < 256; I++)
            {
                var Value = I;
                for (var Bit = 0; Bit < 8; Bit++)
                    Value = ((Value & 1) != 0) ? (0xEDB88320u ^ (Value >> 1)) : (Value >> 1);
                Table[I] = Value;
            }
            return Table;
        }
    }
}
