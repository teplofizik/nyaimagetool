using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using NyaFs.ImageFormat;
using NyaFsTpLinkFw;
using Xunit;

namespace NyaFsTests
{
    public class TpLinkSafeloaderTests
    {
        private static readonly byte[] Salt =
        {
            0x7a, 0x2b, 0x15, 0xed, 0x9b, 0x98, 0x59, 0x6d,
            0xe5, 0x04, 0xab, 0x44, 0xac, 0x2a, 0x9f, 0x4e
        };

        [Fact]
        public void Parses_Synthetic_Safeloader()
        {
            const int Size = 0x2000;
            var Data = new byte[Size];
            Array.Fill(Data, (byte)0xFF);
            Array.Clear(Data, 0x14, 0x1000);

            var Table =
                "fwup-ptn partition-table base 0x00800 size 0x00010\t\r\n" +
                "fwup-ptn soft-version base 0x00810 size 0x00020\t\r\n" +
                "fwup-ptn support-list base 0x00830 size 0x00100\t\r\n" +
                "fwup-ptn os-image base 0x00930 size 0x00100\t\r\n" +
                "fwup-ptn file-system base 0x00a30 size 0x00200\t\r\n" +
                "fwup-ptn extra-para base 0x00c30 size 0x00004\t\r\n";
            var TableBytes = Encoding.ASCII.GetBytes(Table);
            TableBytes.CopyTo(Data, 0x1014);
            Data[0x1014 + TableBytes.Length] = 0;

            WriteMeta(Data, 0x1014 + 0x810, "soft_ver:1.2.3\n");
            WriteMeta(Data, 0x1014 + 0x830,
                "SupportList:\n{product_name:Archer C6,product_ver:2.0.0}\n{product_name:Archer C6,product_ver:2.0.0}\n{product_name:Archer A6,product_ver:2.0.0}\n");
            Encoding.ASCII.GetBytes("uImage").CopyTo(Data, 0x1014 + 0x930);
            Encoding.ASCII.GetBytes("hsqs").CopyTo(Data, 0x1014 + 0xA30);
            WriteBe32(Data, 0, Size);
            using (var Md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5))
            {
                Md5.AppendData(Salt);
                Md5.AppendData(Data, 0x14, Size - 0x14);
                Md5.GetHashAndReset().CopyTo(Data, 4);
            }

            var Fw = TpLinkSafeloaderImage.TryParse(new ImageData(Data));
            Assert.NotNull(Fw);
            Assert.True(Fw.Md5Valid);
            Assert.Equal(Size, Fw.ImageSize);
            Assert.Equal("1.2.3", Fw.SoftVersion);
            Assert.Equal(new[] { "Archer C6", "Archer A6" }, Fw.SupportedProducts);
            Assert.Equal(6, Fw.Partitions.Length);
            Assert.Equal(0x1014 + 0x930, Fw.Partitions.Single(P => P.Name == "os-image").Offset);
            Assert.Equal(0x100, Fw.Partitions.Single(P => P.Name == "os-image").Size);

            var Plugin = new NyaFsTpLinkSafeloaderPlugin();
            Assert.True(Plugin.DetectImage(new ImageData(Data)));
            var Images = Plugin.GetImages(new ImageData(Data));
            Assert.Equal(new[] { "kernel", "rootfs" }, Images.Select(I => I.Name).ToArray());
            Assert.Equal(ImageKind.Kernel, Images[0].Kind);
            Assert.Equal(0x1014 + 0x930, Images[0].Offset);
            Assert.Equal(0x1014 + 0xA30, Images[1].Offset);
            Assert.Equal(0x200, Images[1].Size);
            Assert.Equal("u", Encoding.ASCII.GetString(Images[0].Content, 0, 1));
            Assert.Equal("h", Encoding.ASCII.GetString(Images[1].Content, 0, 1));
        }

        [Fact]
        public void Rejects_Bad_Md5_Or_Table()
        {
            var Data = new byte[0x2000];
            WriteBe32(Data, 0, (uint)Data.Length);
            Assert.Null(TpLinkSafeloaderImage.TryParse(new ImageData(Data)));

            // Valid preamble shape but MD5 is wrong.
            Array.Fill(Data, (byte)0xFF);
            var Table = Encoding.ASCII.GetBytes("fwup-ptn os-image base 0x00870 size 0x00100\t\r\n");
            Table.CopyTo(Data, 0x1014);
            Data[0x1014 + Table.Length] = 0;
            Assert.Null(TpLinkSafeloaderImage.TryParse(new ImageData(Data)));
            Assert.False(new NyaFsTpLinkSafeloaderPlugin().DetectImage(new ImageData(Data)));
        }

        [Fact]
        public void Parses_Real_Archer_C6_V2_Factory_If_Available()
        {
            var Path = TestCorpus.Resolve("private/router-quirks/tplink-archer-c6-v2/factory.bin");
            if (!File.Exists(Path))
                return;

            var Data = File.ReadAllBytes(Path);
            var Fw = TpLinkSafeloaderImage.TryParse(new ImageData(Data));
            Assert.NotNull(Fw);
            Assert.True(Fw.Md5Valid);
            Assert.Equal(Data.Length, Fw.ImageSize);
            Assert.Equal("1.9.1", Fw.SoftVersion);
            Assert.Contains("Archer C6", Fw.SupportedProducts);
            var Os = Fw.Partitions.Single(P => P.Name == "os-image");
            Assert.Equal(0x2144, Os.Offset);
            Assert.Equal(0x23ACA5, Os.Size);
            var Root = Fw.Partitions.Single(P => P.Name == "file-system");
            Assert.Equal(0x23CDE9, Root.Offset);
            Assert.Equal(0x410004, Root.Size);
            Assert.Equal("hsqs", Encoding.ASCII.GetString(Data, (int)Root.Offset, 4));

            var Plugin = new NyaFsTpLinkSafeloaderPlugin();
            Assert.True(Plugin.DetectImage(new ImageData(Data)));
            var Images = Plugin.GetImages(new ImageData(Data));
            Assert.Equal(new[] { "kernel", "rootfs" }, Images.Select(I => I.Name).ToArray());
            Assert.Equal(0x2144, Images[0].Offset);
            Assert.Equal(0x23CDE9, Images[1].Offset);
        }

        private static void WriteMeta(byte[] Data, int Offset, string Text)
        {
            var Bytes = Encoding.ASCII.GetBytes(Text);
            WriteBe32(Data, Offset, (uint)Bytes.Length);
            Bytes.CopyTo(Data, Offset + 8);
        }

        private static void WriteBe32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)(Value >> 24);
            Data[Offset + 1] = (byte)(Value >> 16);
            Data[Offset + 2] = (byte)(Value >> 8);
            Data[Offset + 3] = (byte)Value;
        }
    }
}
