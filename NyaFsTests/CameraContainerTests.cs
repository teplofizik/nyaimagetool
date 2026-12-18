using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsDLink;
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class CameraContainerTests
    {
        private static byte[] Pattern(int Length, params byte[] Prefix)
        {
            var Data = new byte[Length];
            for (var I = 0; I < Length; I++)
                Data[I] = (byte)((I * 43 + 5) & 0xFF);
            Buffer.BlockCopy(Prefix, 0, Data, 0, Prefix.Length);
            return Data;
        }

        private static void WriteLe32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
            Data[Offset + 2] = (byte)(Value >> 16);
            Data[Offset + 3] = (byte)(Value >> 24);
        }

        private static uint ReadLe32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));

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
                var Full = System.IO.Path.Combine(Root, "private", "vendor-raw", Name);
                if (File.Exists(Full))
                    return Full;
            }
            return null;
        }

        private static ImageNode Inspect(string Name, byte[] Data, CompositeImagePlugin Plugin)
        {
            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(Plugin);
            return new ImageInspector(Proc.Plugins).Inspect(Name, Data, Name);
        }

        private static byte[] Xor(byte[] Data)
        {
            byte[] Tab = { 0xA1, 0x83, 0x24, 0x78, 0xB3, 0x41, 0x43, 0x56 };
            var Result = new byte[Data.Length];
            for (var I = 0; I < Data.Length; I++)
                Result[I] = (byte)(Data[I] ^ Tab[I % Tab.Length]);
            return Result;
        }

        private static byte[] Md5(params byte[][] Parts)
        {
            using (var H = IncrementalHash.CreateHash(HashAlgorithmName.MD5))
            {
                foreach (var Part in Parts)
                    H.AppendData(Part);
                return H.GetHashAndReset();
            }
        }

        private static byte[] FileSection(string Name, byte[] Content)
        {
            var NameBytes = Encoding.UTF8.GetBytes(Name + "\0");
            var NameLen = new byte[4];
            WriteLe32(NameLen, 0, (uint)NameBytes.Length);
            var DataLen = new byte[4];
            WriteLe32(DataLen, 0, (uint)Content.Length);
            var Hash = Md5(NameLen, NameBytes, DataLen, Content);
            var Cipher = Xor(Content);
            var Result = new byte[24 + 4 + NameBytes.Length + 4 + Cipher.Length];
            Encoding.ASCII.GetBytes("FILE").CopyTo(Result, 0);
            Buffer.BlockCopy(Hash, 0, Result, 4, 16);
            WriteLe32(Result, 20, (uint)(NameBytes.Length + Content.Length + 8));
            Buffer.BlockCopy(NameLen, 0, Result, 24, 4);
            Buffer.BlockCopy(NameBytes, 0, Result, 28, NameBytes.Length);
            Buffer.BlockCopy(DataLen, 0, Result, 28 + NameBytes.Length, 4);
            Buffer.BlockCopy(Cipher, 0, Result, 32 + NameBytes.Length, Cipher.Length);
            return Result;
        }

        private static byte[] CmdSection(string Command)
        {
            var Plain = Encoding.UTF8.GetBytes(Command + "\0");
            var Hash = Md5(Plain);
            var Cipher = Xor(Plain);
            var Result = new byte[24 + Cipher.Length];
            Result[0] = (byte)'C';
            Result[1] = (byte)'M';
            Result[2] = (byte)'D';
            Result[3] = 0;
            Buffer.BlockCopy(Hash, 0, Result, 4, 16);
            WriteLe32(Result, 20, (uint)Cipher.Length);
            Buffer.BlockCopy(Cipher, 0, Result, 24, Cipher.Length);
            return Result;
        }

        private static byte[] BuildPk2(byte[] File, byte[] Cmd)
        {
            var Header = new byte[TenvisPk2Image.HeaderSize];
            Header[0] = (byte)'P';
            Header[1] = (byte)'K';
            Header[2] = (byte)'2';
            Header[3] = 0;
            WriteLe32(Header, 4, 8128);
            WriteLe32(Header, 8, 0x60000000);
            Header[12] = 1;
            Header[13] = 2;
            Header[14] = 3;
            Header[15] = 4;
            WriteLe32(Header, 24, 2);
            var Result = new byte[Header.Length + File.Length + Cmd.Length];
            Buffer.BlockCopy(Header, 0, Result, 0, Header.Length);
            Buffer.BlockCopy(File, 0, Result, Header.Length, File.Length);
            Buffer.BlockCopy(Cmd, 0, Result, Header.Length + File.Length, Cmd.Length);
            return Result;
        }

        [Fact]
        public void TenvisPk2_RoundTrip_And_Plugin()
        {
            var FileData = Pattern(0x1234, (byte)'#', (byte)'!');
            var File = FileSection("/mnt/mtd/boot.sh", FileData);
            var Cmd = CmdSection("killall monitor.sh");
            var Image = BuildPk2(File, Cmd);

            var Parsed = TenvisPk2Image.TryParse(Image);
            Assert.NotNull(Parsed);
            Assert.Equal(8128u, Parsed.CameraType);
            Assert.Equal("GM8128", Parsed.CameraName);
            Assert.Equal(new byte[] { 1, 2, 3, 4 }, Parsed.Version);
            Assert.Equal(2, Parsed.NumSections);
            Assert.Equal(2, Parsed.Sections.Length);
            Assert.Equal("FILE", Parsed.Sections[0].Kind);
            Assert.Equal("/mnt/mtd/boot.sh", Parsed.Sections[0].Name);
            Assert.Equal(FileData, Parsed.Sections[0].Data);
            Assert.Equal("CMD", Parsed.Sections[1].Kind);
            Assert.Equal("killall monitor.sh", Parsed.Sections[1].Name);

            var Node = Inspect("tenvis.pk2", Image, new NyaFsTenvisPk2Plugin());
            Assert.Equal("tenvis-pk2", Node.Format);
            Assert.Single(Node.Children);
            Assert.Equal("mnt/mtd/boot.sh", Node.Children[0].Name);
            Assert.Equal(FileData.Length, Node.Children[0].Size);

            var Bad = (byte[])Image.Clone();
            Bad[28 + 24 + 10] ^= 0xFF;
            Assert.Null(TenvisPk2Image.TryParse(Bad));
            Assert.Null(TenvisPk2Image.TryParse(new byte[0x100]));
        }

        private static uint Crc32(byte[] Data)
        {
            uint Crc = 0xFFFFFFFFu;
            foreach (var B in Data)
            {
                Crc ^= B;
                for (var Bit = 0; Bit < 8; Bit++)
                    Crc = ((Crc & 1) != 0) ? ((Crc >> 1) ^ 0xEDB88320u) : (Crc >> 1);
            }
            return Crc ^ 0xFFFFFFFFu;
        }

        private static byte[] BuildHdvs(string Name, byte[] Content)
        {
            const int HeaderSize = HiSiliconFlsImage.HeaderSize;
            const int BlockSize = HiSiliconFlsImage.BlockHeaderSize;
            var Image = new byte[HeaderSize + BlockSize + Content.Length];
            WriteLe32(Image, 0, HiSiliconFlsImage.Magic);
            WriteLe32(Image, 4, (uint)Image.Length);
            WriteLe32(Image, 8, 1);
            WriteLe32(Image, 12, 0x10000);
            WriteLe32(Image, 16, (uint)Content.Length);
            Encoding.ASCII.GetBytes(Name).CopyTo(Image, HeaderSize);
            Encoding.ASCII.GetBytes("APPLICATION").CopyTo(Image, HeaderSize + 32);
            WriteLe32(Image, HeaderSize + 160, 0x10000);
            WriteLe32(Image, HeaderSize + 164, (uint)Content.Length);
            WriteLe32(Image, HeaderSize + 168, Crc32(Content));
            WriteLe32(Image, HeaderSize + 172, 0);
            WriteLe32(Image, HeaderSize + 176, 0);
            Buffer.BlockCopy(Content, 0, Image, HeaderSize + BlockSize, Content.Length);
            return Image;
        }

        [Fact]
        public void HiSiliconHdvsFls_RoundTrip_And_Plugin()
        {
            var Content = Pattern(0x321, (byte)'H', (byte)'D', (byte)'V', (byte)'S');
            var Image = BuildHdvs("/rootfs.jffs2", Content);

            var Parsed = HiSiliconFlsImage.TryParse(Image);
            Assert.NotNull(Parsed);
            Assert.Single(Parsed.Images);
            Assert.Equal("rootfs.jffs2", Parsed.Images[0].Name);
            Assert.Equal("APPLICATION", Parsed.Images[0].AppType);
            Assert.Equal((uint)Content.Length, Parsed.Images[0].ImageSize);
            Assert.Equal(Content, Parsed.Images[0].Data);

            var Node = Inspect("camera.fls", Image, new NyaFsHiSiliconFlsPlugin());
            Assert.Equal("hisilicon-fls", Node.Format);
            Assert.Single(Node.Children);
            Assert.Equal("rootfs.jffs2", Node.Children[0].Name);
            Assert.Equal(Content.Length, Node.Children[0].Size);

            var Bad = (byte[])Image.Clone();
            Bad[Bad.Length - 1] ^= 0xFF;
            Assert.Null(HiSiliconFlsImage.TryParse(Bad));
            Assert.Null(HiSiliconFlsImage.TryParse(new byte[0x100]));
        }

        private static byte[] BuildDahuaZip(byte[] Entry1, byte[] Entry2)
        {
            using (var Output = new MemoryStream())
            {
                using (var Zip = new ZipArchive(Output, ZipArchiveMode.Create, true))
                {
                    var A = Zip.CreateEntry("kernel.img", CompressionLevel.Optimal);
                    using (var S = A.Open())
                        S.Write(Entry1, 0, Entry1.Length);
                    var B = Zip.CreateEntry("romfs-x.squashfs.img", CompressionLevel.Optimal);
                    using (var S = B.Open())
                        S.Write(Entry2, 0, Entry2.Length);
                }
                var Result = Output.ToArray();
                Result[0] = (byte)'D';
                Result[1] = (byte)'H';
                return Result;
            }
        }

        [Fact]
        public void Dahua_RoundTrip_And_Plugin()
        {
            var A = Pattern(0x300, (byte)'K');
            var B = Pattern(0x500, (byte)'R');
            var Image = BuildDahuaZip(A, B);

            var Parsed = DahuaFirmwareImage.TryParse(Image);
            Assert.NotNull(Parsed);
            Assert.Equal(2, Parsed.NumFiles);
            Assert.Equal("kernel.img", Parsed.Files[0].Name);
            Assert.Equal(A, Parsed.Files[0].Data);
            Assert.Equal("romfs-x.squashfs.img", Parsed.Files[1].Name);
            Assert.Equal(B, Parsed.Files[1].Data);

            var Node = Inspect("dahua.bin", Image, new NyaFsDahuaPlugin());
            Assert.Equal("dahua", Node.Format);
            Assert.Equal(2, Node.Children.Count);
            Assert.Equal("kernel.img", Node.Children[0].Name);
            Assert.Equal(A.Length, Node.Children[0].Size);

            var Bad = (byte[])Image.Clone();
            Bad[0] = (byte)'X';
            Assert.Null(DahuaFirmwareImage.TryParse(Bad));
            Assert.Null(DahuaFirmwareImage.TryParse(new byte[0x100]));
        }

        [Fact]
        public void Dahua_Real_Eos_Sample_If_Available()
        {
            var Path = Sample("dahua-eos.bin");
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            var Parsed = DahuaFirmwareImage.TryParse(Data);
            Assert.NotNull(Parsed);
            Assert.Equal(11, Parsed.NumFiles);
            Assert.Equal("kernel.img", Parsed.Files[2].Name);
            Assert.Equal(2228448, Parsed.Files[2].Data.Length);
            Assert.Equal("romfs-x.squashfs.img", Parsed.Files[4].Name);
            Assert.Equal(909376, Parsed.Files[4].Data.Length);

            var Node = Inspect("dahua.bin", Data, new NyaFsDahuaPlugin());
            Assert.Equal("dahua", Node.Format);
            Assert.Equal(11, Node.Children.Count);
        }

        private static byte[] BuildSmtsec(string[] Names, byte[][] Contents)
        {
            var Count = Names.Length;
            var DataOffset = SmtsecFlsImage.HeaderSize + Count * SmtsecFlsImage.EntrySize;
            var DataSize = Contents.Sum(C => C.Length);
            var Total = DataOffset + DataSize + SmtsecFlsImage.FooterSize;
            var Image = new byte[Total];
            WriteLe32(Image, 0, SmtsecFlsImage.Magic);
            WriteLe32(Image, 4, 0x10);
            WriteLe32(Image, 8, 1);
            WriteLe32(Image, 12, 0x400);
            WriteLe32(Image, 16, (uint)Count);
            WriteLe32(Image, 20, (uint)Total);
            WriteLe32(Image, 24, 1);
            WriteLe32(Image, 60, SmtsecFlsImage.Magic);

            var Pos = DataOffset;
            for (var I = 0; I < Count; I++)
            {
                var Entry = SmtsecFlsImage.HeaderSize + I * SmtsecFlsImage.EntrySize;
                Encoding.ASCII.GetBytes(Names[I]).CopyTo(Image, Entry);
                WriteLe32(Image, Entry + 128, (uint)Contents[I].Length);
                WriteLe32(Image, Entry + 132, (uint)Pos);
                Buffer.BlockCopy(Contents[I], 0, Image, Pos, Contents[I].Length);
                Pos += Contents[I].Length;
            }

            var Footer = Total - SmtsecFlsImage.FooterSize;
            WriteLe32(Image, Footer, SmtsecFlsImage.Magic);
            WriteLe32(Image, Footer + 4, 0x10);
            WriteLe32(Image, Footer + SmtsecFlsImage.FooterSize - 4, SmtsecFlsImage.Magic);
            return Image;
        }

        [Fact]
        public void SmtsecFls_RoundTrip_And_Plugin()
        {
            var A = Pattern(0x180, (byte)'A');
            var B = Pattern(0x220, (byte)'B');
            var Image = BuildSmtsec(new[] { "/boot/uImage", "/rootfs.sqsh" }, new[] { A, B });

            var Parsed = SmtsecFlsImage.TryParse(Image);
            Assert.NotNull(Parsed);
            Assert.Equal(2, Parsed.NumImages);
            Assert.Equal((uint)Image.Length, Parsed.FileSize);
            Assert.Equal(0x400u, Parsed.BlockSize);
            Assert.Equal("boot/uImage", Parsed.Files[0].Name);
            Assert.Equal(A, Parsed.Files[0].Data);
            Assert.Equal("rootfs.sqsh", Parsed.Files[1].Name);
            Assert.Equal(B, Parsed.Files[1].Data);

            var Node = Inspect("camera.fls", Image, new NyaFsSmtsecFlsPlugin());
            Assert.Equal("smtsec-fls", Node.Format);
            Assert.Equal(2, Node.Children.Count);
            Assert.Equal("boot/uImage", Node.Children[0].Name);
            Assert.Equal(A.Length, Node.Children[0].Size);
            Assert.Equal("rootfs.sqsh", Node.Children[1].Name);

            var Bad = (byte[])Image.Clone();
            Bad[Bad.Length - 1] ^= 0xFF;
            Assert.Null(SmtsecFlsImage.TryParse(Bad));
            Assert.Null(SmtsecFlsImage.TryParse(new byte[0x100]));
        }
    }
}
