using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsDLink
{
    /// <summary>
    /// Older D-Link DLK encrypted firmware (DIR-850L B1 and related models).
    /// Two 0x50-byte "DLK" headers: header 1 is followed by a signature of
    /// header1.size (0x2C) bytes, header 2 carries the block size (0x10, plus
    /// 0x20) and payload size (0x2C). The payload is a sequence of blocks,
    /// each 16-byte IV followed by AES-256-CBC/PKCS7 ciphertext; the key is one
    /// of the 16 public MH01 delink password strings used as raw ASCII bytes.
    /// Algorithm/keys: devttys0/delink (MIT).
    /// </summary>
    public sealed class DLinkDlkEncryptedImage
    {
        public const int HeaderSize = 0x50;
        public const int BlockSizeOffset = 0x10;
        public const int PayloadSizeOffset = 0x2C;
        public const int BlockPadding = 0x20;
        public const int IvSize = 16;

        private static readonly byte[] Magic = { (byte)'D', (byte)'L', (byte)'K' };

        private static readonly KeyEntry[] KnownKeys =
        {
            new KeyEntry("044b4e59846ecee953662ff2238fcc23", "E15 v1.00 - v1.20"),
            new KeyEntry("927fc5786df1a9557524a0289e1e3f3b", "E15 > v1.20"),
            new KeyEntry("4d5ee2c8b5d0fdd9a9a2d351ba897752", "E30 v1.00 - v1.10"),
            new KeyEntry("238a29b9432f688e30b701548c753146", "E30 > v1.10"),
            new KeyEntry("a4f7c17c3e0aa4532c2024ce6ac5f17c", "R12 v1.00 - v1.10"),
            new KeyEntry("6b5a65dbc1ebc492ac6d8efbbb59ae09", "R12 > v1.10"),
            new KeyEntry("70070e579f97548a96a7794d4d779376", "R15 v1.00 - v1.20"),
            new KeyEntry("7b4df82f7f042b9d0b40971be0ff53c4", "R15 > v1.20"),
            new KeyEntry("6276ccf4c1d8d6f54b481095e78ff97f", "R18"),
            new KeyEntry("1ae6c79be7d069ca74df7670bdfc4952", "M18"),
            new KeyEntry("b4517d9b98e04d9f075f5e78c743e097", "M30 v1.02 - v1.10"),
            new KeyEntry("05c79b73cf88619d7b9725505cfd718f", "M30 > v1.10"),
            new KeyEntry("6b29f1d663a21b35fb45b69a42649f5e", "M32 v1.00 - v1.10"),
            new KeyEntry("1bfb1004e29f9eb76dbe26eb0dd87cd1", "M32 > v1.10"),
            new KeyEntry("c5f8a1e22f808abc84f2e4a6fa5f10bb", "M60 v1.10"),
            new KeyEntry("6420da70a975455e4ddd6b8fa5b652e7", "M60 > v1.10")
        };

        private sealed class KeyEntry
        {
            public readonly string Password;
            public readonly string Description;

            public KeyEntry(string Password, string Description)
            {
                this.Password = Password;
                this.Description = Description;
            }
        }

        public readonly bool Correct;
        public readonly string Model;
        public readonly int BlockSize;
        public readonly int CipherOffset;
        public readonly int CipherLength;
        public readonly byte[] Decrypted;

        private DLinkDlkEncryptedImage(string Model, int BlockSize, int CipherOffset, int CipherLength, byte[] Decrypted)
        {
            this.Model = Model;
            this.BlockSize = BlockSize;
            this.CipherOffset = CipherOffset;
            this.CipherLength = CipherLength;
            this.Decrypted = Decrypted;
            Correct = true;
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static DLinkDlkEncryptedImage TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < HeaderSize * 2) || !DLinkCrypto.StartsWith(Data, 0, Magic))
                return null;

            var SignatureSize = DLinkCrypto.ReadLe32(Data, PayloadSizeOffset);
            if ((ulong)HeaderSize + SignatureSize + HeaderSize > (ulong)Data.Length)
                return null;

            var SecondHeader = (int)(HeaderSize + SignatureSize);
            if (!DLinkCrypto.StartsWith(Data, SecondHeader, Magic))
                return null;

            var BlockSize = (ulong)DLinkCrypto.ReadLe32(Data, SecondHeader + BlockSizeOffset) + BlockPadding;
            if ((BlockSize <= IvSize) || (BlockSize > (ulong)Data.Length))
                return null;
            if ((BlockSize % 16) != 0)
                return null;

            var TotalDataSize = DLinkCrypto.ReadLe32(Data, SecondHeader + PayloadSizeOffset);
            var CipherStart = (ulong)SecondHeader + HeaderSize;
            if ((TotalDataSize == 0) || (CipherStart + TotalDataSize > (ulong)Data.Length))
                return null;

            var BlockBytes = (int)BlockSize;
            var Total = (int)TotalDataSize;
            foreach (var Key in KnownKeys)
            {
                var KeyBytes = Encoding.ASCII.GetBytes(Key.Password);
                var Output = new List<byte>(Total);
                var Processed = 0;
                var Ok = true;

                while (Processed < Total)
                {
                    var ChunkLength = Math.Min(BlockBytes, Total - Processed);
                    if (ChunkLength <= IvSize)
                    {
                        Ok = false;
                        break;
                    }

                    var Iv = new byte[IvSize];
                    Buffer.BlockCopy(Data, (int)CipherStart + Processed, Iv, 0, IvSize);
                    var EncryptedLength = ChunkLength - IvSize;
                    if ((EncryptedLength % 16) != 0)
                    {
                        Ok = false;
                        break;
                    }

                    var Plain = DLinkCrypto.AesCbcDecryptPadded(Data,
                        (int)CipherStart + Processed + IvSize, EncryptedLength, KeyBytes, Iv);
                    if (Plain == null)
                    {
                        Ok = false;
                        break;
                    }

                    Output.AddRange(Plain);
                    Processed += ChunkLength;
                }

                if (Ok && (Processed == Total))
                    return new DLinkDlkEncryptedImage(Key.Description, BlockBytes,
                        (int)CipherStart, Total, Output.ToArray());
            }

            return null;
        }
    }
}
