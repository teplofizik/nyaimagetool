using NyaFs.Filesystem.Ntfs;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    /// <summary>
    /// NTFS compressed non-resident attributes (LZNT1). The reference fixture is created by
    /// ntfs-3g itself in a FILE_ATTRIBUTE_COMPRESSED directory and read back by ntfs-3g
    /// (see tools/make_ntfs_compressed_fixture.py).
    /// </summary>
    public class NtfsCompressedTests
    {
        private const long ImageSize = 64L << 20;

        private const string RepeatUnit =
            "The quick brown fox jumps over the lazy dog 0123456789. " +
            "NyaFs NTFS LZNT1 compression fixture.\n";

        private static byte[] RepeatData(int Length)
        {
            var Unit = Encoding.ASCII.GetBytes(RepeatUnit);
            var Result = new byte[Length];
            for (int I = 0; I < Length; I++)
                Result[I] = Unit[I % Unit.Length];
            return Result;
        }

        private static byte[] RawData(string Seed, int Length)
        {
            var Result = new byte[Length];
            int Pos = 0;
            int Index = 0;
            while (Pos < Length)
            {
                var Hash = SHA256.HashData(Encoding.ASCII.GetBytes(Seed + ":" + Index));
                int Copy = Math.Min(Hash.Length, Length - Pos);
                Array.Copy(Hash, 0, Result, Pos, Copy);
                Pos += Copy;
                Index++;
            }
            return Result;
        }

        private static byte[] ChunkMixData()
        {
            var Result = RepeatData(64 * 1024);
            var Raw = RawData("chunk", 4096);
            Array.Copy(Raw, 0, Result, 16384, 4096);
            return Result;
        }

        private static byte[] LoadFixture()
        {
            var Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "ntfs",
                "ntfs_compressed.img.gz");
            if (!File.Exists(Path))
                return null;

            using var Stream = File.OpenRead(Path);
            using var Gzip = new GZipStream(Stream, CompressionMode.Decompress);
            using var Output = new MemoryStream();
            Gzip.CopyTo(Output);
            return Output.ToArray();
        }

        private static string Sha256(byte[] Data) => Convert.ToHexString(SHA256.HashData(Data));

        private static FilesystemEntry Find(FilesystemEntry[] Entries, string Name) =>
            Entries.Single(E => (E.ShortName == Name) || (E.ShortName == "/" + Name));

        private static Dictionary<string, byte[]> ExpectedFiles()
        {
            var Result = new Dictionary<string, byte[]>
            {
                ["rep20k.bin"] = RepeatData(20 * 1024),
                ["rep64k.bin"] = RepeatData(64 * 1024),
                ["rep130k.bin"] = RepeatData(130 * 1024),
                ["random200k.bin"] = RawData("raw", 200 * 1024),
                ["mixed.bin"] = RepeatData(64 * 1024)
                    .Concat(RawData("mix", 64 * 1024))
                    .Concat(RepeatData(64 * 1024)).ToArray(),
                ["chunkmix.bin"] = ChunkMixData(),
                ["sparse.bin"] = RepeatData(20 * 1024)
                    .Concat(new byte[200 * 1024 - 20 * 1024]).ToArray(),
                ["zeros200k.bin"] = new byte[200 * 1024],
                ["empty.bin"] = Array.Empty<byte>(),
                ["small.txt"] = Encoding.ASCII.GetBytes("small resident payload " + new string('x', 10)),
                ["sub/nested.bin"] = RepeatData(70 * 1024),
            };
            return Result;
        }

        [Fact]
        public void Ntfs_CompressedReferenceFixture()
        {
            var Image = LoadFixture();
            if (Image == null)
                return;

            Assert.True(NtfsReader.IsNtfs(Image));
            Assert.Equal(FsType.Ntfs, FilesystemDetector.DetectFs(Image));

            var Reader = new NtfsReader(Image);
            var Root = Reader.ReadDir("/");
            Assert.Single(Root);
            Assert.Equal("cdir", Find(Root, "cdir").ShortName);

            var Cdir = Reader.ReadDir("/cdir");
            Assert.Contains(Cdir, E => E.ShortName == "sub" &&
                E.NodeType == FilesystemItemType.Directory);
            Assert.Contains(Cdir, E => E.ShortName == "link" &&
                E.NodeType == FilesystemItemType.SymLink);
            Assert.Equal("rep20k.bin", Reader.ReadLink("/cdir/link"));

            var Files = ExpectedFiles();
            foreach (var Pair in Files)
            {
                string Path = "/cdir/" + Pair.Key;
                var Got = Reader.Read(Path);
                Assert.NotNull(Got);
                Assert.Equal(Pair.Value.Length, Got.Length);
                Assert.Equal(Pair.Value, Got);
                Assert.Equal(Sha256(Pair.Value), Sha256(Got));
            }

            // Sizes exposed by the directory listing are the logical data sizes.
            Assert.Equal(20u * 1024, Find(Cdir, "rep20k.bin").Size);
            Assert.Equal(130u * 1024, Find(Cdir, "rep130k.bin").Size);
            Assert.Equal(200u * 1024, Find(Cdir, "random200k.bin").Size);
            Assert.Equal(192u * 1024, Find(Cdir, "mixed.bin").Size);
            Assert.Equal(64u * 1024, Find(Cdir, "chunkmix.bin").Size);
            Assert.Equal(200u * 1024, Find(Cdir, "sparse.bin").Size);
            Assert.Equal(200u * 1024, Find(Cdir, "zeros200k.bin").Size);
            Assert.Equal(0u, Find(Cdir, "empty.bin").Size);

            // Hard link shares the compressed MFT record with rep20k.bin.
            var A = Find(Cdir, "rep20k.bin");
            var B = Find(Cdir, "hard.bin");
            Assert.Equal(A.InodeId, B.InodeId);
            Assert.Equal(2u, B.LinkCount);
            Assert.Equal(RepeatData(20 * 1024), Reader.Read("/cdir/hard.bin"));

            // Oracle SHA-256 values recorded by ntfs-3g readback in the fixture generator.
            Assert.Equal("71A0D6AAE1581270BA5B4AA2E2779CE9F1E378A6114A82CE57F46804B5CB7E96",
                Sha256(Reader.Read("/cdir/rep20k.bin")));
            Assert.Equal("4DF8CD47EC13912BE8F55114F2749CF99E1064B24D0E7A5305D33D416B5D3CDF",
                Sha256(Reader.Read("/cdir/rep64k.bin")));
            Assert.Equal("3DA401A8BE6D984B23C713CFA058A892DA47F5DFD397C8514411732CEA71476D",
                Sha256(Reader.Read("/cdir/rep130k.bin")));
            Assert.Equal("39E32DB7D3D12B87317EF92B00DB851FE188C3844281FDF3F679F2D052D65264",
                Sha256(Reader.Read("/cdir/random200k.bin")));
            Assert.Equal("BA37782A384D9F4B11927565D01E0962ABF6916A76A803C8ADB2C6810E4E3BE4",
                Sha256(Reader.Read("/cdir/mixed.bin")));
            Assert.Equal("C7638CD1BDCC5533BE422AE3EDA68CFB84E19F223C270E3A4209F87744003CD1",
                Sha256(Reader.Read("/cdir/chunkmix.bin")));
            Assert.Equal("A57FD2F90A2A955AC07007EF829417B0D86F655C8E29AF6328725F1F16F12781",
                Sha256(Reader.Read("/cdir/sparse.bin")));
            Assert.Equal("8EAFC7BD411C1F02B9E972A83D2B0A4164EEFC5EF51E6B63AD7ACC78BE4AD44F",
                Sha256(Reader.Read("/cdir/zeros200k.bin")));
            Assert.Equal("76B29A2B2A2A2ED13C7E643A557EBF916AF86871B917635E4A041FC1A4C40CFA",
                Sha256(Reader.Read("/cdir/sub/nested.bin")));
            Assert.Equal("701622B4D5435FABD047E2FCA343D22D0F92D3D9324239A629468A605306B318",
                Sha256(Reader.Read("/cdir/small.txt")));
        }

        [Fact]
        public void Ntfs_CompressedLoadStoreReadDense()
        {
            var Image = LoadFixture();
            if (Image == null)
                return;

            var Fs = new LinuxFilesystem();
            new BaseFsReader(FsType.Unknown, new NtfsReader(Image)).ReadToFs(Fs);
            Fs.FsSize = ImageSize;

            var Writer = new NtfsWriter(ImageSize, "DENSECOMP");
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var Stored = Writer.RawStream;
            Assert.True(NtfsReader.IsNtfs(Stored));

            var Reader = new NtfsReader(Stored);
            var Expected = ExpectedFiles();
            foreach (var Pair in Expected)
            {
                var Got = Reader.Read("/cdir/" + Pair.Key);
                Assert.NotNull(Got);
                Assert.Equal(Pair.Value, Got);
            }
            Assert.Equal(RepeatData(20 * 1024), Reader.Read("/cdir/hard.bin"));
            Assert.Equal(20u * 1024, Find(Reader.ReadDir("/cdir"), "rep20k.bin").Size);
            Assert.Empty(Reader.ReadDir("/cdir/empty.bin"));
            Assert.Single(Reader.ReadDir("/cdir/sub"));
        }

        [Fact]
        public void Ntfs_Lznt1ChunkBoundaries()
        {
            var Dst = new byte[NtfsLznt1.ChunkSize];

            // Literal 'A' then an overlapping phrase at offset 1 with length 3: "AAAA".
            var Overlap = new byte[] { 0x02, (byte)'A', 0x00, 0x00 };
            Assert.Equal(4, NtfsLznt1.DecompressChunk(Overlap, 0, Overlap.Length, Dst));
            Assert.Equal(new byte[] { (byte)'A', (byte)'A', (byte)'A', (byte)'A' }, Dst.Take(4));

            // Phrase token as the very first token is invalid (nothing to refer to).
            var FirstPhrase = new byte[] { 0x01, 0x00, 0x00 };
            Assert.Equal(-1, NtfsLznt1.DecompressChunk(FirstPhrase, 0, FirstPhrase.Length, Dst));

            // Truncated phrase pair is invalid.
            var TruncatedPair = new byte[] { 0x01, 0x00 };
            Assert.Equal(-1, NtfsLznt1.DecompressChunk(TruncatedPair, 0, TruncatedPair.Length, Dst));

            // Back reference beyond the chunk start.
            var BadBack = new byte[] { 0x03, (byte)'B', 0x10, 0x00 };
            Assert.Equal(-1, NtfsLznt1.DecompressChunk(BadBack, 0, BadBack.Length, Dst));

            // Back reference length that would write past 4096 bytes.
            // Out=1, index=0, split=12: offset=1, length=0xFFF+3=4098.
            var TooLong = new byte[] { 0x03, (byte)'C', 0x00, 0xFF };
            Assert.Equal(-1, NtfsLznt1.DecompressChunk(TooLong, 0, TooLong.Length, Dst));

            // Trailing partial tag (literal missing) ends cleanly with what was decoded.
            var Partial = new byte[] { 0x00, (byte)'D' };
            Array.Clear(Dst, 0, Dst.Length);
            Assert.Equal(1, NtfsLznt1.DecompressChunk(Partial, 0, Partial.Length, Dst));
            Assert.Equal((byte)'D', Dst[0]);

            // Empty payload / bad arguments return safely.
            Assert.Equal(0, NtfsLznt1.DecompressChunk(Array.Empty<byte>(), 0, 0, Dst));
            Assert.Equal(-1, NtfsLznt1.DecompressChunk(null, 0, 0, Dst));
            Assert.Equal(-1, NtfsLznt1.DecompressChunk(Partial, 0, 99, Dst));
            Assert.Equal(-1, NtfsLznt1.DecompressChunk(Partial, 0, 1, new byte[10]));
        }

        [Fact]
        public void Ntfs_Lznt1UnitSafeOnMalformedData()
        {
            // Tiny/empty input leaves the destination untouched.
            var Dst = new byte[8192];
            NtfsLznt1.DecompressUnit(Array.Empty<byte>(), 0, Dst, 0, Dst.Length, Dst.Length);
            Assert.All(Dst, B => Assert.Equal(0, B));
            NtfsLznt1.DecompressUnit(new byte[] { 0x3F }, 1, Dst, 0, Dst.Length, Dst.Length);
            Assert.All(Dst, B => Assert.Equal(0, B));

            // Zero header terminates; bad signature and truncated chunk are ignored.
            var Bad = new byte[64];
            Bad[0] = 0x00; Bad[1] = 0x40; // signature 4, not 3
            NtfsLznt1.DecompressUnit(Bad, Bad.Length, Dst, 0, Dst.Length, Dst.Length);
            Assert.All(Dst, B => Assert.Equal(0, B));

            Bad[0] = 0xFF; Bad[1] = 0x3F; // uncompressed length 4098 but input is 64 bytes
            NtfsLznt1.DecompressUnit(Bad, Bad.Length, Dst, 0, Dst.Length, Dst.Length);
            Assert.All(Dst, B => Assert.Equal(0, B));

            // Uncompressed chunk with a wrong (short) length field is rejected.
            var ShortUncompressed = new byte[4098];
            ShortUncompressed[0] = 0xFE; ShortUncompressed[1] = 0x3F;
            NtfsLznt1.DecompressUnit(ShortUncompressed, ShortUncompressed.Length,
                Dst, 0, Dst.Length, Dst.Length);
            Assert.All(Dst, B => Assert.Equal(0, B));

            // Valid uncompressed 4096-byte chunk (0x3FFF header) followed by malformed data:
            // first chunk is copied, the malformed tail leaves zeroes.
            var Raw = new byte[4096];
            for (int I = 0; I < Raw.Length; I++)
                Raw[I] = (byte)((I * 7 + 3) & 0xFF);
            var Stream = new byte[2 + 4096 + 8];
            Stream[0] = 0xFF; Stream[1] = 0x3F;
            Array.Copy(Raw, 0, Stream, 2, Raw.Length);
            // Second chunk header claims a compressed chunk longer than the input.
            Stream[4098] = 0xFF; Stream[4099] = 0xB0;
            NtfsLznt1.DecompressUnit(Stream, Stream.Length, Dst, 0, Dst.Length, Dst.Length);
            Assert.Equal(Raw, Dst.Take(4096));
            Assert.All(Dst.Skip(4096), B => Assert.Equal(0, B));

            // Compression unit data clipped to UnitLimit / WriteLimit.
            Array.Clear(Dst, 0, Dst.Length);
            NtfsLznt1.DecompressUnit(Stream, Stream.Length, Dst, 0, 100, 50);
            Assert.Equal(Raw.Take(50), Dst.Take(50));
            Assert.All(Dst.Skip(50), B => Assert.Equal(0, B));
        }
    }
}
