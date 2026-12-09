using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsVxWorks;
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class VxWorksTests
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

                var Corpus = System.IO.Path.Combine(Root, "test", "vxworks", Name);
                if (System.IO.File.Exists(Corpus))
                    return Corpus;
            }

            return null;
        }

        [Fact]
        public void Parses_Real_WR543G_If_Available()
        {
            var Path = Sample("wr543gv2-en-up.bin");
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            var Fw = VxWorksFirmware.TryParse(new ImageData(Data));
            Assert.NotNull(Fw);
            Assert.Equal(0x54B5L, Fw.HeaderSize);
            Assert.Equal(0x54B5L, Fw.ZlibOffset);
            Assert.Equal(2668912, Fw.Application.Length);
            Assert.Equal(0x1DD1C0L, Fw.MemFsOffset);
            Assert.Equal(16, Fw.MemFs.Files.Length);
            Assert.Equal(1, Fw.MemFs.Version);

            var Common = Fw.MemFs.Read("/rc_filesys/doc/dynaform/common.js");
            Assert.NotNull(Common);
            Assert.Equal(915, Common.Length);
            Assert.StartsWith("function GetMinWidth", Encoding.ASCII.GetString(Common));

            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsVxWorksFirmwarePlugin());
            Proc.Plugins.Load(new MemFsFilesystemPlugin());

            var Root = new ImageInspector(Proc.Plugins).Inspect("wr543g.bin", Data, "wr543g.bin");
            Assert.Equal("tplink-vxworks", Root.Format);
            var MemFs = Root.Children.Single(C => C.Name == "memfs");
            Assert.Equal("memfs", MemFs.Format);

            var Script = new ScriptParser(new ScriptBaseAll()).ParseScript("vx", new[] { "load \"" + Path + "\"" });
            Proc.Process(Script);
            var Fs = Proc.GetFs();
            Assert.True(Fs.Loaded);
            Assert.NotNull(Fs.GetElement("rc_filesys/doc/dynaform/common.js"));
        }

        [Fact]
        public void Parses_Synthetic_MemFs()
        {
            var Image = BuildMemFs();
            var Parsed = MemFsImage.TryParse(Image);
            Assert.NotNull(Parsed);
            Assert.Equal(2, Parsed.Files.Length);
            Assert.Equal(new[] { "/dir" }, Parsed.Directories("/"));
            Assert.Equal("/dir/a.txt", Parsed.DirectFiles("/dir").Single().Path);
            Assert.Equal("hello", Encoding.ASCII.GetString(Parsed.Read("/dir/a.txt")));
            Assert.Equal("abc", Encoding.ASCII.GetString(Parsed.Read("/b.txt")));

            Assert.Equal("memfs", InspectFormat(Image));
        }

        [Fact]
        public void Parses_Synthetic_VxWorks_Container()
        {
            var MemFs = BuildMemFs();
            var App = new byte[0x20000 + MemFs.Length];
            Buffer.BlockCopy(MemFs, 0, App, 0x20000, MemFs.Length);

            byte[] Compressed;
            using (var Output = new MemoryStream())
            {
                using (var Zlib = new ZLibStream(Output, CompressionLevel.Optimal, true))
                    Zlib.Write(App, 0, App.Length);
                Compressed = Output.ToArray();
            }

            const int Offset = 0x1000;
            var Data = new byte[0x20000];
            WriteBe32(Data, 0, (uint)(Data.Length - 20));
            Buffer.BlockCopy(Compressed, 0, Data, Offset, Compressed.Length);

            var Fw = VxWorksFirmware.TryParse(new ImageData(Data));
            Assert.NotNull(Fw);
            Assert.Equal(Offset, Fw.ZlibOffset);
            Assert.Equal(0x20000L, Fw.MemFsOffset);
            Assert.Equal(2, Fw.MemFs.Files.Length);
        }

        [Fact]
        public void Parses_Real_Linksys_Killer_If_Available()
        {
            var Path = Sample("vxworks_killer_g_v06.bin");
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            var Fw = LinksysVxWorksImage.TryParse(new ImageData(Data));
            Assert.NotNull(Fw);
            Assert.Equal("5VGW", Fw.CodePattern);
            Assert.Equal("WRT54G", Fw.Model);
            Assert.Equal("LINKSYS", Fw.Vendor);
            Assert.Equal(0x200, Fw.HeaderLength);
            Assert.True(Fw.ChecksumValid);
            Assert.Single(Fw.Files);
            Assert.Equal("bootrom.bin", Fw.Files[0].Name);
            Assert.Equal(326656, Fw.Files[0].Size);

            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsLinksysVxWorksPlugin());
            var Root = new ImageInspector(Proc.Plugins).Inspect("killer.bin", Data, "killer.bin");
            Assert.Equal("linksys-vxworks", Root.Format);
            Assert.Contains(Root.Children, C => C.Name == "bootrom.bin");
        }

        [Fact]
        public void Parses_Synthetic_Linksys_Image()
        {
            var Data = new byte[0x300];
            Encoding.ASCII.GetBytes("5VGW").CopyTo(Data, 0x00);
            Encoding.ASCII.GetBytes("U2ND").CopyTo(Data, 0x0E);
            Encoding.ASCII.GetBytes("WRT54G").CopyTo(Data, 0x140);
            Encoding.ASCII.GetBytes("LINKSYS").CopyTo(Data, 0x160);
            WriteBe16(Data, 0x106, 0x200);
            WriteBe32(Data, 0x1C0, 2);
            WriteBe32(Data, 0x1C4, 0x100);

            uint Sum = 0;
            for (var I = 0; I < Data.Length; I += 4)
                Sum += ReadBe32(Data, I);
            WriteBe32(Data, 0x108, ~(Sum - 1));

            var Fw = LinksysVxWorksImage.TryParse(new ImageData(Data));
            Assert.NotNull(Fw);
            Assert.True(Fw.ChecksumValid);
            Assert.Equal("vxworks.bin", Fw.Files.Single().Name);
            Assert.Equal(0x200, Fw.Files.Single().Offset);
        }

        [Fact]
        public void Linksys_Writer_RoundTrips_Unchanged()
        {
            var Path = Sample("vxworks_killer_g_v06.bin");
            if (Path == null)
                return;

            var Source = File.ReadAllBytes(Path);
            var Root = new ImageBuildNode { Name = "root", Format = "linksys-vxworks", Raw = Source };
            var Blob = new BaseImageBlob { BuildPlan = new ImageBuildPlan(Root) };

            var Result = new LinksysVxWorksWriter().Build(Blob, out var Error);
            Assert.Null(Error);
            Assert.Equal(Source, Result);
        }

        [Fact]
        public void Linksys_Writer_Replaces_File_And_Checksum()
        {
            var Path = Sample("vxworks_killer_g_v06.bin");
            if (Path == null)
                return;

            var Source = File.ReadAllBytes(Path);
            var Payload = new byte[0x100];
            for (var I = 0; I < Payload.Length; I++)
                Payload[I] = (byte)(I ^ 0x5A);

            var Root = new ImageBuildNode { Name = "root", Format = "linksys-vxworks", Raw = Source, Dirty = true };
            Root.Children.Add(new ImageBuildNode { Name = "bootrom.bin", Raw = Payload, Dirty = true });
            var Blob = new BaseImageBlob { BuildPlan = new ImageBuildPlan(Root) };

            var Result = new LinksysVxWorksWriter().Build(Blob, out var Error);
            Assert.Null(Error);

            var Image = LinksysVxWorksImage.TryParse(new ImageData(Result));
            Assert.NotNull(Image);
            Assert.True(Image.ChecksumValid);
            Assert.Equal("WRT54G", Image.Model);
            Assert.Equal("LINKSYS", Image.Vendor);
            Assert.Single(Image.Files);
            Assert.Equal(0x100, Image.Files[0].Size);
            var Written = new byte[0x100];
            Buffer.BlockCopy(Result, (int)Image.Files[0].Offset, Written, 0, Written.Length);
            Assert.Equal(Payload, Written);
        }

        [Fact]
        public void Linksys_Writer_Drops_File()
        {
            var Source = BuildLinksysImage(new byte[0x10], new byte[0x20]);
            var Root = new ImageBuildNode { Name = "root", Format = "linksys-vxworks", Raw = Source, Dirty = true };
            Root.Children.Add(new ImageBuildNode { Name = "bootrom.bin", Removed = true });
            var Blob = new BaseImageBlob { BuildPlan = new ImageBuildPlan(Root) };

            var Result = new LinksysVxWorksWriter().Build(Blob, out var Error);
            Assert.Null(Error);

            var Image = LinksysVxWorksImage.TryParse(new ImageData(Result));
            Assert.NotNull(Image);
            Assert.True(Image.ChecksumValid);
            Assert.Single(Image.Files);
            Assert.Equal("vxworks.bin", Image.Files[0].Name);
        }

        private static byte[] BuildLinksysImage(params byte[][] Files)
        {
            long Total = 0x200;
            foreach (var File in Files)
                Total += File.Length;

            var Data = new byte[(Total + 3) / 4 * 4];
            Encoding.ASCII.GetBytes("5VGW").CopyTo(Data, 0x00);
            Encoding.ASCII.GetBytes("U2ND").CopyTo(Data, 0x0E);
            Encoding.ASCII.GetBytes("WRT54G").CopyTo(Data, 0x140);
            Encoding.ASCII.GetBytes("LINKSYS").CopyTo(Data, 0x160);
            WriteBe16(Data, 0x106, 0x200);

            var Offset = 0x200;
            for (var I = 0; I < Files.Length; I++)
            {
                WriteBe32(Data, 0x1C0 + I * 8, (uint)(I + 1));
                WriteBe32(Data, 0x1C4 + I * 8, (uint)Files[I].Length);
                Buffer.BlockCopy(Files[I], 0, Data, Offset, Files[I].Length);
                Offset += Files[I].Length;
            }

            uint Sum = 0;
            for (var I = 0; I < Data.Length; I += 4)
                Sum += ReadBe32(Data, I);
            WriteBe32(Data, 0x108, ~(Sum - 1));
            return Data;
        }

        [Fact]
        public void Rejects_Random()
        {
            var Random = new byte[0x20000];
            new System.Random(41).NextBytes(Random);
            Assert.False(VxWorksFirmware.Detect(new ImageData(Random)));
            Assert.False(MemFsImage.Detect(Random));
        }

        private static string InspectFormat(byte[] Data)
        {
            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new MemFsFilesystemPlugin());
            var Root = new ImageInspector(Proc.Plugins).Inspect("memfs.bin", Data, "memfs.bin");
            return Root.Format;
        }

        private static byte[] BuildMemFs()
        {
            const int Count = 2;
            const int EntriesEnd = MemFsImage.HeaderSize + Count * MemFsImage.EntrySize;
            var A = Encoding.ASCII.GetBytes("hello");
            var B = Encoding.ASCII.GetBytes("abc");
            var Data = new byte[EntriesEnd + A.Length + B.Length];

            for (var I = 0; I < MemFsImage.MagicSize; I += 2)
            {
                Data[I] = (byte)'O';
                Data[I + 1] = (byte)'W';
            }

            WriteBe32(Data, 0x20, 1);
            WriteBe32(Data, 0x24, Count);

            WriteEntry(Data, MemFsImage.HeaderSize, "/dir/a.txt", A.Length, EntriesEnd);
            WriteEntry(Data, MemFsImage.HeaderSize + MemFsImage.EntrySize, "/b.txt", B.Length, EntriesEnd + A.Length);

            Buffer.BlockCopy(A, 0, Data, EntriesEnd, A.Length);
            Buffer.BlockCopy(B, 0, Data, EntriesEnd + A.Length, B.Length);
            return Data;
        }

        private static void WriteEntry(byte[] Data, int Offset, string Name, int Size, int FileOffset)
        {
            var Bytes = Encoding.ASCII.GetBytes(Name);
            Buffer.BlockCopy(Bytes, 0, Data, Offset, Bytes.Length);
            WriteBe32(Data, Offset + 0x40, (uint)Size);
            WriteBe32(Data, Offset + 0x44, (uint)FileOffset);
        }

        private static void WriteBe32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)(Value >> 24);
            Data[Offset + 1] = (byte)(Value >> 16);
            Data[Offset + 2] = (byte)(Value >> 8);
            Data[Offset + 3] = (byte)Value;
        }

        private static void WriteBe16(byte[] Data, int Offset, ushort Value)
        {
            Data[Offset] = (byte)(Value >> 8);
            Data[Offset + 1] = (byte)Value;
        }

        private static uint ReadBe32(byte[] Data, int Offset) =>
            (uint)((Data[Offset] << 24) | (Data[Offset + 1] << 16) | (Data[Offset + 2] << 8) | Data[Offset + 3]);
    }
}
