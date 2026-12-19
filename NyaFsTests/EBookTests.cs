using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsEBook;
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class EBookTests
    {
        private static byte[] Pattern(int Length, params byte[] Prefix)
        {
            var Data = new byte[Length];
            for (var I = 0; I < Length; I++)
                Data[I] = (byte)((I * 29 + 7) & 0xFF);
            Buffer.BlockCopy(Prefix, 0, Data, 0, Math.Min(Prefix.Length, Length));
            return Data;
        }

        private static void WriteLe16(byte[] Data, int Offset, ushort Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
        }

        private static void WriteLe32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
            Data[Offset + 2] = (byte)(Value >> 16);
            Data[Offset + 3] = (byte)(Value >> 24);
        }

        private static void WriteLe64(byte[] Data, int Offset, ulong Value)
        {
            WriteLe32(Data, Offset, (uint)Value);
            WriteLe32(Data, Offset + 4, (uint)(Value >> 32));
        }

        private static void WriteBe16(byte[] Data, int Offset, int Value)
        {
            Data[Offset] = (byte)(Value >> 8);
            Data[Offset + 1] = (byte)Value;
        }

        private static byte[] BuildSp01(byte[] Inner, uint Certificate = 2, int SignatureSize = 256)
        {
            var Result = new byte[64 + SignatureSize + Inner.Length];
            Encoding.ASCII.GetBytes("SP01").CopyTo(Result, 0);
            WriteLe32(Result, 4, Certificate);
            for (var I = 0; I < 60; I++)
                Result[8 + I] = (byte)(0xA0 + I);
            for (var I = 0; I < SignatureSize; I++)
                Result[64 + I] = (byte)(I * 7 + 3);
            Buffer.BlockCopy(Inner, 0, Result, 64 + SignatureSize, Inner.Length);
            return Result;
        }

        private static byte[] BuildFc04(byte[] Payload, ulong Source = 100, ulong Target = 200, ushort[] Devices = null, string[] Metadata = null)
        {
            Devices = Devices ?? new ushort[] { 14, 35 };
            Metadata = Metadata ?? new string[0];
            var Md5Text = "0123456789abcdef0123456789abcdef";
            var Md5Cipher = KindleUpdateImage.Munge(Encoding.ASCII.GetBytes(Md5Text));
            var MetaLen = Metadata.Sum(M => 2 + Encoding.UTF8.GetByteCount(M));
            var HeaderLen = 22 + Devices.Length * 2 + 36 + MetaLen;
            var PayloadCipher = KindleUpdateImage.Munge(Payload);
            var Inner = new byte[HeaderLen + PayloadCipher.Length];
            Encoding.ASCII.GetBytes("FC04").CopyTo(Inner, 0);
            WriteLe64(Inner, 4, Source);
            WriteLe64(Inner, 12, Target);
            WriteLe16(Inner, 20, (ushort)Devices.Length);
            var Pos = 22;
            foreach (var Device in Devices)
            {
                WriteLe16(Inner, Pos, Device);
                Pos += 2;
            }
            Inner[Pos] = 1;
            Inner[Pos + 1] = 0;
            Buffer.BlockCopy(Md5Cipher, 0, Inner, Pos + 2, 32);
            WriteLe16(Inner, Pos + 34, (ushort)Metadata.Length);
            Pos += 36;
            foreach (var Meta in Metadata)
            {
                var Bytes = Encoding.UTF8.GetBytes(Meta);
                WriteBe16(Inner, Pos, Bytes.Length);
                Pos += 2;
                var Cipher = KindleUpdateImage.Munge(Bytes);
                Buffer.BlockCopy(Cipher, 0, Inner, Pos, Cipher.Length);
                Pos += Cipher.Length;
            }
            Buffer.BlockCopy(PayloadCipher, 0, Inner, Pos, PayloadCipher.Length);
            return Inner;
        }

        private static byte[] BuildFc02(byte[] Payload)
        {
            var Md5Text = "fedcba9876543210fedcba9876543210";
            var Md5Cipher = KindleUpdateImage.Munge(Encoding.ASCII.GetBytes(Md5Text));
            var PayloadCipher = KindleUpdateImage.Munge(Payload);
            var Inner = new byte[64 + PayloadCipher.Length];
            Encoding.ASCII.GetBytes("FC02").CopyTo(Inner, 0);
            WriteLe32(Inner, 4, 123);
            WriteLe32(Inner, 8, 456);
            WriteLe16(Inner, 12, 7);
            Inner[14] = 1;
            Buffer.BlockCopy(Md5Cipher, 0, Inner, 16, 32);
            Buffer.BlockCopy(PayloadCipher, 0, Inner, 64, PayloadCipher.Length);
            return Inner;
        }

        private static byte[] BuildFixedKindle(string Magic, byte[] Payload, Action<byte[], int> WriteHeader)
        {
            var PayloadCipher = KindleUpdateImage.Munge(Payload);
            var Inner = new byte[KindleUpdateImage.RecoveryHeaderSize + PayloadCipher.Length];
            Encoding.ASCII.GetBytes(Magic).CopyTo(Inner, 0);
            WriteHeader(Inner, 4);
            Buffer.BlockCopy(PayloadCipher, 0, Inner, KindleUpdateImage.RecoveryHeaderSize, PayloadCipher.Length);
            return Inner;
        }

        private static byte[] BuildFb03(byte[] Payload)
        {
            var Md5Text = "00112233445566778899aabbccddeeff";
            var Md5Cipher = KindleUpdateImage.Munge(Encoding.ASCII.GetBytes(Md5Text));
            return BuildFixedKindle("FB03", Payload, (Data, Block) =>
            {
                WriteLe64(Data, Block + 4, 0x0102030405060708ul);
                Buffer.BlockCopy(Md5Cipher, 0, Data, Block + 12, 32);
                WriteLe32(Data, Block + 44, 0x11223344u);
                WriteLe32(Data, Block + 48, 0x55667788u);
                WriteLe32(Data, Block + 52, 3);
                WriteLe32(Data, Block + 56, 0x0A);
                WriteLe32(Data, Block + 60, 2);
                WriteLe32(Data, Block + 64, 0x0B);
            });
        }

        private static byte[] BuildFb02(byte[] Payload)
        {
            var Md5Text = "ffeeddccbbaa99887766554433221100";
            var Md5Cipher = KindleUpdateImage.Munge(Encoding.ASCII.GetBytes(Md5Text));
            return BuildFixedKindle("FB02", Payload, (Data, Block) =>
            {
                Buffer.BlockCopy(Md5Cipher, 0, Data, Block + 12, 32);
                WriteLe32(Data, Block + 44, 0x01020304u);
                WriteLe32(Data, Block + 48, 0x05060708u);
                WriteLe32(Data, Block + 52, 9);
                WriteLe32(Data, Block + 56, 0x10);
            });
        }

        private static byte[] BuildKoboZip()
        {
            using (var Output = new MemoryStream())
            {
                using (var Zip = new ZipArchive(Output, ZipArchiveMode.Create, true))
                {
                    var Manifest = Zip.CreateEntry("manifest.md5sum", CompressionLevel.Optimal);
                    using (var S = Manifest.Open())
                    {
                        var Bytes = Encoding.ASCII.GetBytes("0123456789abcdef0123456789abcdef *KoboRoot.tgz\n");
                        S.Write(Bytes, 0, Bytes.Length);
                    }
                    var Root = Zip.CreateEntry("KoboRoot.tgz", CompressionLevel.Optimal);
                    using (var S = Root.Open())
                    {
                        var Bytes = Pattern(0x500);
                        S.Write(Bytes, 0, Bytes.Length);
                    }
                    Zip.CreateEntry("upgrade/freescale/");
                    var UImage = Zip.CreateEntry("upgrade/freescale/uImage", CompressionLevel.Optimal);
                    using (var S = UImage.Open())
                    {
                        var Bytes = Pattern(0x400, (byte)'U');
                        S.Write(Bytes, 0, Bytes.Length);
                    }
                    var UBoot = Zip.CreateEntry("upgrade/freescale/u-boot.bin", CompressionLevel.Optimal);
                    using (var S = UBoot.Open())
                    {
                        var Bytes = Pattern(0x123, (byte)'B');
                        S.Write(Bytes, 0, Bytes.Length);
                    }
                }
                return Output.ToArray();
            }
        }

        private static byte[] BuildBooxZip(out byte[] BootImg, out byte[] BuildProp, out byte[] Cert)
        {
            BootImg = Pattern(0x1000, (byte)'B', (byte)'O', (byte)'O', (byte)'T');
            BuildProp = Encoding.ASCII.GetBytes("ro.build.version.release=5.1.1\nro.product.model=NovaPro\n");
            Cert = Pattern(0x40, (byte)0x30, (byte)0x82);
            using (var Output = new MemoryStream())
            {
                using (var Zip = new ZipArchive(Output, ZipArchiveMode.Create, true))
                {
                    var Boot = Zip.CreateEntry("boot.img", CompressionLevel.Optimal);
                    using (var S = Boot.Open())
                        S.Write(BootImg, 0, BootImg.Length);
                    var Prop = Zip.CreateEntry("system/build.prop", CompressionLevel.Optimal);
                    using (var S = Prop.Open())
                        S.Write(BuildProp, 0, BuildProp.Length);
                    var CertEntry = Zip.CreateEntry("META-INF/CERT.RSA", CompressionLevel.Optimal);
                    using (var S = CertEntry.Open())
                        S.Write(Cert, 0, Cert.Length);
                }
                return Output.ToArray();
            }
        }

        private static byte[] EncryptBoox(byte[] ZipBytes, string KeyHex, string IvHex)
        {
            var Cipher = new byte[ZipBytes.Length];
            var Previous = Convert.FromHexString(IvHex);
            using (var Alg = Aes.Create())
            {
                Alg.KeySize = 128;
                Alg.Mode = CipherMode.ECB;
                Alg.Padding = PaddingMode.None;
                Alg.Key = Convert.FromHexString(KeyHex);
                using (var Encryptor = Alg.CreateEncryptor())
                {
                    var Stream = new byte[16];
                    for (var Pos = 0; Pos < ZipBytes.Length; Pos += 16)
                    {
                        Encryptor.TransformBlock(Previous, 0, 16, Stream, 0);
                        var Count = Math.Min(16, ZipBytes.Length - Pos);
                        for (var J = 0; J < Count; J++)
                            Cipher[Pos + J] = (byte)(ZipBytes[Pos + J] ^ Stream[J]);
                        if (Count < 16)
                            break;
                        Buffer.BlockCopy(Cipher, Pos, Previous, 0, 16);
                    }
                }
            }
            return Cipher;
        }

        private static ImageNode Inspect(string Name, byte[] Data, CompositeImagePlugin Plugin)
        {
            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(Plugin);
            return new ImageInspector(Proc.Plugins).Inspect(Name, Data, Name);
        }

        private static string Sample(string Name)
        {
            foreach (var Root in new[]
            {
                Environment.GetEnvironmentVariable("NYAIMAGETOOL_TEST_ROOT"),
                Environment.GetEnvironmentVariable("NYAIMAGETOOL_IMAGES"),
                @"F:\NYAFS\Images"
            })
            {
                if (String.IsNullOrEmpty(Root))
                    continue;
                var Full = Path.Combine(Root, "private", "vendor-raw", Name);
                if (File.Exists(Full))
                    return Full;
            }
            return null;
        }

        [Fact]
        public void Kindle_Synthetic_RoundTrip_And_Plugin()
        {
            var Payload = Pattern(0x321, (byte)'K', (byte)'D', (byte)'L');
            var Inner = BuildFc04(Payload, 0x11223344ul, 0x55667788ul,
                new ushort[] { 14, 35 }, new[] { "meta-test" });
            var Image = BuildSp01(Inner);

            var Parsed = KindleUpdateImage.TryParse(Image);
            Assert.NotNull(Parsed);
            Assert.Equal("SP01", Parsed.Wrapper);
            Assert.Equal(2, Parsed.SignatureCertificate);
            Assert.Equal(256, Parsed.SignatureSize);
            Assert.Equal(256, Parsed.Signature.Length);
            Assert.Equal("FC04", Parsed.Magic);
            Assert.Equal("OTA V2", Parsed.BundleType);
            Assert.Equal(0x11223344ul, Parsed.SourceRevision);
            Assert.Equal(0x55667788ul, Parsed.TargetRevision);
            Assert.Equal(new ushort[] { 14, 35 }, Parsed.Devices);
            Assert.Equal(new[] { "meta-test" }, Parsed.Metadata);
            Assert.Equal("0123456789abcdef0123456789abcdef", Parsed.HashHex);
            Assert.Equal(393, Parsed.PayloadOffset);
            Assert.Equal(Payload.Length, Parsed.PayloadSize);

            var Plugin = new NyaFsKindlePlugin();
            var Children = Plugin.GetImages(new ImageData(Image));
            Assert.Single(Children);
            Assert.Equal("update.tar.gz", Children[0].Name);
            Assert.Equal(Payload.Length, Children[0].Size);
            Assert.Equal(Payload, Children[0].Open().Materialize());

            var Node = Inspect("update.bin", Image, Plugin);
            Assert.Equal("kindle", Node.Format);
            Assert.Single(Node.Children);
            Assert.Equal("update.tar.gz", Node.Children[0].Name);
            Assert.Equal(Payload.Length, Node.Children[0].Size);

            Assert.Null(KindleUpdateImage.TryParse(new byte[0x80]));
            Assert.Null(KindleUpdateImage.TryParse(new byte[0]));
        }

        [Fact]
        public void Kindle_Other_Bundle_Types_RoundTrip()
        {
            var Payload = Pattern(0x200, (byte)'P');
            var Fb03 = BuildFb03(Payload);
            var ParsedFb03 = KindleUpdateImage.TryParse(Fb03);
            Assert.NotNull(ParsedFb03);
            Assert.Equal("FB03", ParsedFb03.Magic);
            Assert.Equal("Recovery V2", ParsedFb03.BundleType);
            Assert.Equal(0x0102030405060708ul, ParsedFb03.TargetRevision);
            Assert.Equal(0x11223344u, ParsedFb03.Magic1);
            Assert.Equal(0x55667788u, ParsedFb03.Magic2);
            Assert.Equal(3u, ParsedFb03.Minor);
            Assert.Equal(0x0Au, ParsedFb03.Platform);
            Assert.Equal(2u, ParsedFb03.HeaderRev);
            Assert.Equal(0x0Bu, ParsedFb03.Board);
            Assert.Equal("00112233445566778899aabbccddeeff", ParsedFb03.HashHex);
            Assert.Equal(KindleUpdateImage.RecoveryHeaderSize, ParsedFb03.PayloadOffset);
            Assert.Equal(Payload, new NyaFsKindlePlugin().GetImages(new ImageData(Fb03))[0].Open().Materialize());

            var Fb02 = BuildFb02(Payload);
            var ParsedFb02 = KindleUpdateImage.TryParse(Fb02);
            Assert.NotNull(ParsedFb02);
            Assert.Equal("Recovery", ParsedFb02.BundleType);
            Assert.Equal(0x01020304u, ParsedFb02.Magic1);
            Assert.Equal(9u, ParsedFb02.Minor);
            Assert.Equal(0x10u, ParsedFb02.Device);
            Assert.Equal(0u, ParsedFb02.HeaderRev);
            Assert.Equal(Payload, new NyaFsKindlePlugin().GetImages(new ImageData(Fb02))[0].Open().Materialize());

            var Fc02 = BuildFc02(Payload);
            var ParsedFc02 = KindleUpdateImage.TryParse(Fc02);
            Assert.NotNull(ParsedFc02);
            Assert.Equal("FC02", ParsedFc02.Magic);
            Assert.Equal("OTA V1", ParsedFc02.BundleType);
            Assert.Equal(123ul, ParsedFc02.SourceRevision);
            Assert.Equal(456ul, ParsedFc02.TargetRevision);
            Assert.Equal(7u, ParsedFc02.Device);
            Assert.True(ParsedFc02.Optional);
            Assert.Equal("fedcba9876543210fedcba9876543210", ParsedFc02.HashHex);
            Assert.Equal(64, ParsedFc02.PayloadOffset);
            Assert.Equal(Payload, new NyaFsKindlePlugin().GetImages(new ImageData(Fc02))[0].Open().Materialize());
        }

        [Fact]
        public void Boox_Synthetic_RoundTrip_And_Plugin()
        {
            const string KeyHex = "619A3C6290FEDA02418091AE2F39592F";
            const string IvHex = "C5DCEF361A60239DB4E8648DD9F7847A";
            var ZipBytes = BuildBooxZip(out var BootImg, out var BuildProp, out var Cert);
            var Cipher = EncryptBoox(ZipBytes, KeyHex, IvHex);

            Assert.True(BooxUpdateImage.TryIdentify(Cipher, out var Device, out var Model));
            Assert.Equal("NovaPro", Device);
            Assert.Equal("NovaPro", Model);
            Assert.False(BooxUpdateImage.TryIdentify(new byte[16], out _, out _));

            var Parsed = BooxUpdateImage.TryParse(new ImageData(Cipher));
            Assert.NotNull(Parsed);
            Assert.Equal("NovaPro", Parsed.Model);
            Assert.Equal(3, Parsed.Entries.Length);
            Assert.Equal(new[] { "boot.img", "system/build.prop", "META-INF/CERT.RSA" },
                Parsed.Entries.Select(E => E.Name).ToArray());
            Assert.Equal(BootImg.Length, Parsed.Entries[0].Size);

            var Plugin = new NyaFsBooxPlugin();
            var Children = Plugin.GetImages(new ImageData(Cipher));
            Assert.Equal(3, Children.Length);
            Assert.Equal(BootImg, Children[0].Open().Materialize());
            Assert.Equal(BuildProp, Children[1].Open().Materialize());
            Assert.Equal(Cert, Children[2].Open().Materialize());
            // Unaligned partial reads through CFB + deflate lazy store.
            var Partial = Children[0].Open().ReadArray(0x123, 0x456);
            Assert.Equal(BootImg.Skip(0x123).Take(0x456).ToArray(), Partial);
            var Tail = Children[1].Open().ReadArray(5, 20);
            Assert.Equal(BuildProp.Skip(5).Take(20).ToArray(), Tail);

            var Node = Inspect("update.upx", Cipher, Plugin);
            Assert.Equal("boox", Node.Format);
            Assert.Equal(3, Node.Children.Count);
            Assert.Contains("model NovaPro", Node.Description ?? "");

            // A ZIP encrypted with an unknown key is not recognized.
            var Unknown = BuildBooxZip(out _, out _, out _);
            var CipherUnknown = EncryptBoox(Unknown, "000102030405060708090A0B0C0D0E0F", "101112131415161718191A1B1C1D1E1F");
            Assert.False(BooxUpdateImage.TryIdentify(CipherUnknown, out _, out _));
            Assert.Null(BooxUpdateImage.TryParse(new ImageData(CipherUnknown)));
            Assert.Null(BooxUpdateImage.TryParse(new byte[0x30]));
        }

        [Fact]
        public void Boox_Real_Header_IfAvailable()
        {
            var PathName = Sample("boox-novapro-head.upx");
            if (PathName == null)
                return;
            var Head = File.ReadAllBytes(PathName);
            Assert.True(Head.Length >= 4096);
            Assert.True(BooxUpdateImage.TryIdentify(Head, out var Device, out var Model));
            Assert.Equal("NovaPro", Device);
            Assert.Equal("NovaPro", Model);
            // Only the first 4 KiB of the real 1 GB firmware is stored; no EOCD yet.
            Assert.Null(BooxUpdateImage.TryParse(new ImageData(Head)));
        }

        [Fact]
        public void Kobo_Synthetic_RoundTrip_And_Plugin()
        {
            var Image = BuildKoboZip();
            var Parsed = KoboUpdateImage.TryParse(Image);
            Assert.NotNull(Parsed);
            Assert.True(Parsed.HasRoot);
            Assert.True(Parsed.HasManifest);
            Assert.Equal(4, Parsed.Entries.Length);
            Assert.Equal(new[]
            {
                "manifest.md5sum", "KoboRoot.tgz",
                "upgrade/freescale/uImage", "upgrade/freescale/u-boot.bin"
            }, Parsed.Entries.Select(E => E.Name).ToArray());
            Assert.Equal(0x500, Parsed.Entries[1].Size);

            var Manifest = KoboUpdateImage.ExtractEntry(Image, "manifest.md5sum");
            Assert.NotNull(Manifest);
            Assert.Contains("KoboRoot.tgz", Encoding.ASCII.GetString(Manifest));

            var Plugin = new NyaFsKoboPlugin();
            var Children = Plugin.GetImages(new ImageData(Image));
            Assert.Equal(4, Children.Length);
            Assert.Equal(0x500, Children[1].Content.Length);
            Assert.Equal(Encoding.ASCII.GetBytes("0123456789abcdef0123456789abcdef *KoboRoot.tgz\n"), Children[0].Content);

            var Node = Inspect("kobo-update.zip", Image, Plugin);
            Assert.Equal("kobo", Node.Format);
            Assert.Equal(4, Node.Children.Count);
        }

        [Fact]
        public void Kindle_Real_Samples_IfAvailable()
        {
            var P413 = Sample("update-kindle-4.1.3.bin");
            if (P413 != null)
            {
                var Parsed = KindleUpdateImage.TryParse(File.ReadAllBytes(P413));
                Assert.NotNull(Parsed);
                Assert.Equal("SP01", Parsed.Wrapper);
                Assert.Equal(2, Parsed.SignatureCertificate);
                Assert.Equal(256, Parsed.SignatureSize);
                Assert.Equal("FC04", Parsed.Magic);
                Assert.Equal("OTA V2", Parsed.BundleType);
                Assert.Equal(0x976971b1ul, Parsed.SourceRevision);
                Assert.Equal(0xa07963f2ul, Parsed.TargetRevision);
                Assert.Equal(new ushort[] { 14, 35 }, Parsed.Devices);
                Assert.Equal(382, Parsed.PayloadOffset);
                Assert.Equal(1458496, Parsed.PayloadSize);

                var Payload = new NyaFsKindlePlugin().GetImages(new ImageData(File.ReadAllBytes(P413)))[0].Open().Materialize();
                Assert.Equal(new byte[] { 0x1F, 0x8B, 0x08, 0x08 }, Payload.Take(4).ToArray());
                using (var Gz = new GZipStream(new MemoryStream(Payload), CompressionMode.Decompress))
                {
                    var Head = new byte[16];
                    var Read = Gz.Read(Head, 0, Head.Length);
                    Assert.True(Read > 0);
                }
            }

            var P412 = Sample("update-kindle-4.1.2.bin");
            if (P412 != null)
            {
                var Parsed = KindleUpdateImage.TryParse(File.ReadAllBytes(P412));
                Assert.NotNull(Parsed);
                Assert.Equal("FC04", Parsed.Magic);
                Assert.Equal(382, Parsed.PayloadOffset);
                Assert.Equal(154946, Parsed.PayloadSize);
            }
        }

        [Fact]
        public void Kobo_Real_Sample_IfAvailable()
        {
            var PathName = Sample("kobo-update-3.17.3.zip");
            if (PathName == null)
                return;

            var Raw = File.ReadAllBytes(PathName);
            var Parsed = KoboUpdateImage.TryParse(Raw);
            Assert.NotNull(Parsed);
            Assert.Equal(6, Parsed.Entries.Length);
            var Root = Parsed.Entries.First(E => E.Name == "KoboRoot.tgz");
            Assert.Equal(69910567, Root.Size);
            var Manifest = KoboUpdateImage.ExtractEntry(Raw, "manifest.md5sum");
            Assert.NotNull(Manifest);
            Assert.Equal(242, Manifest.Length);
            Assert.Contains("upgrade/freescale/uImage", Encoding.ASCII.GetString(Manifest));
            var UImage = Parsed.Entries.First(E => E.Name == "upgrade/freescale/uImage");
            Assert.Equal(1863144, UImage.Size);
            var UBoot = Parsed.Entries.First(E => E.Name == "upgrade/freescale/u-boot.bin");
            Assert.Equal(117196, UBoot.Size);
            Assert.Contains("6 entries", new NyaFsKoboPlugin().ReadDescription(new ImageData(Raw)) ?? "");
        }
    }
}
