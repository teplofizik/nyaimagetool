using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsTpLinkMinifs;
using System;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class TpLinkMinifsTests
    {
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

                foreach (var Dir in new[] { "tplink", "tplink2", "tplink3" })
                {
                    var Corpus = System.IO.Path.Combine(Root, "test", Dir, Name);
                    if (System.IO.File.Exists(Corpus))
                        return Corpus;
                }
            }

            return null;
        }

        [Fact]
        public void Parses_Real_Archer_C6_Minifs_If_Available()
        {
            var Path = Sample("chunk2_chunk2.bin") ?? Sample("chunk2.bin");
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            var Image = MinifsImage.TryParse(Data);
            Assert.NotNull(Image);
            Assert.Equal(3, Image.Version);
            Assert.Equal(362, Image.NumFiles);

            var First = Image.Files[0];
            Assert.Equal("/fw/mtk/WIFI_RAM_CODE_iemi.bin", First.Path);
            Assert.Equal(395008, First.Data.Length);
            Assert.Equal(5748986, Image.Files.Sum(F => F.Data.Length));

            var Widgets = Image.Read("web/js/su/widgets.js");
            Assert.NotNull(Widgets);
            Assert.Equal(250435, Widgets.Length);
            Assert.StartsWith("$.su.Widget.register", Encoding.ASCII.GetString(Widgets));

            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new MinifsFilesystemPlugin());
            var Root = new ImageInspector(Proc.Plugins).Inspect("minifs.bin", Data, "minifs.bin");
            Assert.Equal("minifs", Root.Format);

            var Script = new ScriptParser(new ScriptBaseAll()).ParseScript("minifs", new[] { "load \"" + Path + "\"" });
            Proc.Process(Script);
            var Fs = Proc.GetFs();
            Assert.True(Fs.Loaded);
            Assert.NotNull(Fs.GetElement("web/js/su/widgets.js"));
        }

        [Fact]
        public void Parses_Synthetic_V3()
        {
            var A = Encoding.ASCII.GetBytes("hello v3");
            var B = Encoding.ASCII.GetBytes("second file");
            var Blob = NyaFs.ImageFormat.Compressors.Lzma.CompressWithHeader(Concat(A, B));

            var Names = Encoding.ASCII.GetBytes("dir\0a.txt\0b.txt\0");
            var Data = BuildV3(Names, new (int Dir, int Name, int Offset, int Length)[]
            {
                (0, 4, 0, A.Length),
                (0, 10, A.Length, B.Length)
            }, Blob);

            var Image = MinifsImage.TryParse(Data);
            Assert.NotNull(Image);
            Assert.Equal(3, Image.Version);
            Assert.Equal(2, Image.NumFiles);
            Assert.Equal("hello v3", Encoding.ASCII.GetString(Image.Read("dir/a.txt")));
            Assert.Equal("second file", Encoding.ASCII.GetString(Image.Read("dir/b.txt")));
            Assert.Equal("minifs", InspectFormat(Data));
        }

        [Fact]
        public void Parses_Synthetic_V1()
        {
            var A = Encoding.ASCII.GetBytes("v1 first");
            var B = Encoding.ASCII.GetBytes("v1 second!");
            var BlobA = NyaFs.ImageFormat.Compressors.Lzma.CompressWithHeader(A);
            var BlobB = NyaFs.ImageFormat.Compressors.Lzma.CompressWithHeader(B);

            var Data = BuildV1(new[] { ("/one.txt", BlobA), ("/dir/two.txt", BlobB) });
            var Image = MinifsImage.TryParse(Data);
            Assert.NotNull(Image);
            Assert.Equal(1, Image.Version);
            Assert.Equal(2, Image.NumFiles);
            Assert.Equal("v1 first", Encoding.ASCII.GetString(Image.Read("one.txt")));
            Assert.Equal("v1 second!", Encoding.ASCII.GetString(Image.Read("dir/two.txt")));
        }

        [Fact]
        public void Parses_Synthetic_V2()
        {
            var A = Encoding.ASCII.GetBytes("v2 lzma");
            var B = Encoding.ASCII.GetBytes("v2 raw");
            var BlobA = NyaFs.ImageFormat.Compressors.Lzma.CompressWithHeader(A);

            var Data = BuildV2(new[]
            {
                (BlobA, A.Length, 0),
                (B, B.Length, 2)
            });

            var Image = MinifsImage.TryParse(Data);
            Assert.NotNull(Image);
            Assert.Equal(2, Image.Version);
            Assert.Equal(2, Image.NumFiles);
            Assert.Equal("v2 lzma", Encoding.ASCII.GetString(Image.Files[0].Data));
            Assert.Equal("v2 raw", Encoding.ASCII.GetString(Image.Files[1].Data));
            Assert.StartsWith("file_0_", Image.Files[0].Path);
        }

        [Fact]
        public void Parses_Synthetic_V2_Lzma2014_Alone()
        {
            var A = Encoding.ASCII.GetBytes("v2 lzma_2014 alone");
            var Blob = NyaFs.ImageFormat.Compressors.Lzma.CompressWithHeader(A);

            var Data = BuildV2(new[] { (Blob, A.Length, 4) });
            var Image = MinifsImage.TryParse(Data);
            Assert.NotNull(Image);
            Assert.Equal(2, Image.Version);
            Assert.Equal("v2 lzma_2014 alone", Encoding.ASCII.GetString(Image.Files[0].Data));
        }

        [Fact]
        public void Parses_Synthetic_V2_Lzma2014_Raw()
        {
            var A = Encoding.ASCII.GetBytes("v2 lzma_2014 raw stream");
            var WithHeader = NyaFs.ImageFormat.Compressors.Lzma.CompressWithHeader(A);
            var Raw = new byte[WithHeader.Length - 13];
            Buffer.BlockCopy(WithHeader, 13, Raw, 0, Raw.Length);

            var Data = BuildV2(new[] { (Raw, A.Length, 4) });
            var Image = MinifsImage.TryParse(Data);
            Assert.NotNull(Image);
            Assert.Equal("v2 lzma_2014 raw stream", Encoding.ASCII.GetString(Image.Files[0].Data));
        }

        [Fact]
        public void Rejects_Invalid_V2_Lzma2014()
        {
            var Blob = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
            var Data = BuildV2(new[] { (Blob, 100, 4) });
            Assert.Null(MinifsImage.TryParse(Data));
        }

        [Fact]
        public void Rejects_Random()
        {
            var Random = new byte[0x2000];
            new System.Random(43).NextBytes(Random);
            Assert.False(MinifsImage.Detect(Random));
        }

        private static string InspectFormat(byte[] Data)
        {
            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new MinifsFilesystemPlugin());
            var Root = new ImageInspector(Proc.Plugins).Inspect("minifs.bin", Data, "minifs.bin");
            return Root.Format;
        }

        private static byte[] BuildV1((string Path, byte[] Blob)[] Files)
        {
            const int InodeSize = 88;
            var Body = 0x1C + Files.Length * InodeSize;
            var Total = Body + Files.Sum(F => F.Blob.Length);
            var Data = new byte[Total];
            WriteHeader(Data, 1, Files.Length, Files.Max(F => F.Blob.Length));

            var BlobOffset = 0;
            for (var I = 0; I < Files.Length; I++)
            {
                var Entry = 0x1C + I * InodeSize;
                var Name = Encoding.ASCII.GetBytes(Files[I].Path);
                Buffer.BlockCopy(Name, 0, Data, Entry, Math.Min(Name.Length, 79));
                WriteBe32(Data, Entry + 80, (uint)Files[I].Blob.Length);
                WriteBe32(Data, Entry + 84, (uint)BlobOffset);
                Buffer.BlockCopy(Files[I].Blob, 0, Data, Body + BlobOffset, Files[I].Blob.Length);
                BlobOffset += Files[I].Blob.Length;
            }

            return Data;
        }

        private static byte[] BuildV2((byte[] Blob, int Uncompressed, int Compression)[] Files)
        {
            var AreaLength = Files.Sum(F => 32 + F.Blob.Length);
            var Data = new byte[0x20 + AreaLength];
            WriteHeader(Data, 2, Files.Length, Files.Max(F => F.Uncompressed));
            WriteBe32(Data, 0x1C, (uint)AreaLength);

            var Cursor = 0;
            for (var I = 0; I < Files.Length; I++)
            {
                var Entry = 0x20 + Cursor;
                for (var K = 0; K < 16; K++)
                    Data[Entry + K] = (byte)(I + 1);

                WriteBe32(Data, Entry + 16, (uint)Files[I].Blob.Length);
                WriteBe32(Data, Entry + 20, (uint)(Cursor + 32));
                WriteBe32(Data, Entry + 24, (uint)Files[I].Uncompressed);
                WriteBe32(Data, Entry + 28, (uint)Files[I].Compression);
                Buffer.BlockCopy(Files[I].Blob, 0, Data, Entry + 32, Files[I].Blob.Length);
                Cursor += 32 + Files[I].Blob.Length;
            }

            return Data;
        }

        private static byte[] BuildV3(byte[] Names, (int Dir, int Name, int Offset, int Length)[] Files, byte[] Blob)
        {
            var Inodes = Files.Length * 20;
            var Meta = 12;
            var Total = 0x1C + 4 + Names.Length + Inodes + Meta + Blob.Length;
            var Data = new byte[Total];
            WriteHeader(Data, 3, Files.Length, Files.Max(F => F.Length));

            var Position = 0x1C;
            WriteBe32(Data, Position, (uint)Names.Length);
            Position += 4;
            Buffer.BlockCopy(Names, 0, Data, Position, Names.Length);
            Position += Names.Length;

            foreach (var File in Files)
            {
                WriteBe32(Data, Position, (uint)File.Dir);
                WriteBe32(Data, Position + 4, (uint)File.Name);
                WriteBe32(Data, Position + 8, 0);
                WriteBe32(Data, Position + 12, (uint)File.Offset);
                WriteBe32(Data, Position + 16, (uint)File.Length);
                Position += 20;
            }

            WriteBe32(Data, Position, 0);
            WriteBe32(Data, Position + 4, (uint)Blob.Length);
            WriteBe32(Data, Position + 8, (uint)Blob.Length);
            Position += 12;
            Buffer.BlockCopy(Blob, 0, Data, Position, Blob.Length);
            return Data;
        }

        private static void WriteHeader(byte[] Data, int Version, int Count, int Largest)
        {
            Encoding.ASCII.GetBytes("MINIFS").CopyTo(Data, 0);
            WriteBe32(Data, 0x10, (uint)Version);
            WriteBe32(Data, 0x14, (uint)Count);
            WriteBe32(Data, 0x18, (uint)Largest);
        }

        private static byte[] Concat(byte[] A, byte[] B)
        {
            var Result = new byte[A.Length + B.Length];
            Buffer.BlockCopy(A, 0, Result, 0, A.Length);
            Buffer.BlockCopy(B, 0, Result, A.Length, B.Length);
            return Result;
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
