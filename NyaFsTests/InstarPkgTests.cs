using NyaFs.ImageFormat;
using NyaFs.Archives;
using NyaFsInstar;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class InstarPkgTests
    {
        private static byte[] BuildZip()
        {
            using (var Buffer = new MemoryStream())
            {
                using (var Zip = new ZipArchive(Buffer, ZipArchiveMode.Create, true))
                {
                    var A = Zip.CreateEntry("dir/a.txt");
                    using (var S = A.Open())
                        S.Write(Encoding.ASCII.GetBytes("hello-inst"));

                    var B = Zip.CreateEntry("dir/b.bin", CompressionLevel.NoCompression);
                    using (var S = B.Open())
                        S.Write(new byte[] { 1, 2, 3, 4, 5 });
                }
                return Buffer.ToArray();
            }
        }

        private static byte[] Permute(byte[] Zip, bool AddTrailer = true)
        {
            var Data = (byte[])Zip.Clone();

            // local headers
            var P = 0;
            while (P + 30 <= Data.Length && ReadU32(Data, P) == 0x04034B50u)
            {
                var NameLength = ReadU16(Data, P + 26);
                var ExtraLength = ReadU16(Data, P + 28);
                var Size = ReadU32(Data, P + 18);
                WriteU32(Data, P, 0x07034B50u);
                P += 30 + NameLength + ExtraLength + (int)Size;
            }

            var Eocd = -1;
            for (var I = Data.Length - 22; I >= 0; I--)
                if (ReadU32(Data, I) == 0x06054B50u) { Eocd = I; break; }

            var Central = (int)ReadU32(Data, Eocd + 16);
            var Q = Central;
            while (Q + 46 <= Eocd && ReadU32(Data, Q) == 0x02014B50u)
            {
                var NameLength = ReadU16(Data, Q + 28);
                var ExtraLength = ReadU16(Data, Q + 30);
                var CommentLength = ReadU16(Data, Q + 32);
                WriteU32(Data, Q, 0x08014B50u);
                Q += 46 + NameLength + ExtraLength + CommentLength;
            }

            WriteU32(Data, Eocd, 0x09054B50u);

            if (!AddTrailer)
                return Data;

            var Result = new byte[Data.Length + 128];
            Buffer.BlockCopy(Data, 0, Result, 0, Data.Length);
            Buffer.BlockCopy(Encoding.ASCII.GetBytes("vendor-trailer"), 0, Result, Data.Length, 14);
            return Result;
        }

        private static uint ReadU32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));

        private static int ReadU16(byte[] Data, int Offset) => Data[Offset] | (Data[Offset + 1] << 8);

        private static void WriteU32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
            Data[Offset + 2] = (byte)(Value >> 16);
            Data[Offset + 3] = (byte)(Value >> 24);
        }

        [Fact]
        public void Detects_And_Reads_Permuted_Zip()
        {
            var Plugin = new InstarPkgArchivePlugin();
            var Data = Permute(BuildZip());

            Assert.True(Plugin.DetectArchive(new ImageData(Data)));

            var Archive = Plugin.Open(Data, out var Error);
            Assert.Null(Error);
            Assert.NotNull(Archive);
            using (Archive)
            {
                var Entries = Archive.Entries.ToList();
                Assert.Equal(2, Entries.Count);
                Assert.Equal("dir/a.txt", Entries[0].Name);
                Assert.Equal(10, Entries[0].Size);
                Assert.Equal("hello-inst", Encoding.ASCII.GetString(Entries[0].ReadContent()));
                Assert.Equal(5, Entries[1].ReadContent().Length);
            }

            // A plain ZIP is not ours.
            Assert.False(Plugin.DetectArchive(new ImageData(BuildZip())));
        }

        [Fact]
        public void Reads_Real_In8015_Update_Pkg()
        {
            var Path = TestCorpus.Resolve("private/vendor-raw/instar-in8015-update.pkg");
            if (!File.Exists(Path)) return;

            var Data = File.ReadAllBytes(Path);
            var Plugin = new InstarPkgArchivePlugin();
            Assert.True(Plugin.DetectArchive(new ImageData(Data)));

            var Archive = Plugin.Open(Data, out var Error);
            Assert.Null(Error);
            Assert.NotNull(Archive);
            using (Archive)
            {
                var Entries = Archive.Entries.ToList();
                Assert.Equal(368, Entries.Count);
                Assert.Equal("mnt/mtd/MT7601USTA.dat", Entries[2].Name);

                var Server = Entries.First(E => E.Name == "mnt/mtd/ipc/ipc_server");
                Assert.Equal(640648, Server.Size);
                var Content = Server.ReadContent();
                Assert.Equal(640648, Content.Length);
                Assert.Equal("PK\x03\x04", Encoding.ASCII.GetString(Content, 0, 4));
            }
        }

        [Fact]
        public void Rejects_Broken()
        {
            var Plugin = new InstarPkgArchivePlugin();
            var Data = Permute(BuildZip());

            // Corrupt the EOCD signature -> no detection.
            var NoEocd = (byte[])Data.Clone();
            var Eocd = -1;
            for (var I = NoEocd.Length - 4; I >= 0; I--)
                if (ReadU32(NoEocd, I) == 0x09054B50u) { Eocd = I; break; }
            WriteU32(NoEocd, Eocd, 0x09054B51u);
            Assert.False(Plugin.DetectArchive(new ImageData(NoEocd)));

            // Detection passes but the structure is inconsistent.
            var Broken = (byte[])Data.Clone();
            WriteU32(Broken, 0, 0x07034B51u);
            Assert.False(Plugin.DetectArchive(new ImageData(Broken)));
        }
    }
}
