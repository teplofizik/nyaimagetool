using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsDLink
{
    /// <summary>
    /// D-Link "encimg" firmware (DIR-822, DIR-842, DIR-850L A1/B1, DAP-1665,
    /// DAP-2610, DIR-2610).
    ///
    /// The AES-256 key and IV are derived from the image signature string and a
    /// "prog_board_fw" seed: each seed byte is XORed with a rolling counter and
    /// the signature bytes (encimg's encrypt_xor). The ciphertext is one
    /// AES-256-CBC stream without padding.
    ///
    /// Algorithm, signatures and seeds are published in devttys0/delink (MIT).
    /// </summary>
    public sealed class DLinkEncImg
    {
        private const int KeySeedStart = 0x20;
        private const int KeySeedEnd = 0x40;
        private const int IvSeedStart = 0x60;
        private const int IvSeedEnd = 0x70;
        private const int MaxXorByte = 0xFB;

        private static readonly byte[][] KnownMagics =
        {
            new byte[] { 0x5E, 0xA3, 0xA4, 0x17 }, // SEAMA
            new byte[] { 0xD0, 0x0D, 0xFE, 0xED }, // FDT
            new byte[] { 0x5D, 0x00, 0x00, 0x80 }  // LZMA
        };

        private static readonly string[] Seeds =
        {
            // DAP-1665
            "5gHW13MScSB4Xqqr8Mg8xl0zlQXCfykXEfCHXytwsC6F0zsedwZc+9vDbCjE3ge4Ts0682B35XQG" +
            "P2tuxxuLMlvCJ266ZlnggPy917jwESpnfXmMiZRNcSviifjxTlg",
            // DIR-850L A1
            "vzoLuJSCIFc3UwLZ6Is4Tyu95dFg9MssBIuS1CVMEQG+0pUeE99jnR+vLlLd9unrlvhwEvRdn99R" +
            "EYmbe6y0HeABq/NtIXwf3+odwHhmJL1ceW16UsU3xgR7QH0CO9c",
            // DIR-850L B1
            "k5NI1+bvWEfZ6ohtpUOwynOdUcivqwEZqQehHMEmEPQ5izL+cabn8bNHZXHjkp6WCl9yn9CIkiI1" +
            "mTFu21TEEPo66JBFv9BMmb+IKQgnO8OuF4bz4frGPdN67gYLuOs",
            // DAP-2610
            "db6zOuf7GJWGI64bm0DXpZ1rn4hFmPTxoVhq0hvXHdfaGFLdubM4/QvuVHdKee7vh6tC/sBL2t8h" +
            "9GtlNghPDnf9wPrYOLk0BO5nlYankuVBe4sWaltHEHh7NToCSdq",
            // DIR-822
            "2q02Oz+DDDKjLmMENiZN+3M8VucG4rYfKNpsEntCcsep1jdFIs3wnXySKRGNCGmfzYHzJEPD3GbX" +
            "e/AF4zbvpjuPlmq58fHuph587JdKHrtAUlrli4/FkiKXBfDFbn2",
            // DIR-842
            "XYWFilP+ZyydvsXAJSgKeF/p15q05g68xQYoRZeD726UAbRb846kO7TeNw8eZa6ucKxYrhxNbzjP" +
            "bpgFJ7Yxa6sBeujdJ7fzufEbNF3kUafxFiESBRQI6qQbszYOvJI"
        };

        private sealed class Firmware
        {
            public string Model;
            public string Sign;
            public int CipherOffset;
        }

        private static readonly Firmware[] Known =
        {
            new Firmware { Model = "DAP-1665", Sign = "wapac25_dlink.2015_dap1665", CipherOffset = 0 },
            new Firmware { Model = "DIR-822", Sign = "wrgac43s_dlink.2015_dir822c1", CipherOffset = 0 },
            new Firmware { Model = "DIR-842", Sign = "wrgac65_dlink.2015_dir842", CipherOffset = 0 },
            new Firmware { Model = "DIR-850L A1", Sign = "wrgac05_dlob.hans_dir850l", CipherOffset = 0 },
            new Firmware { Model = "DIR-850L B1", Sign = "wrgac25_dlink.2013gui_dir850l", CipherOffset = 0 },
            new Firmware { Model = "DIR-2610", Sign = null, CipherOffset = 0xA0 }
        };

        public readonly bool Correct;
        public readonly string Model;
        public readonly string Sign;
        public readonly int CipherOffset;
        public readonly byte[] Decrypted;

        private DLinkEncImg(string Model, string Sign, int CipherOffset, byte[] Decrypted)
        {
            this.Model = Model;
            this.Sign = Sign;
            this.CipherOffset = CipherOffset;
            this.Decrypted = Decrypted;
            Correct = true;
        }

        public static bool Detect(byte[] Data) => TryParse(Data, false) != null;

        public static DLinkEncImg TryParse(byte[] Data, bool Decrypt = true)
        {
            if ((Data == null) || (Data.Length < 0x100))
                return null;

            foreach (var Entry in Known)
            {
                var Sign = Entry.Sign;
                if (Sign == null)
                {
                    // DIR-2610 keeps its signature as a C string at offset 0.
                    Sign = ReadCString(Data, 0, 0x60);
                    if (String.IsNullOrEmpty(Sign))
                        continue;
                }

                if ((Entry.CipherOffset + 16 > Data.Length))
                    continue;

                foreach (var Key in Keygen(Sign))
                {
                    var First = DLinkCrypto.Aes256CbcDecrypt(Data, Entry.CipherOffset, 16, Key.Key, Key.Iv);
                    if (!HasKnownMagic(First))
                        continue;

                    if (!Decrypt)
                        return new DLinkEncImg(Entry.Model, Sign, Entry.CipherOffset, null);

                    var CipherLength = Data.Length - Entry.CipherOffset;
                    CipherLength -= CipherLength % 16;
                    var Plain = DLinkCrypto.Aes256CbcDecrypt(Data, Entry.CipherOffset, CipherLength, Key.Key, Key.Iv);
                    return new DLinkEncImg(Entry.Model, Sign, Entry.CipherOffset, Plain);
                }
            }

            return null;
        }

        public sealed class KeyPair
        {
            public readonly byte[] Key;
            public readonly byte[] Iv;

            public KeyPair(byte[] Key, byte[] Iv)
            {
                this.Key = Key;
                this.Iv = Iv;
            }
        }

        /// <summary>All key/IV pairs for the given image signature (one per seed).</summary>
        public static IEnumerable<KeyPair> Keygen(string Sign)
        {
            var SignBytes = Encoding.ASCII.GetBytes(Sign);
            if (SignBytes.Length == 0)
                yield break;

            foreach (var Seed in Seeds)
            {
                var SeedBytes = Encoding.ASCII.GetBytes(Seed);
                if (SeedBytes.Length < IvSeedEnd)
                    continue;

                yield return new KeyPair(
                    Xor(SeedBytes, KeySeedStart, KeySeedEnd - KeySeedStart, SignBytes),
                    Xor(SeedBytes, IvSeedStart, IvSeedEnd - IvSeedStart, SignBytes));
            }
        }

        /// <summary>encimg's encrypt_xor: data ^ rolling counter ^ signature.</summary>
        private static byte[] Xor(byte[] Seed, int Offset, int Length, byte[] Sign)
        {
            var Result = new byte[Length];
            var Counter = 1;
            var SignOffset = 0;

            for (var I = 0; I < Length; I++)
            {
                Result[I] = (byte)(Seed[Offset + I] ^ Counter ^ Sign[SignOffset]);

                Counter++;
                SignOffset++;
                if (Counter > MaxXorByte)
                    Counter = 0;
                if (SignOffset >= Sign.Length)
                    SignOffset = 0;
            }

            return Result;
        }

        private static bool HasKnownMagic(byte[] Data)
        {
            foreach (var Magic in KnownMagics)
            {
                var Match = true;
                for (var I = 0; I < Magic.Length; I++)
                    if (Data[I] != Magic[I])
                    {
                        Match = false;
                        break;
                    }
                if (Match)
                    return true;
            }
            return false;
        }

        private static string ReadCString(byte[] Data, int Offset, int MaxLength)
        {
            var Builder = new StringBuilder();
            for (var I = 0; (I < MaxLength) && (Offset + I < Data.Length); I++)
            {
                var Value = Data[Offset + I];
                if (Value == 0)
                    break;
                if ((Value < 0x20) || (Value > 0x7E))
                    return null;
                Builder.Append((char)Value);
            }
            return Builder.ToString();
        }
    }
}
