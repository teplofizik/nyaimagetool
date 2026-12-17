using System;
using System.IO;
using System.Linq;
using System.Text;
using NyaFs.ImageFormat;
using NyaFsBuffalo;
using Xunit;

namespace NyaFsTests
{
    public class BuffaloTests
    {
        [Fact]
        public void Parses_Synthetic_Tagged_Encrypted_Firmware()
        {
            var Data = BuildTagged(0x200, includeUImage: true);
            var Fw = BuffaloFirmwareImage.TryParse(new ImageData(Data));
            Assert.NotNull(Fw);
            Assert.Equal(BuffaloFirmwareImage.ContainerKind.Tagged, Fw.Kind);
            Assert.Equal("WZR-TEST", Fw.Product);
            Assert.Equal("BUFFALO", Fw.Brand);
            Assert.Equal("1.00", Fw.Version);
            Assert.Equal("US", Fw.Region);
            Assert.Equal("ath", Fw.Platform);
            Assert.True(Fw.ChecksumValid);
            Assert.Equal(0x200, Fw.Decrypted.Length);
            Assert.Equal(new[] { "kernel", "rootfs" }, Fw.Partitions.Select(P => P.Name).ToArray());
            Assert.Equal(0x100, Fw.Partitions[0].Size);
            Assert.Equal(0x100, Fw.Partitions[1].Offset);

            var Plugin = new NyaFsBuffaloPlugin();
            Assert.True(Plugin.DetectImage(new ImageData(Data)));
            var Images = Plugin.GetImages(new ImageData(Data));
            Assert.Equal(new[] { "kernel", "rootfs" }, Images.Select(I => I.Name).ToArray());
            Assert.Equal(ImageKind.Kernel, Images[0].Kind);
            Assert.Equal(0x100, Images[0].Content.Length);
            Assert.Equal("hsqs", Encoding.ASCII.GetString(Images[1].Content, 0, 4));
        }

        [Fact]
        public void Parses_Bare_Encrypted_Blob_And_Rejects_Corruption()
        {
            var Tagged = BuildTagged(0x200, includeUImage: false);
            var Blob = new byte[Tagged.Length - BuffaloFirmwareImage.TagSize];
            Buffer.BlockCopy(Tagged, BuffaloFirmwareImage.TagSize, Blob, 0, Blob.Length);

            var Fw = BuffaloFirmwareImage.TryParse(new ImageData(Blob));
            Assert.NotNull(Fw);
            Assert.Equal(BuffaloFirmwareImage.ContainerKind.Encrypted, Fw.Kind);
            Assert.Equal("WZR-TEST", Fw.Product);
            Assert.Equal("1.00", Fw.Version);
            Assert.True(Fw.ChecksumValid);
            Assert.Equal("firmware", Assert.Single(Fw.Partitions).Name);

            var Broken = (byte[])Tagged.Clone();
            Broken[Broken.Length - 3] ^= 0x01;
            Assert.Null(BuffaloFirmwareImage.TryParse(new ImageData(Broken)));

            var Random = new byte[0x2000];
            new Random(17).NextBytes(Random);
            Assert.Null(BuffaloFirmwareImage.TryParse(new ImageData(Random)));
            Assert.False(new NyaFsBuffaloPlugin().DetectImage(new ImageData(Random)));
        }

        [Fact]
        public void Parses_Real_Buffalo_Wzr_Factory_If_Available()
        {
            var Path = TestCorpus.Resolve("private/router-quirks/buffalo-wzr-600dhp/factory.bin");
            if (!File.Exists(Path))
                return;

            var Data = File.ReadAllBytes(Path);
            var Fw = BuffaloFirmwareImage.TryParse(new ImageData(Data));
            Assert.NotNull(Fw);
            Assert.Equal(BuffaloFirmwareImage.ContainerKind.Tagged, Fw.Kind);
            Assert.Equal("WZR-HP-AG300H", Fw.Product);
            Assert.Equal("1.99", Fw.Version);
            Assert.True(Fw.ChecksumValid);
            Assert.Equal(new[] { "kernel", "rootfs" }, Fw.Partitions.Select(P => P.Name).ToArray());
            Assert.Equal(0x240000, Fw.Partitions[1].Offset);
            Assert.Equal("hsqs", Encoding.ASCII.GetString(Fw.Decrypted, (int)Fw.Partitions[1].Offset, 4));

            var Plugin = new NyaFsBuffaloPlugin();
            Assert.True(Plugin.DetectImage(new ImageData(Data)));
            var Images = Plugin.GetImages(new ImageData(Data));
            Assert.Equal(2, Images.Length);
            Assert.Equal(ImageKind.Kernel, Images[0].Kind);
            Assert.Equal(new byte[] { 0x27, 0x05, 0x19, 0x56 }, Images[0].Content.Take(4).ToArray());
            Assert.Equal("hsqs", Encoding.ASCII.GetString(Images[1].Content, 0, 4));
        }

        private static byte[] BuildTagged(int PayloadSize, bool includeUImage)
        {
            var Plain = new byte[PayloadSize];
            Array.Fill(Plain, (byte)0xAA);
            if (includeUImage)
            {
                WriteBe32(Plain, 0, 0x27051956);
                WriteBe32(Plain, 12, (uint)(PayloadSize / 2 - 64));
                Encoding.ASCII.GetBytes("hsqs").CopyTo(Plain, PayloadSize / 2);
            }

            var Blob = EncryptBlob(Plain, "WZR-TEST", "1.00", (byte)'O');
            var Tag = new byte[BuffaloFirmwareImage.TagSize];
            Encoding.ASCII.GetBytes("WZR-TEST").CopyTo(Tag, 0);
            Encoding.ASCII.GetBytes("BUFFALO").CopyTo(Tag, 0x20);
            Encoding.ASCII.GetBytes("1.00").CopyTo(Tag, 0x40);
            Encoding.ASCII.GetBytes("1.01").CopyTo(Tag, 0x48);
            Encoding.ASCII.GetBytes("US").CopyTo(Tag, 0x50);
            Encoding.ASCII.GetBytes("english").CopyTo(Tag, 0x58);
            Encoding.ASCII.GetBytes("ath").CopyTo(Tag, 0x60);
            Encoding.ASCII.GetBytes("hwv").CopyTo(Tag, 0x68);
            Encoding.ASCII.GetBytes("3").CopyTo(Tag, 0x6C);
            WriteBe32(Tag, 0x88, (uint)(Tag.Length + Blob.Length));
            WriteBe32(Tag, 0x98, (uint)Blob.Length);
            Tag[0x9C] = 1;

            var Result = new byte[Tag.Length + Blob.Length];
            Tag.CopyTo(Result, 0);
            Blob.CopyTo(Result, Tag.Length);
            return Result;
        }

        private static byte[] EncryptBlob(byte[] Plain, string Product, string Version, byte Seed)
        {
            var ProductBytes = Encoding.ASCII.GetBytes(Product + "\0");
            var VersionBytes = Encoding.ASCII.GetBytes(Version + "\0");
            var EncProduct = Bcrypt(Seed, ProductBytes);
            var EncVersion = Bcrypt(EncProduct[0], VersionBytes);
            var EncData = Bcrypt(EncVersion[0], Plain);

            using (var Stream = new MemoryStream())
            {
                using (var Writer = new BinaryWriter(Stream, Encoding.ASCII, true))
                {
                    var Magic = Encoding.ASCII.GetBytes("start\0");
                    Writer.Write(Magic);
                    Writer.Write(Seed);
                    Writer.Write(Be(ProductBytes.Length));
                    Writer.Write(EncProduct);
                    Writer.Write(Be(VersionBytes.Length));
                    Writer.Write(EncVersion);
                    Writer.Write(Be(Plain.Length));
                    Writer.Write(EncData);
                    Writer.Write(Be(unchecked((int)Checksum(Plain, (uint)Plain.Length))));
                }
                return Stream.ToArray();
            }
        }

        private static byte[] Bcrypt(byte Seed, byte[] Source)
        {
            const int StateLen = 256;
            var Key = new byte[8];
            Key[0] = Seed;
            Encoding.ASCII.GetBytes("Buffalo").CopyTo(Key, 1);
            var State = new byte[StateLen];
            for (var I = 0; I < StateLen; I++)
                State[I] = (byte)I;

            uint K = 0;
            var J = 0;
            for (var I = 0; I < StateLen; I++, J = (J + 1) % Key.Length)
            {
                var T = State[I];
                K = (K + Key[J] + T) % StateLen;
                State[I] = State[K];
                State[K] = T;
            }

            var Result = new byte[Source.Length];
            int Ii = 0, Jj = 0;
            for (var N = 0; N < Source.Length; N++)
            {
                Ii = (Ii + 1) % StateLen;
                Jj = (Jj + State[Ii]) % StateLen;
                var T = State[Jj];
                State[Jj] = State[Ii];
                State[Ii] = T;
                Result[N] = (byte)(Source[N] ^ State[(State[Ii] + State[Jj]) % StateLen]);
            }
            return Result;
        }

        private static uint Checksum(byte[] Data, uint Init)
        {
            var C = Init;
            foreach (var Item in Data)
            {
                C ^= (uint)(sbyte)Item;
                for (var I = 0; I < 8; I++)
                    C = (C >> 1) ^ ((C & 1) != 0 ? 0xedb88320u : 0u);
            }
            return C;
        }

        private static byte[] Be(int Value) => new[]
        {
            (byte)(Value >> 24), (byte)(Value >> 16), (byte)(Value >> 8), (byte)Value
        };

        private static void WriteBe32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)(Value >> 24);
            Data[Offset + 1] = (byte)(Value >> 16);
            Data[Offset + 2] = (byte)(Value >> 8);
            Data[Offset + 3] = (byte)Value;
        }
    }
}
