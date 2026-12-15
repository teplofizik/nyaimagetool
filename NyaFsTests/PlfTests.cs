using NyaFs.Filesystem.Universal;
using NyaFs.ImageFormat;
using NyaFsParrot;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class PlfTests
    {
        private static void WriteU32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
            Data[Offset + 2] = (byte)(Value >> 16);
            Data[Offset + 3] = (byte)(Value >> 24);
        }

        private static byte[] Element(string Name, uint Flags, byte[] Content = null, string Target = null)
        {
            var Result = new List<byte>();
            Result.AddRange(Encoding.UTF8.GetBytes(Name));
            Result.Add(0);
            var Header = new byte[12];
            WriteU32(Header, 0, Flags);
            Result.AddRange(Header);
            if (Target != null)
            {
                Result.AddRange(Encoding.UTF8.GetBytes(Target));
                Result.Add(0);
            }
            else if (Content != null)
            {
                Result.AddRange(Content);
            }
            return Result.ToArray();
        }

        private static byte[] Gzip(byte[] Data)
        {
            using (var Output = new MemoryStream())
            {
                using (var Gz = new GZipStream(Output, CompressionMode.Compress, true))
                    Gz.Write(Data, 0, Data.Length);
                return Output.ToArray();
            }
        }

        private static byte[] Build()
        {
            var Entries = new List<(uint Type, byte[] Payload, uint Uncompressed)>();

            Entries.Add((0x0B, Encoding.ASCII.GetBytes("config-table"), 0)); // partition
            Entries.Add((0x09, Element("etc", 0x41ED), 0));                  // directory
            Entries.Add((0x09, Element("etc/passwd", 0x81A4, Encoding.ASCII.GetBytes("root:x:0:0:root:/root:/bin/sh\n")), 0));
            Entries.Add((0x09, Element("etc/init.d/rcS", 0x81ED, Encoding.ASCII.GetBytes("#!/bin/sh\necho hi\n")), 0));

            var GzName = Element("bin/tool", 0x81ED, Encoding.ASCII.GetBytes("hello-plf"));
            Entries.Add((0x09, Gzip(GzName), (uint)GzName.Length));

            Entries.Add((0x09, Element("home", 0xA1FF, Target: "/data/home"), 0)); // symlink

            var Total = 56;
            foreach (var E in Entries)
                Total += 20 + E.Payload.Length + ((4 - (E.Payload.Length % 4)) % 4);

            var Data = new byte[Total];
            Buffer.BlockCopy(Encoding.ASCII.GetBytes("PLF!"), 0, Data, 0, 4);
            WriteU32(Data, 4, 13);
            WriteU32(Data, 8, 56);
            WriteU32(Data, 12, 20);
            WriteU32(Data, 36, 1);
            WriteU32(Data, 52, (uint)Total);

            var Position = 56;
            foreach (var E in Entries)
            {
                WriteU32(Data, Position, E.Type);
                WriteU32(Data, Position + 4, (uint)E.Payload.Length);
                WriteU32(Data, Position + 16, E.Uncompressed);
                Buffer.BlockCopy(E.Payload, 0, Data, Position + 20, E.Payload.Length);
                Position += 20 + E.Payload.Length;
                Position = (Position + 3) & ~3;
            }

            return Data;
        }

        [Fact]
        public void Parses_Synthetic()
        {
            var Data = Build();
            Assert.True(PlfImage.DetectHeader(Data, Data.Length));

            var Plf = PlfImage.TryParse(Data);
            Assert.NotNull(Plf);
            Assert.Equal(6, Plf.EntryCount);

            var Passwd = Plf.Find("etc/passwd");
            Assert.NotNull(Passwd);
            Assert.StartsWith("root:x:0:0:", Encoding.ASCII.GetString(Passwd.Data));

            var Tool = Plf.Find("bin/tool");
            Assert.NotNull(Tool);
            Assert.Equal("hello-plf", Encoding.ASCII.GetString(Tool.Data));

            var Link = Plf.Find("home");
            Assert.True(Link.IsLink);
            Assert.Equal("/data/home", Link.Target);

            var Partition = Plf.Find("part_config");
            Assert.Equal("config-table", Encoding.ASCII.GetString(Partition.Data));

            var Reader = new PlfReader(Data);
            Assert.True(Reader.Correct);
            var Root = Reader.ReadDir("/");
            Assert.Equal(4, Root.Length); // part_config + etc + bin + home
            Assert.Equal("root:x:0:0:root:/root:/bin/sh\n", Encoding.ASCII.GetString(Reader.Read("/etc/passwd")));
            Assert.Equal("/data/home", Reader.ReadLink("/home"));
            Assert.True(Reader.ReadDir("/etc").Length > 0);
        }

        [Fact]
        public void Reads_Real_Bebop2()
        {
            var Path = TestCorpus.Resolve("private/vendor-raw/parrot-bebop2-4.7.1.plf");
            if (!File.Exists(Path)) return;

            var Data = File.ReadAllBytes(Path);
            var Plf = PlfImage.TryParse(Data);
            Assert.NotNull(Plf);
            Assert.Equal(1313, Plf.EntryCount);

            var Passwd = Plf.Find("etc/passwd");
            Assert.NotNull(Passwd);
            Assert.Equal(413, Passwd.Data.Length);
            Assert.StartsWith("root:x:0:0:", Encoding.ASCII.GetString(Passwd.Data));

            var RcS = Plf.Find("etc/init.d/rcS");
            Assert.NotNull(RcS);
            Assert.StartsWith("#!/bin/sh", Encoding.ASCII.GetString(RcS.Data));

            var Install = Plf.Find("part_install");
            Assert.NotNull(Install);
            Assert.Equal(4546428, Install.Data.Length);
            Assert.Equal("PLF!", Encoding.ASCII.GetString(Install.Data, 0, 4));

            Assert.Equal("/data/home", Plf.Find("home").Target);

            var Reader = new PlfReader(Data);
            Assert.True(Reader.Correct);
            Assert.Contains(Reader.ReadDir("/"), E => E.Path == "/etc" && E.NodeType == NyaFs.Filesystem.Universal.Types.FilesystemItemType.Directory);
        }

        [Fact]
        public void Rejects_Broken()
        {
            var Data = Build();
            Assert.False(PlfImage.Detect(new byte[128]));

            var BadMagic = (byte[])Data.Clone();
            BadMagic[0] = (byte)'X';
            Assert.Null(PlfImage.TryParse(BadMagic));
            Assert.False(PlfImage.DetectHeader(BadMagic, BadMagic.Length));

            var BadSize = (byte[])Data.Clone();
            WriteU32(BadSize, 52, (uint)(Data.Length + 100));
            Assert.Null(PlfImage.TryParse(BadSize));
            Assert.False(PlfImage.DetectHeader(BadSize, BadSize.Length));

            var BadHeader = (byte[])Data.Clone();
            WriteU32(BadHeader, 8, 4);
            Assert.Null(PlfImage.TryParse(BadHeader));
        }
    }
}
