using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;
using NyaFs.ImageFormat;

namespace NyaFsLuks
{
    /// <summary>
    /// LUKS1 on-disk header and keyslot handling.
    ///
    /// Layout (big-endian):
    ///   0x00 magic "LUKS\xba\xbe", 0x06 version (1)
    ///   0x08 cipher[32], 0x28 mode[32], 0x48 hash[32]
    ///   0x68 payload offset (sectors), 0x6C key bytes
    ///   0x70 MK digest[20], 0x84 MK digest salt[32], 0xA4 MK digest iterations
    ///   0xA8 UUID[40]
    ///   0xD0 8 keyslots, 0x30 each:
    ///        active, iterations, salt[32], key-material offset (sectors), stripes
    /// </summary>
    public sealed class Luks1Image
    {
        public const int HeaderSize = 0x250;
        public const uint KeyslotEnabled = 0x00AC71F3;
        public const int KeyslotSize = 0x30;
        public const int KeyslotCount = 8;

        public sealed class Keyslot
        {
            public int Index;
            public bool Active;
            public uint Iterations;
            public byte[] Salt;
            public uint MaterialOffset;
            public uint Stripes;
        }

        public readonly string Cipher;
        public readonly string Mode;
        public readonly string Hash;
        public readonly uint PayloadOffset;
        public readonly uint KeyBytes;
        public readonly byte[] MkDigest;
        public readonly byte[] MkSalt;
        public readonly uint MkIterations;
        public readonly string Uuid;
        public readonly Keyslot[] Keyslots;

        private readonly ImageData Image;

        private Luks1Image(ImageData Image, string Cipher, string Mode, string Hash, uint PayloadOffset,
            uint KeyBytes, byte[] MkDigest, byte[] MkSalt, uint MkIterations, string Uuid, Keyslot[] Keyslots)
        {
            this.Image = Image;
            this.Cipher = Cipher;
            this.Mode = Mode;
            this.Hash = Hash;
            this.PayloadOffset = PayloadOffset;
            this.KeyBytes = KeyBytes;
            this.MkDigest = MkDigest;
            this.MkSalt = MkSalt;
            this.MkIterations = MkIterations;
            this.Uuid = Uuid;
            this.Keyslots = Keyslots;
        }

        public int ActiveKeyslots
        {
            get
            {
                int Count = 0;
                foreach (var Slot in Keyslots)
                    if (Slot.Active)
                        Count++;
                return Count;
            }
        }

        public static bool Detect(ImageData Image)
        {
            if ((Image == null) || (Image.Length < HeaderSize))
                return false;

            var Head = Image.ReadArray(0, 6);
            return (Head[0] == (byte)'L') && (Head[1] == (byte)'U') && (Head[2] == (byte)'K') &&
                (Head[3] == (byte)'S') && (Head[4] == 0xBA) && (Head[5] == 0xBE);
        }

        public static Luks1Image TryParse(ImageData Image)
        {
            if (!Detect(Image))
                return null;

            var Head = Image.ReadArray(0, HeaderSize);

            if (BinaryPrimitives.ReadUInt16BigEndian(Head.AsSpan(6, 2)) != 1)
                return null;

            var Cipher = ReadCString(Head, 0x08, 32);
            var Mode = ReadCString(Head, 0x28, 32);
            var Hash = ReadCString(Head, 0x48, 32);

            if (!String.Equals(Cipher, "aes", StringComparison.OrdinalIgnoreCase))
                return null;

            if (!Mode.StartsWith("xts", StringComparison.OrdinalIgnoreCase))
                return null;

            if (!LuksCrypto.IsSupportedHash(Hash))
                return null;

            var PayloadOffset = ReadBE32(Head, 0x68);
            var KeyBytes = ReadBE32(Head, 0x6C);
            var MkDigest = Head[0x70..0x84];
            var MkSalt = Head[0x84..0xA4];
            var MkIterations = ReadBE32(Head, 0xA4);
            var Uuid = ReadCString(Head, 0xA8, 40);

            if ((PayloadOffset == 0) || (KeyBytes is not (16 or 32 or 64)) || (MkIterations == 0))
                return null;

            var Slots = new Keyslot[KeyslotCount];
            for (int I = 0; I < KeyslotCount; I++)
            {
                int Offset = 0xD0 + I * KeyslotSize;
                Slots[I] = new Keyslot
                {
                    Index = I,
                    Active = ReadBE32(Head, Offset) == KeyslotEnabled,
                    Iterations = ReadBE32(Head, Offset + 4),
                    Salt = Head[(Offset + 8)..(Offset + 0x28)],
                    MaterialOffset = ReadBE32(Head, Offset + 0x28),
                    Stripes = ReadBE32(Head, Offset + 0x2C)
                };
            }

            return new Luks1Image(Image, Cipher, Mode, Hash, PayloadOffset, KeyBytes,
                MkDigest, MkSalt, MkIterations, Uuid, Slots);
        }

        /// <summary>Try one passphrase against all active keyslots.</summary>
        public bool TryUnlock(byte[] Passphrase, out byte[] MasterKey)
        {
            MasterKey = null;

            if ((Passphrase == null) || (Passphrase.Length == 0))
                return false;

            foreach (var Slot in Keyslots)
            {
                if (!Slot.Active || (Slot.Iterations == 0) || (Slot.Stripes == 0))
                    continue;

                long Start = (long)Slot.MaterialOffset * LuksCrypto.SectorSize;
                long Length = (long)KeyBytes * Slot.Stripes;

                if ((Start < 0) || (Length <= 0) || (Length > int.MaxValue))
                    continue;

                if (Start + Length > Image.Length)
                    continue;

                var Derived = LuksCrypto.Pbkdf2(Passphrase, Slot.Salt, (int)Slot.Iterations,
                    (int)KeyBytes, Hash);

                var Material = Image.ReadArray(Start, (int)Length);

                try
                {
                    LuksCrypto.XtsDecrypt(Derived, Material, 0);
                }
                catch
                {
                    continue;
                }

                var Candidate = LuksCrypto.AfMerge(Material, (int)KeyBytes, (int)Slot.Stripes, Hash);
                if (!LuksCrypto.VerifyMasterKey(Candidate, MkSalt, MkIterations, MkDigest, Hash))
                    continue;

                MasterKey = Candidate;
                return true;
            }

            return false;
        }

        /// <summary>Decrypt the payload area (everything after the LUKS header).</summary>
        public byte[] DecryptPayload(byte[] MasterKey)
        {
            if ((MasterKey == null) || ((MasterKey.Length != 32) && (MasterKey.Length != 64)))
                throw new InvalidOperationException("Invalid LUKS volume key");

            long Start = (long)PayloadOffset * LuksCrypto.SectorSize;
            long Length = Image.Length - Start;

            if (Length <= 0)
                throw new InvalidOperationException("LUKS payload is empty");

            // A byte[] child is materialized by the pipeline; keep a sane upper bound.
            if (Length > 512L * 1024 * 1024)
                throw new InvalidOperationException("LUKS payload is too large to materialize (" + Length + " bytes)");

            if ((Length % LuksCrypto.SectorSize) != 0)
                throw new InvalidOperationException("LUKS payload is not sector aligned");

            var Data = Image.ReadArray(Start, (int)Length);
            LuksCrypto.XtsDecrypt(MasterKey, Data, 0);
            return Data;
        }

        private static uint ReadBE32(byte[] Data, int Offset) =>
            BinaryPrimitives.ReadUInt32BigEndian(Data.AsSpan(Offset, 4));

        private static string ReadCString(byte[] Data, int Offset, int Length)
        {
            int End = Offset;
            int Limit = Offset + Length;

            while ((End < Limit) && (Data[End] != 0))
                End++;

            return Encoding.ASCII.GetString(Data, Offset, End - Offset);
        }
    }
}
