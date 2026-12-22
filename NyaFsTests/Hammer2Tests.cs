using FsDir = NyaFs.Filesystem.Universal.Items.Dir;
using FsFile = NyaFs.Filesystem.Universal.Items.File;
using FsLink = NyaFs.Filesystem.Universal.Items.SymLink;
using FsFifo = NyaFs.Filesystem.Universal.Items.Fifo;
using FsSocket = NyaFs.Filesystem.Universal.Items.Socket;
using FsChar = NyaFs.Filesystem.Universal.Items.Char;
using FsBlock = NyaFs.Filesystem.Universal.Items.Block;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsAncientFs;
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
    public class Hammer2Tests
    {
        private const long Vol8G = 8L * 1024 * 1024 * 1024;
        private static readonly DateTime FixedTime =
            new DateTime(2021, 5, 6, 7, 8, 9, DateTimeKind.Utc);

        private sealed class SparseStore : IRandomAccessStore
        {
            public long LengthValue;
            public readonly Dictionary<long, byte[]> Pages = new Dictionary<long, byte[]>();
            public long Length => LengthValue;

            public static SparseStore FromSparse(byte[] Data)
            {
                if ((Data.Length < 20) || (Data[0] != 'H') || (Data[1] != '2') ||
                    (Data[2] != 'S') || (Data[3] != 'P') || (Data[4] != '1'))
                    throw new InvalidDataException("bad sparse fixture");
                var S = new SparseStore
                {
                    LengthValue = BitConverter.ToInt64(Data, 8)
                };
                int Count = BitConverter.ToInt32(Data, 16);
                int Pos = 20;
                for (int I = 0; I < Count; I++)
                {
                    long Off = BitConverter.ToInt64(Data, Pos);
                    int Len = BitConverter.ToInt32(Data, Pos + 8);
                    Pos += 12;
                    int P = 0;
                    while (P < Len)
                    {
                        long Cur = Off + P;
                        long Page = Cur / 4096;
                        int PO = (int)(Cur % 4096);
                        int Take = Math.Min(4096 - PO, Len - P);
                        if (!S.Pages.TryGetValue(Page, out byte[] Buf))
                        {
                            Buf = new byte[4096];
                            S.Pages[Page] = Buf;
                        }
                        Buffer.BlockCopy(Data, Pos + P, Buf, PO, Take);
                        P += Take;
                    }
                    Pos += Len;
                }
                return S;
            }

            public static SparseStore LoadFixture(string Name)
            {
                string Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "hammer2", Name);
                Assert.True(System.IO.File.Exists(Path), "Missing fixture " + Path);
                using var Stream = System.IO.File.OpenRead(Path);
                using var Gzip = new GZipStream(Stream, CompressionMode.Decompress);
                using var Out = new MemoryStream();
                Gzip.CopyTo(Out);
                return FromSparse(Out.ToArray());
            }

            public SparseStore Clone()
            {
                var C = new SparseStore { LengthValue = LengthValue };
                foreach (var P in Pages)
                    C.Pages[P.Key] = (byte[])P.Value.Clone();
                return C;
            }

            public void SetLength(long NewLength) => LengthValue = NewLength;

            public void Flip(long AbsoluteOffset)
            {
                long Page = AbsoluteOffset / 4096;
                int PO = (int)(AbsoluteOffset % 4096);
                if (!Pages.TryGetValue(Page, out byte[] Buf))
                {
                    Buf = new byte[4096];
                    Pages[Page] = Buf;
                }
                Buf[PO] ^= 0xFF;
            }

            public void Read(long Offset, byte[] Buffer, int BufferOffset, int Count)
            {
                if ((Offset < 0) || (Count < 0) || (Offset + Count > LengthValue))
                    throw new ArgumentOutOfRangeException(nameof(Offset));
                Array.Clear(Buffer, BufferOffset, Count);
                long Cur = Offset;
                int P = 0;
                while (P < Count)
                {
                    long Page = Cur / 4096;
                    int PO = (int)(Cur % 4096);
                    int Take = Math.Min(4096 - PO, Count - P);
                    if (Pages.TryGetValue(Page, out byte[] Buf))
                        System.Buffer.BlockCopy(Buf, PO, Buffer, BufferOffset + P, Take);
                    Cur += Take;
                    P += Take;
                }
            }

            public void Write(long Offset, byte[] Buffer, int BufferOffset, int Count)
            {
                if (Offset < 0 || Count < 0)
                    throw new ArgumentOutOfRangeException(nameof(Offset));
                if (Offset + Count > LengthValue)
                    LengthValue = Offset + Count;
                long Cur = Offset;
                int P = 0;
                while (P < Count)
                {
                    long Page = Cur / 4096;
                    int PO = (int)(Cur % 4096);
                    int Take = Math.Min(4096 - PO, Count - P);
                    if (!Pages.TryGetValue(Page, out byte[] Buf))
                    {
                        Buf = new byte[4096];
                        Pages[Page] = Buf;
                    }
                    System.Buffer.BlockCopy(Buffer, BufferOffset + P, Buf, PO, Take);
                    Cur += Take;
                    P += Take;
                }
            }

            public byte[] ToSparse()
            {
                var Items = Pages.Where(P => P.Value.Any(B => B != 0))
                    .OrderBy(P => P.Key).ToList();
                using var Ms = new MemoryStream();
                Ms.Write(Encoding.ASCII.GetBytes("H2SP1\0\0\0"), 0, 8);
                WriteU64(Ms, (ulong)LengthValue);
                WriteU32(Ms, (uint)Items.Count);
                foreach (var I in Items)
                {
                    WriteU64(Ms, (ulong)(I.Key * 4096));
                    WriteU32(Ms, 4096);
                    Ms.Write(I.Value, 0, 4096);
                }
                return Ms.ToArray();
            }

            public void Dispose() { }
        }

        private static void WriteU32(Stream S, uint V)
        {
            byte[] B = BitConverter.GetBytes(V);
            S.Write(B, 0, 4);
        }

        private static void WriteU64(Stream S, ulong V)
        {
            byte[] B = BitConverter.GetBytes(V);
            S.Write(B, 0, 8);
        }

        private sealed class SparseCaptureStream : Stream
        {
            public readonly SparseStore Store = new SparseStore();
            private long Pos;

            public override bool CanRead => false;
            public override bool CanSeek => true;
            public override bool CanWrite => true;
            public override long Length => Store.LengthValue;
            public override long Position { get => Pos; set => Pos = value; }

            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin)
            {
                long New = origin == SeekOrigin.Begin ? offset :
                    (origin == SeekOrigin.Current ? Pos + offset : Length + offset);
                if (New < 0)
                    throw new IOException("negative seek");
                Pos = New;
                return Pos;
            }

            public override void SetLength(long value) => Store.SetLength(value);
            public override void Write(byte[] buffer, int offset, int count)
            {
                Store.Write(Pos, buffer, offset, count);
                Pos += count;
            }
        }

        private sealed class NonSeekableStream : Stream
        {
            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) { }
        }

        private static ImageData StoreData(SparseStore Store, string Name = "hammer2.img") =>
            new ImageData(Store, 0, Store.LengthValue, Name);

        private static byte[] Pattern(int Length, int Mul = 13, int Add = 7) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * Mul + Add) & 0xFF)).ToArray();

        private static DateTime Utc(int Y, int Mo, int D, int H, int Mi, int S) =>
            new DateTime(Y, Mo, D, H, Mi, S, DateTimeKind.Utc);

        private static FilesystemEntry Find(IFilesystemReader Reader, string Path)
        {
            string Norm = Path.Trim('/');
            int Slash = Norm.LastIndexOf('/');
            string Dir = Slash < 0 ? "/" : "/" + Norm.Substring(0, Slash);
            string Name = Slash < 0 ? Norm : Norm.Substring(Slash + 1);
            return Reader.ReadDir(Dir).Single(E => E.ShortName == Name);
        }

        private static LinuxFilesystem MakeWriterTree()
        {
            var Fs = new LinuxFilesystem();
            Fs.SetFilesystemOption("hammer2", "label", "NYATREE");
            Fs.Fs.Root.User = 100;
            Fs.Fs.Root.Group = 200;
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Created = FixedTime;
            Fs.Fs.Root.Modified = FixedTime.AddSeconds(10);

            Fs.Fs.Root.Items.Add(new FsFile("hello.txt", 10, 20, 0x1A4,
                Encoding.ASCII.GetBytes("hello hammer2\n"))
            {
                Created = FixedTime.AddSeconds(1), Modified = FixedTime.AddSeconds(2)
            });
            Fs.Fs.Root.Items.Add(new FsFile("caf\u00E9.txt", 0, 0, 0x1A4,
                Encoding.Latin1.GetBytes("caf\u00E9 data\n")));
            Fs.Fs.Root.Items.Add(new FsFile("direct512.bin", 0, 0, 0x1A4, Pattern(512, 7, 3)));
            Fs.Fs.Root.Items.Add(new FsFile("direct513.bin", 0, 0, 0x1A4, Pattern(513, 9, 5)));
            Fs.Fs.Root.Items.Add(new FsFile("big.bin", 500, 600, 0x1A0, Pattern(200000))
            {
                Created = FixedTime.AddMinutes(1), Modified = FixedTime.AddMinutes(2)
            });
            Fs.Fs.Root.Items.Add(new FsFile("huge.bin", 3, 4, 0x1A4, Pattern(300000, 17, 11)));
            Fs.Fs.Root.Items.Add(new FsFile("empty.bin", 0, 0, 0x1A4, Array.Empty<byte>()));
            string LongName = "long-" + new string('z', 180) + ".txt";
            Fs.Fs.Root.Items.Add(new FsFile(LongName, 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("long mixed name\n")));
            Fs.Fs.Root.Items.Add(new FsLink("link.txt", 10, 20, 0x1FF, "sub/nested.txt")
            {
                Created = FixedTime.AddSeconds(3), Modified = FixedTime.AddSeconds(4)
            });
            Fs.Fs.Root.Items.Add(new FsLink("longlink.txt", 10, 20, 0x1FF,
                "dir/" + new string('a', 600)));

            Fs.Fs.Root.Items.Add(new FsFile("Hard1.txt", 3, 4, 0x1A4,
                Encoding.ASCII.GetBytes("three hardlinks\n")) { HardlinkId = 77 });
            Fs.Fs.Root.Items.Add(new FsFile("Hard2.txt", 3, 4, 0x1A4,
                Encoding.ASCII.GetBytes("ignored\n")) { HardlinkId = 77 });

            var Sub = new FsDir("sub", 7, 8, 0x1ED)
            {
                Created = FixedTime.AddSeconds(20), Modified = FixedTime.AddSeconds(21)
            };
            Sub.Items.Add(new FsFile("sub/nested.txt", 7, 8, 0x1A4,
                Encoding.ASCII.GetBytes("nested file\n")));
            Sub.Items.Add(new FsFile("sub/hard3.txt", 3, 4, 0x1A4,
                Array.Empty<byte>()) { HardlinkId = 77 });
            var Deep = new FsDir("sub/deep", 9, 10, 0x1E8);
            Deep.Items.Add(new FsFile("sub/deep/deep.bin", 9, 10, 0x1A0,
                new byte[] { 1, 2, 3, 4, 5 }));
            Sub.Items.Add(Deep);
            Fs.Fs.Root.Items.Add(Sub);
            Fs.Fs.Root.Items.Add(new FsDir("emptydir", 0, 0, 0x1ED));

            var Many = new FsDir("many", 0, 0, 0x1ED);
            for (int I = 0; I < 40; I++)
            {
                Many.Items.Add(new FsFile("many/entry-" + I.ToString("D2") + "-" +
                    new string('m', 24), 0, 0, 0x1A4, new byte[] { (byte)I, (byte)(I ^ 0x5A) }));
            }
            Fs.Fs.Root.Items.Add(Many);

            Fs.Fs.Root.Items.Add(new FsChar("tty0", 1, 2, 0x1B6) { Major = 4, Minor = 64 });
            Fs.Fs.Root.Items.Add(new FsBlock("sda", 1, 2, 0x1B0) { Major = 8, Minor = 1 });
            Fs.Fs.Root.Items.Add(new FsFifo("pipe", 1, 2, 0x1B6));
            Fs.Fs.Root.Items.Add(new FsSocket("sock", 1, 2, 0x1B6));

            FsDir Chain = Fs.Fs.Root;
            for (int I = 1; I <= 10; I++)
            {
                var D = new FsDir("level" + I.ToString("D2"), 0, 0, 0x1ED);
                Chain.Items.Add(D);
                Chain = D;
            }
            Chain.Items.Add(new FsFile("leaf.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("deep leaf\n")));
            return Fs;
        }

        [Fact]
        public void Reader_ReadsRealMakefsUncompressedFixture()
        {
            var Store = SparseStore.LoadFixture("hammer2-makefs.sparse.gz");
            Assert.Equal(Vol8G, Store.LengthValue);
            Assert.True(Hammer2Reader.IsHammer2(StoreData(Store)));

            var Plugin = new Hammer2FilesystemPlugin();
            Assert.Equal("hammer2", Plugin.Format);
            Assert.Contains("hammer2", Plugin.Aliases);
            Assert.Contains("dfly-hammer2", Plugin.Aliases);
            Assert.True(Plugin.SupportRead);
            Assert.True(Plugin.SupportWrite);
            Assert.True(Plugin.DetectFilesystem(StoreData(Store)));
            Assert.False(Plugin.DetectFilesystem(new ImageData(new byte[4096])));

            var Reader = new Hammer2Reader(StoreData(Store));
            Assert.True(Reader.IsComplete);
            Assert.Equal("TREE", Reader.VolumeName);
            Assert.Equal(Vol8G, Reader.VolumeBytes);
            Assert.Equal(2u, Reader.StructureVersion);
            Assert.Equal(17UL, Reader.MirrorTid);
            Assert.Equal(2, Reader.PfsCount);
            Assert.Contains("LOCAL", Reader.PfsLabelList);
            Assert.Contains("TREE", Reader.PfsLabelList);
            Assert.True(Reader.TryGetRootFsItem(out uint U, out uint G, out uint M));
            Assert.Equal(0u, U);
            Assert.Equal(0u, G);
            Assert.Equal(0x1EDu, M);
            Assert.Equal("hammer2:1", Reader.GetDirectoryIdentity("/"));

            var Root = Reader.ReadDir("/");
            Assert.Equal(12, Root.Length);
            Assert.DoesNotContain(Root, E => E.ShortName.StartsWith("INDEXF", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(FilesystemItemType.Directory, Find(Reader, "sub").NodeType);
            Assert.Equal(FilesystemItemType.Directory, Find(Reader, "emptydir").NodeType);
            Assert.Equal(FilesystemItemType.SymLink, Find(Reader, "link").NodeType);

            Assert.Equal("hello hammer2\n", Encoding.ASCII.GetString(Reader.Read("a.txt")));
            Assert.Equal("hello hammer2\n", Encoding.ASCII.GetString(Reader.Read("hard.txt")));
            Assert.Equal(Pattern(70000, 13, 7), Reader.Read("big70k.bin"));
            Assert.Equal(Pattern(200000, 17, 3), Reader.Read("big200k.bin"));
            Assert.Equal(Pattern(1000, 29, 11), Reader.Read("rand1k.bin"));
            Assert.Empty(Reader.Read("empty.dat"));
            Assert.Equal("embedded-small", Encoding.ASCII.GetString(Reader.Read("small.bin")));
            string LongName = "long-" + new string('x', 180) + ".txt";
            Assert.Equal("long name\n", Encoding.ASCII.GetString(Reader.Read(LongName)));
            Assert.Equal("nested value\n", Encoding.ASCII.GetString(Reader.Read("sub/nested.txt")));
            Assert.Equal(new byte[] { 0, 1, 2, (byte)'d', (byte)'e', (byte)'e', (byte)'p', 255 },
                Reader.Read("sub/deep/deep.bin"));
            Assert.Null(Reader.Read("emptydir"));
            Assert.Equal(12, Reader.ReadDir("many").Length);
            Assert.Equal("entry 7\n", Encoding.ASCII.GetString(Reader.Read("many/file-07.txt")));

            var A = Find(Reader, "a.txt");
            var Hard = Find(Reader, "hard.txt");
            Assert.Equal(A.InodeId, Hard.InodeId);
            Assert.Equal(2u, A.LinkCount);
            Assert.Equal(2u, Hard.LinkCount);
            Assert.Equal(0x1A4u, A.Mode);

            var Big = Find(Reader, "big70k.bin");
            Assert.Equal(0x1A0u, Big.Mode);
            Assert.Equal(70000u, Big.Size);
            Assert.NotEqual(DateTime.MinValue, Big.Modified);

            Assert.Equal("a.txt", Reader.ReadLink("link"));
            Assert.Null(Reader.ReadLink("a.txt"));
            Assert.Null(Reader.ReadDevice("a.txt"));
            Assert.Null(Reader.Read("/sub"));
            Assert.Null(Reader.Read("/missing"));
            Assert.Null(Reader.ReadLink("/missing"));
            Assert.Empty(Reader.ReadDir("/missing"));
            Assert.Null(Reader.GetDirectoryIdentity("/sub/deep/deep.bin"));
            Assert.Equal("hammer2:" + Find(Reader, "sub/deep").InodeId.Value,
                Reader.GetDirectoryIdentity("/sub/deep"));

            var Imported = new LinuxFilesystem();
            Plugin.GetFilesystemReader(StoreData(Store)).ReadToFs(Imported);
            Assert.True(Imported.ReadComplete);
            Assert.Equal(Pattern(200000, 17, 3),
                ((FsFile)Imported.Fs.GetElement("/big200k.bin")).Content);
            Assert.Equal("a.txt", ((FsLink)Imported.Fs.GetElement("/link")).Target);
            var HH1 = Imported.Fs.GetElement("/a.txt");
            var HH2 = Imported.Fs.GetElement("/hard.txt");
            Assert.NotNull(HH1.HardlinkId);
            Assert.Equal(HH1.HardlinkId, HH2.HardlinkId);
        }

        [Theory]
        [InlineData("hammer2-makefs-lz4.sparse.gz")]
        [InlineData("hammer2-makefs-zlib.sparse.gz")]
        public void Reader_ReadsMakefsCompressedFixtures(string Fixture)
        {
            var Store = SparseStore.LoadFixture(Fixture);
            var Reader = new Hammer2Reader(StoreData(Store));
            Assert.True(Reader.IsComplete);
            Assert.Equal("TREE", Reader.VolumeName);
            Assert.Equal("hello hammer2\n", Encoding.ASCII.GetString(Reader.Read("a.txt")));
            Assert.Equal(Pattern(70000, 13, 7), Reader.Read("big70k.bin"));
            Assert.Equal(Pattern(200000, 17, 3), Reader.Read("big200k.bin"));
            Assert.Equal(Pattern(1000, 29, 11), Reader.Read("rand1k.bin"));
            Assert.Equal("nested value\n", Encoding.ASCII.GetString(Reader.Read("sub/nested.txt")));
            string LongName = "long-" + new string('x', 180) + ".txt";
            Assert.Equal("long name\n", Encoding.ASCII.GetString(Reader.Read(LongName)));
            Assert.Equal("a.txt", Reader.ReadLink("link"));
            Assert.Equal(12, Reader.ReadDir("/").Length);
            Assert.Equal(12, Reader.ReadDir("many").Length);
        }

        [Fact]
        public void Reader_ReadsIndependentPythonFixture()
        {
            var Store = SparseStore.LoadFixture("hammer2-independent.sparse.gz");
            var Reader = new Hammer2Reader(StoreData(Store));
            Assert.True(Reader.IsComplete);
            Assert.Equal("DATA", Reader.VolumeName);
            Assert.Equal(1, Reader.PfsCount);
            Assert.Equal(16UL, Reader.MirrorTid);
            Assert.Equal(11, Reader.ReadDir("/").Length);
            Assert.Equal("hello hammer2\n", Encoding.ASCII.GetString(Reader.Read("hello.txt")));
            Assert.Equal("hello hammer2\n", Encoding.ASCII.GetString(Reader.Read("hard.txt")));
            var A = Find(Reader, "hello.txt");
            var B = Find(Reader, "hard.txt");
            Assert.Equal(A.InodeId, B.InodeId);
            Assert.Equal(2u, A.LinkCount);
            Assert.Equal(100u, A.User);
            Assert.Equal(200u, A.Group);
            Assert.Equal("caf\u00E9 latin1\n", Encoding.UTF8.GetString(Reader.Read("caf\u00E9.txt")));
            Assert.Equal(Pattern(70000, 13, 7), Reader.Read("big.bin"));
            Assert.Equal(0x1A0u, Find(Reader, "big.bin").Mode);
            Assert.Empty(Reader.Read("empty.bin"));
            string LongName = "long-" + new string('x', 170) + ".txt";
            Assert.Equal("long name\n", Encoding.ASCII.GetString(Reader.Read(LongName)));
            Assert.Equal("sub/nested.txt", Reader.ReadLink("link"));
            Assert.Equal("nested value\n", Encoding.ASCII.GetString(Reader.Read("sub/nested.txt")));
            Assert.Equal(new byte[] { 0, 1, 2, (byte)'d', (byte)'e', (byte)'e', (byte)'p', 255 },
                Reader.Read("sub/deep/deep.bin"));
            Assert.Equal(40, Reader.ReadDir("many").Length);
            Assert.Equal("entry 39\n", Encoding.ASCII.GetString(Reader.Read("many/entry-39.txt")));
            Assert.Empty(Reader.ReadDir("emptydir"));
        }

        [Fact]
        public void Writer_RoundTripsFullTreeThroughSparseStream()
        {
            var Fs = MakeWriterTree();
            var Writer = new Hammer2Writer();
            Assert.True(Writer.CheckFilesystem(Fs));
            Assert.True(Writer.SupportsStreaming);
            Assert.Throws<InvalidOperationException>(() => Writer.WriteFs(Fs));

            var Stream = new SparseCaptureStream();
            Assert.True(Writer.WriteFsTo(Stream, Fs));
            Assert.Equal(Vol8G, Stream.Length);

            byte[] Sparse = Stream.Store.ToSparse();
            var Store = SparseStore.FromSparse(Sparse);
            Assert.Equal(Vol8G, Store.LengthValue);
            Assert.True(Hammer2Reader.IsHammer2(StoreData(Store)));

            // All four volume header copies carry the magic.
            for (int I = 0; I < 4; I++)
            {
                byte[] M = new byte[8];
                Store.Read(I * 2L * 1024 * 1024 * 1024, M, 0, 8);
                Assert.Equal(0x48414D3205172011UL, BitConverter.ToUInt64(M, 0));
            }

            var R = new Hammer2Reader(StoreData(Store));
            Assert.True(R.IsComplete);
            Assert.Equal("NYATREE", R.VolumeName);
            Assert.Equal(Vol8G, R.VolumeBytes);
            Assert.Equal(1, R.PfsCount);
            Assert.Equal("NYATREE", R.PfsLabelList[0]);
            Assert.Equal(2u, R.StructureVersion);
            Assert.Equal(16UL, R.MirrorTid);
            Assert.True(R.TryGetRootFsItem(out uint RU, out uint RG, out uint RM));
            Assert.Equal(100u, RU);
            Assert.Equal(200u, RG);
            Assert.Equal(0x1EDu, RM);
            Assert.Equal("hammer2:1", R.GetDirectoryIdentity("/"));

            // 10 files + 2 symlinks + sub + emptydir + many + level01 + 4 specials
            Assert.Equal(20, R.ReadDir("/").Length);
            var Hello = Find(R, "hello.txt");
            Assert.Equal(10u, Hello.User);
            Assert.Equal(20u, Hello.Group);
            Assert.Equal(0x1A4u, Hello.Mode);
            Assert.Equal(FixedTime.AddSeconds(1), Hello.Created);
            Assert.Equal(FixedTime.AddSeconds(2), Hello.Modified);
            Assert.Equal("hello hammer2\n", Encoding.ASCII.GetString(R.Read("hello.txt")));
            Assert.Equal("caf\u00E9 data\n", Encoding.Latin1.GetString(R.Read("caf\u00E9.txt")));
            Assert.Equal(Pattern(512, 7, 3), R.Read("direct512.bin"));
            Assert.Equal(Pattern(513, 9, 5), R.Read("direct513.bin"));
            Assert.Equal(Pattern(200000), R.Read("big.bin"));
            Assert.Equal(Pattern(300000, 17, 11), R.Read("huge.bin"));
            Assert.Empty(R.Read("empty.bin"));
            string LongName = "long-" + new string('z', 180) + ".txt";
            Assert.Equal("long mixed name\n", Encoding.ASCII.GetString(R.Read(LongName)));

            var Big = Find(R, "big.bin");
            Assert.Equal(500u, Big.User);
            Assert.Equal(600u, Big.Group);
            Assert.Equal(0x1A0u, Big.Mode);
            Assert.Equal(FixedTime.AddMinutes(1), Big.Created);
            Assert.Equal(FixedTime.AddMinutes(2), Big.Modified);

            var Link = Find(R, "link.txt");
            Assert.Equal(FilesystemItemType.SymLink, Link.NodeType);
            Assert.Equal("sub/nested.txt", R.ReadLink("link.txt"));
            Assert.Equal(FixedTime.AddSeconds(3), Link.Created);
            Assert.Equal(FixedTime.AddSeconds(4), Link.Modified);
            Assert.Equal("dir/" + new string('a', 600), R.ReadLink("longlink.txt"));
            Assert.Null(R.ReadLink("hello.txt"));

            var H1 = Find(R, "Hard1.txt");
            var H2 = Find(R, "Hard2.txt");
            var H3 = Find(R, "sub/hard3.txt");
            Assert.Equal(H1.InodeId, H2.InodeId);
            Assert.Equal(H1.InodeId, H3.InodeId);
            Assert.Equal(3u, H1.LinkCount);
            Assert.Equal(3u, H2.LinkCount);
            Assert.Equal(3u, H3.LinkCount);
            Assert.Equal("three hardlinks\n", Encoding.ASCII.GetString(R.Read("Hard1.txt")));
            Assert.Equal("three hardlinks\n", Encoding.ASCII.GetString(R.Read("Hard2.txt")));
            Assert.Equal("three hardlinks\n", Encoding.ASCII.GetString(R.Read("sub/hard3.txt")));

            Assert.Equal("nested file\n", Encoding.ASCII.GetString(R.Read("sub/nested.txt")));
            Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, R.Read("sub/deep/deep.bin"));
            Assert.Empty(R.ReadDir("emptydir"));
            Assert.Equal(40, R.ReadDir("many").Length);
            for (int I = 0; I < 40; I++)
            {
                string Name = "many/entry-" + I.ToString("D2") + "-" + new string('m', 24);
                Assert.Equal(new byte[] { (byte)I, (byte)(I ^ 0x5A) }, R.Read(Name));
            }
            string Leaf = string.Join("/", Enumerable.Range(1, 10).Select(I => "level" + I.ToString("D2"))) + "/leaf.txt";
            Assert.Equal("deep leaf\n", Encoding.ASCII.GetString(R.Read(Leaf)));

            var Char = Find(R, "tty0");
            Assert.Equal(FilesystemItemType.Character, Char.NodeType);
            Assert.Equal(4u, R.ReadDevice("tty0").Major);
            Assert.Equal(64u, R.ReadDevice("tty0").Minor);
            var Block = Find(R, "sda");
            Assert.Equal(FilesystemItemType.Block, Block.NodeType);
            Assert.Equal(8u, R.ReadDevice("sda").Major);
            Assert.Equal(1u, R.ReadDevice("sda").Minor);
            Assert.Equal(FilesystemItemType.Fifo, Find(R, "pipe").NodeType);
            Assert.Equal(FilesystemItemType.Socket, Find(R, "sock").NodeType);
            Assert.Null(R.ReadDevice("hello.txt"));
            Assert.Equal("hammer2:" + Find(R, "sub").InodeId.Value,
                R.GetDirectoryIdentity("/sub"));
            Assert.Null(R.GetDirectoryIdentity("/hello.txt"));

            // Hardlinks and content survive import into the universal model.
            var Imported = new LinuxFilesystem();
            new Hammer2FilesystemPlugin().GetFilesystemReader(StoreData(Store)).ReadToFs(Imported);
            Assert.True(Imported.ReadComplete);
            Assert.Equal(Pattern(300000, 17, 11),
                ((FsFile)Imported.Fs.GetElement("/huge.bin")).Content);
            Assert.Equal("dir/" + new string('a', 600),
                ((FsLink)Imported.Fs.GetElement("/longlink.txt")).Target);
            var I1 = Imported.Fs.GetElement("/Hard1.txt");
            var I2 = Imported.Fs.GetElement("/Hard2.txt");
            var I3 = Imported.Fs.GetElement("/sub/hard3.txt");
            Assert.NotNull(I1.HardlinkId);
            Assert.Equal(I1.HardlinkId, I2.HardlinkId);
            Assert.Equal(I1.HardlinkId, I3.HardlinkId);
            Assert.Equal(1u, Imported.Fs.GetElement("/tty0").User);
        }

        [Fact]
        public void Writer_UsesCustomVolumeSizeAndLabel()
        {
            long Size16G = 16L * 1024 * 1024 * 1024;
            var Fs = new LinuxFilesystem();
            Fs.SetFilesystemOption("hammer2", "label", "BIGVOL");
            Fs.SetFilesystemOption("hammer2", "size", Size16G.ToString());
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Items.Add(new FsFile("A.TXT", 1, 2, 0x1A4,
                Encoding.ASCII.GetBytes("sixteen")));
            var W = new Hammer2Writer();
            Assert.True(W.CheckFilesystem(Fs));
            var S = new SparseCaptureStream();
            Assert.True(W.WriteFsTo(S, Fs));
            Assert.Equal(Size16G, S.Length);
            var Store = SparseStore.FromSparse(S.Store.ToSparse());
            Assert.Equal(Size16G, Store.LengthValue);
            var R = new Hammer2Reader(StoreData(Store));
            Assert.True(R.IsComplete);
            Assert.Equal("BIGVOL", R.VolumeName);
            Assert.Equal(Size16G, R.VolumeBytes);
            Assert.Equal("sixteen", Encoding.ASCII.GetString(R.Read("A.TXT")));
            Assert.Single(R.ReadDir("/"));
        }

        [Fact]
        public void Writer_RejectsInvalidInputAndOptions()
        {
            var Plugin = new Hammer2FilesystemPlugin();
            Func<LinuxFilesystem, bool> Check = F => Plugin.CheckFilesystem(F);
            LinuxFilesystem Make() { var F = new LinuxFilesystem(); F.Fs.Root.Mode = 0x1ED; return F; }

            Assert.False(Check(null));

            var Xattr = Make();
            Xattr.Fs.Root.Xattrs["user.test"] = new byte[] { 1 };
            Assert.False(Check(Xattr));
            var XattrFile = Make();
            var XF = new FsFile("x.txt", 0, 0, 0x1A4, Array.Empty<byte>());
            XF.Xattrs["user.test"] = new byte[] { 1 };
            XattrFile.Fs.Root.Items.Add(XF);
            Assert.False(Check(XattrFile));

            foreach (string Bad in new[] { "bad\0name" })
            {
                var F = Make();
                F.Fs.Root.Items.Add(new FsFile(Bad, 0, 0, 0x1A4, Array.Empty<byte>()));
                Assert.False(Check(F));
            }
            var TooLong = Make();
            TooLong.Fs.Root.Items.Add(new FsFile(new string('a', 256), 0, 0, 0x1A4, Array.Empty<byte>()));
            Assert.False(Check(TooLong));
            var TooLongUtf8 = Make();
            TooLongUtf8.Fs.Root.Items.Add(new FsFile(new string('\u0416', 128), 0, 0, 0x1A4, Array.Empty<byte>()));
            Assert.False(Check(TooLongUtf8));
            var Dup = Make();
            Dup.Fs.Root.Items.Add(new FsFile("dup.txt", 0, 0, 0x1A4, Array.Empty<byte>()));
            Dup.Fs.Root.Items.Add(new FsFile("dup.txt", 0, 0, 0x1A4, Array.Empty<byte>()));
            Assert.False(Check(Dup));
            var Dot = Make();
            Dot.Fs.Root.Items.Add(new FsFile("..", 0, 0, 0x1A4, Array.Empty<byte>()));
            Assert.False(Check(Dot));

            var EmptyLink = Make();
            EmptyLink.Fs.Root.Items.Add(new FsLink("link", 0, 0, 0x1FF, ""));
            Assert.False(Check(EmptyLink));
            var NulLink = Make();
            NulLink.Fs.Root.Items.Add(new FsLink("link", 0, 0, 0x1FF, "bad\0target"));
            Assert.False(Check(NulLink));
            var BigLink = Make();
            BigLink.Fs.Root.Items.Add(new FsLink("link", 0, 0, 0x1FF, new string('x', 65536)));
            Assert.False(Check(BigLink));

            var HardDir = Make();
            HardDir.Fs.Root.Items.Add(new FsDir("dh", 0, 0, 0x1ED) { HardlinkId = 5 });
            Assert.False(Check(HardDir));
            var HardType = Make();
            HardType.Fs.Root.Items.Add(new FsFile("h1", 0, 0, 0x1A4, Array.Empty<byte>()) { HardlinkId = 6 });
            HardType.Fs.Root.Items.Add(new FsLink("h2", 0, 0, 0x1FF, "x") { HardlinkId = 6 });
            Assert.False(Check(HardType));

            var Small = Make();
            Small.FsSize = 1024 * 1024;
            Assert.False(Check(Small));
            var Unaligned = Make();
            Unaligned.FsSize = Vol8G + 4096;
            Assert.False(Check(Unaligned));
            var BadSizeOpt = Make();
            BadSizeOpt.SetFilesystemOption("hammer2", "size", "4096");
            Assert.False(Check(BadSizeOpt));
            var BadLabel = Make();
            BadLabel.SetFilesystemOption("hammer2", "label", "bad/label");
            Assert.False(Check(BadLabel));
            var LongLabel = Make();
            LongLabel.SetFilesystemOption("hammer2", "label", new string('L', 256));
            Assert.False(Check(LongLabel));
            var EmptyLabel = Make();
            EmptyLabel.SetFilesystemOption("hammer2", "label", "");
            Assert.False(Check(EmptyLabel));

            var Deep = Make();
            FsDir Cur = Deep.Fs.Root;
            for (int I = 0; I < 70; I++)
            {
                var D = new FsDir("d" + I, 0, 0, 0x1ED);
                Cur.Items.Add(D);
                Cur = D;
            }
            Assert.False(Check(Deep));

            // The writer requires a seekable output stream.
            var Valid = Make();
            Valid.Fs.Root.Items.Add(new FsFile("a.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("x")));
            var W = new Hammer2Writer();
            Assert.True(W.CheckFilesystem(Valid));
            Assert.False(W.WriteFsTo(new NonSeekableStream(), Valid));
        }

        [Fact]
        public void Reader_HandlesBackupHeaderAndDamagedImages()
        {
            var Good = SparseStore.LoadFixture("hammer2-makefs.sparse.gz");
            Assert.Throws<InvalidOperationException>(() => new Hammer2Reader(new byte[4096]));
            Assert.False(Hammer2Reader.IsHammer2(new ImageData(new byte[4096])));

            // Corrupt zone 0; the higher-tid copy in zone 1 (2 GiB) remains usable.
            var Backup = Good.Clone();
            Backup.Flip(510);
            Assert.True(Hammer2Reader.IsHammer2(StoreData(Backup)));
            var RB = new Hammer2Reader(StoreData(Backup));
            Assert.True(RB.IsComplete);
            Assert.Equal("TREE", RB.VolumeName);
            Assert.Equal("nested value\n", Encoding.ASCII.GetString(RB.Read("sub/nested.txt")));

            // Corrupt all four volume headers: detection still sees the magic, open fails.
            var NoHeaders = Good.Clone();
            for (int I = 0; I < 4; I++)
                NoHeaders.Flip(I * 2L * 1024 * 1024 * 1024 + 510);
            Assert.True(Hammer2Reader.IsHammer2(StoreData(NoHeaders)));
            Assert.Throws<InvalidOperationException>(() => new Hammer2Reader(StoreData(NoHeaders)));

            // Bad super-root inode checksum is fatal.
            var BadSuper = Good.Clone();
            BadSuper.Flip(0x14807000 + 0x150);
            Assert.Throws<InvalidOperationException>(() => new Hammer2Reader(StoreData(BadSuper)));

            // Bad file data block: read still returns data, but IsComplete becomes false.
            var BadData = Good.Clone();
            BadData.Flip(0x14C20000 + 17);
            var RD = new Hammer2Reader(StoreData(BadData));
            Assert.True(RD.IsComplete);
            byte[] Corrupt = RD.Read("big70k.bin");
            Assert.NotNull(Corrupt);
            Assert.Equal(70000, Corrupt.Length);
            Assert.False(RD.IsComplete);
            Assert.NotEqual(Pattern(70000, 13, 7), Corrupt);

            // Bad long-name block: the long entry is skipped and completeness drops.
            var BadLong = Good.Clone();
            BadLong.Flip(0x15400000 + 10);
            var RL = new Hammer2Reader(StoreData(BadLong));
            string LongName = "long-" + new string('x', 180) + ".txt";
            Assert.False(RL.IsComplete);
            Assert.DoesNotContain(RL.ReadDir("/"), E => E.ShortName == LongName);
            Assert.Null(RL.Read(LongName));
            Assert.Equal("hello hammer2\n", Encoding.ASCII.GetString(RL.Read("a.txt")));

            // Bad indirect block for the root directory: incomplete, partial tree still loads.
            var BadIndirect = Good.Clone();
            BadIndirect.Flip(0x15000000 + 8);
            var RI = new Hammer2Reader(StoreData(BadIndirect));
            Assert.False(RI.IsComplete);
            Assert.True(RI.ReadDir("/").Length < 12);
            Assert.Equal("hello hammer2\n", Encoding.ASCII.GetString(RI.Read("a.txt")));
        }

        [Fact]
        public void Pipeline_InspectsAndLoadsHammer2StoreImage()
        {
            var Store = SparseStore.LoadFixture("hammer2-makefs.sparse.gz");
            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new Hammer2FilesystemPlugin());
            var Data = StoreData(Store, "hammer2.img");
            var Root = new ImageInspector(Proc.Plugins).Inspect("hammer2.img", Data, "hammer2.img");
            Assert.Equal("hammer2", Root.Format);
            var Blob = new BaseImageBlob();
            Assert.True(new ImagePipeline(Proc.Plugins, Blob).Load(Data, "hammer2.img"));
            var Fs = Blob.GetFilesystem();
            Assert.NotNull(Fs);
            Assert.Equal("hammer2", Fs.FilesystemFormat);
            Assert.Equal("hello hammer2\n",
                Encoding.ASCII.GetString(((FsFile)Fs.GetElement("/a.txt")).Content));
            Assert.Equal("a.txt", ((FsLink)Fs.GetElement("/link")).Target);
        }
    }
}
