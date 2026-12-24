using NyaFs.Filesystem.Ext2;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Xfs;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Xunit;
using FFile = NyaFs.Filesystem.Universal.Items.File;

namespace NyaFsTests
{
    public class SparseFilesTests
    {
        private const int ExtBlock = 1024;
        private const int XfsBlock = 4096;

        private static byte[] SparseContent(int BlockSize, int Size, int[] DataBlocks, byte Fill = 0x5A)
        {
            var Content = new byte[Size];
            foreach (int B in DataBlocks)
            {
                int Start = B * BlockSize;
                int End = Math.Min(Start + BlockSize, Size);
                for (int I = Start; I < End; I++)
                    Content[I] = (byte)((Fill + B * 17 + I) & 0xFF);
            }
            return Content;
        }

        private static void AddRange(FFile File, long Offset, long Length, FileRangeKind Kind) =>
            File.FileRanges.Add(new FileRange(Offset, Length, Kind));

        private static byte[] ReadFixture(string Dir, string Name)
        {
            string Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", Dir, Name);
            if (!File.Exists(Path))
                return null;
            using var Stream = File.OpenRead(Path);
            using var Gzip = new GZipStream(Stream, CompressionMode.Decompress);
            using var Out = new MemoryStream();
            Gzip.CopyTo(Out);
            return Out.ToArray();
        }

        [Fact]
        public void Xfs_Reader_ReportsSparseRangesFromRealFixture()
        {
            var Data = ReadFixture("", "xfs_v5_sample.img.gz");
            if (Data == null)
                return;

            var Reader = new XfsReader(Data);
            var Sparse = Reader.ReadDir("/").Single(E => E.ShortName == "sparse.bin");
            Assert.NotEmpty(Sparse.FileRanges);
            Assert.All(Sparse.FileRanges, R => Assert.Equal(FileRangeKind.Hole, R.Kind));
            Assert.Equal(5242880, Sparse.FileRanges.Sum(R => R.Length));

            var Frag = Reader.ReadDir("/").Single(E => E.ShortName == "frag.bin");
            Assert.Contains(Frag.FileRanges, R => R.Kind == FileRangeKind.Hole &&
                R.Offset == 4096 && R.Length == 4096);
        }

        [Fact]
        public void Ext4_SparseRanges_RoundTripAndPolicy()
        {
            const int Size = 6 * ExtBlock + 100;
            var Content = SparseContent(ExtBlock, Size, new[] { 0, 2, 5 });
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Mode = 0x1ED;
            var File = new FFile("sparse.bin", 0, 0, 0x1A4, Content);
            AddRange(File, ExtBlock, ExtBlock, FileRangeKind.Hole);
            AddRange(File, 3 * ExtBlock, ExtBlock, FileRangeKind.Unwritten);
            AddRange(File, 4 * ExtBlock, ExtBlock, FileRangeKind.Hole);
            Fs.Fs.Root.Items.Add(File);

            var Plugin = new Ext4FilesystemPlugin();

            // auto: preserve Hole and Unwritten ranges through the model.
            Fs.SetFilesystemOption("ext4", "sparse-files", "auto");
            var Writer = Plugin.GetFilesystemWriter(Fs);
            Writer.WriteFs(Fs);
            var Image = Writer.RawStream;
            var Reader = new Ext4FsReader(Image);
            Assert.Equal(Content, Reader.Read("/sparse.bin"));
            var Ranges = Reader.ReadDir("/").Single(E => E.ShortName == "sparse.bin").FileRanges;
            Assert.Equal(new[]
            {
                new FileRange(ExtBlock, ExtBlock, FileRangeKind.Hole),
                new FileRange(3 * ExtBlock, ExtBlock, FileRangeKind.Unwritten),
                new FileRange(4 * ExtBlock, ExtBlock, FileRangeKind.Hole)
            }, Ranges);

            // Plugin reader -> universal model -> writer keeps ranges.
            var Imported = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Image).ReadToFs(Imported);
            var ImportedFile = (FFile)Imported.Fs.Root.Items.Single(I => I.ShortFilename == "sparse.bin");
            Assert.Equal(Ranges, ImportedFile.FileRanges);
            Imported.SetFilesystemOption("ext4", "sparse-files", "auto");
            var Rewritten = Plugin.GetFilesystemWriter(Imported);
            Rewritten.WriteFs(Imported);
            Assert.Equal(Ranges, new Ext4FsReader(Rewritten.RawStream).ReadDir("/")
                .Single(E => E.ShortName == "sparse.bin").FileRanges);

            // false: remove sparse metadata and write dense blocks.
            Fs.SetFilesystemOption("ext4", "sparse-files", "false");
            var DenseWriter = Plugin.GetFilesystemWriter(Fs);
            DenseWriter.WriteFs(Fs);
            var DenseReader = new Ext4FsReader(DenseWriter.RawStream);
            Assert.Equal(Content, DenseReader.Read("/sparse.bin"));
            Assert.Empty(DenseReader.ReadDir("/").Single(E => E.ShortName == "sparse.bin").FileRanges);

            // true on a dense file with zero blocks: generate holes.
            var Dense = new LinuxFilesystem();
            Dense.Fs.Root.Mode = 0x1ED;
            Dense.Fs.Root.Items.Add(new FFile("zeros.bin", 0, 0, 0x1A4, SparseContent(ExtBlock, Size, new[] { 0, 2, 5 })));
            Dense.SetFilesystemOption("ext4", "sparse-files", "true");
            var GenWriter = Plugin.GetFilesystemWriter(Dense);
            GenWriter.WriteFs(Dense);
            var GenEntry = new Ext4FsReader(GenWriter.RawStream).ReadDir("/")
                .Single(E => E.ShortName == "zeros.bin");
            Assert.NotEmpty(GenEntry.FileRanges);
            Assert.All(GenEntry.FileRanges, R => Assert.Equal(FileRangeKind.Hole, R.Kind));
            Assert.Equal(Size - 3 * ExtBlock, GenEntry.FileRanges.Sum(R => R.Length));

            // auto on the same dense input keeps dense output.
            Dense.SetFilesystemOption("ext4", "sparse-files", "auto");
            var AutoWriter = Plugin.GetFilesystemWriter(Dense);
            AutoWriter.WriteFs(Dense);
            Assert.Empty(new Ext4FsReader(AutoWriter.RawStream).ReadDir("/")
                .Single(E => E.ShortName == "zeros.bin").FileRanges);

            // an all-zero file generated as sparse has one full-file Hole range.
            var AllZero = new LinuxFilesystem();
            AllZero.Fs.Root.Mode = 0x1ED;
            AllZero.Fs.Root.Items.Add(new FFile("emptyblk.bin", 0, 0, 0x1A4, new byte[3 * ExtBlock + 7]));
            AllZero.SetFilesystemOption("ext4", "sparse-files", "true");
            var ZeroWriter = Plugin.GetFilesystemWriter(AllZero);
            ZeroWriter.WriteFs(AllZero);
            var ZeroReader = new Ext4FsReader(ZeroWriter.RawStream);
            Assert.Equal(new byte[3 * ExtBlock + 7], ZeroReader.Read("/emptyblk.bin"));
            Assert.Equal(new[]
            {
                new FileRange(0, 3 * ExtBlock + 7, FileRangeKind.Hole)
            }, ZeroReader.ReadDir("/").Single(E => E.ShortName == "emptyblk.bin").FileRanges);
        }

        [Theory]
        [InlineData(2)]
        [InlineData(3)]
        public void Ext2Ext3_ClassicBlockMap_RoundTripsHoles(int Version)
        {
            const int Size = 20 * ExtBlock + 37;
            var Content = SparseContent(ExtBlock, Size, new[] { 0, 12, 14 });
            Ext2FsBuilder Builder = Version == 2
                ? new Ext2FsBuilder(8 * 1024 * 1024)
                : new Ext3FsBuilder(8 * 1024 * 1024);
            Builder.Directory("/", 0, 0, 0x1ED);
            Builder.SetFileRanges("/holes.bin", new[]
            {
                new FileRange(ExtBlock, ExtBlock, FileRangeKind.Hole),
                new FileRange(2 * ExtBlock, 10 * ExtBlock, FileRangeKind.Hole),
                new FileRange(13 * ExtBlock, ExtBlock, FileRangeKind.Hole),
                new FileRange(15 * ExtBlock, 5 * ExtBlock, FileRangeKind.Hole),
                new FileRange(20 * ExtBlock, 37, FileRangeKind.Hole)
            });
            Builder.File("/holes.bin", Content, 0, 0, 0x1A4);

            var Image = Builder.GetFilesystemImage();
            Ext2FsReader Reader = Version == 2 ? new Ext2FsReader(Image) : new Ext3FsReader(Image);
            Assert.Equal(Content, Reader.Read("/holes.bin"));
            var Entry = Reader.ReadDir("/").Single(E => E.ShortName == "holes.bin");
            Assert.Equal(new[]
            {
                new FileRange(ExtBlock, 11 * ExtBlock, FileRangeKind.Hole),
                new FileRange(13 * ExtBlock, ExtBlock, FileRangeKind.Hole),
                new FileRange(15 * ExtBlock, 5 * ExtBlock + 37, FileRangeKind.Hole)
            }, Entry.FileRanges);
        }

        [Fact]
        public void Xfs_SparseRanges_RoundTripAndPolicy()
        {
            const int Size = 6 * XfsBlock + 123;
            var Content = SparseContent(XfsBlock, Size, new[] { 0, 2, 5 });
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.FsSize = 32L << 20;
            var File = new FFile("sparse.bin", 0, 0, 0x1A4, Content);
            AddRange(File, XfsBlock, XfsBlock, FileRangeKind.Hole);
            AddRange(File, 3 * XfsBlock, XfsBlock, FileRangeKind.Unwritten);
            AddRange(File, 4 * XfsBlock, XfsBlock, FileRangeKind.Hole);
            Fs.Fs.Root.Items.Add(File);

            var Plugin = new XfsFilesystemPlugin();

            Fs.SetFilesystemOption("xfs", "sparse-files", "auto");
            var Writer = Plugin.GetFilesystemWriter(Fs);
            Writer.WriteFs(Fs);
            var Image = Writer.RawStream;
            var Reader = new XfsReader(Image);
            Assert.Equal(Content, Reader.Read("/sparse.bin"));
            var Expected = new[]
            {
                new FileRange(XfsBlock, XfsBlock, FileRangeKind.Hole),
                new FileRange(3 * XfsBlock, XfsBlock, FileRangeKind.Unwritten),
                new FileRange(4 * XfsBlock, XfsBlock, FileRangeKind.Hole)
            };
            Assert.Equal(Expected, Reader.ReadDir("/").Single(E => E.ShortName == "sparse.bin").FileRanges);

            // Plugin reader -> universal model -> writer keeps ranges.
            var Imported = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Image).ReadToFs(Imported);
            var ImportedFile = (FFile)Imported.Fs.Root.Items.Single(I => I.ShortFilename == "sparse.bin");
            Assert.Equal(Expected, ImportedFile.FileRanges);
            Imported.FsSize = 32L << 20;
            Imported.SetFilesystemOption("xfs", "sparse-files", "auto");
            var Rewritten = Plugin.GetFilesystemWriter(Imported);
            Rewritten.WriteFs(Imported);
            Assert.Equal(Expected, new XfsReader(Rewritten.RawStream).ReadDir("/")
                .Single(E => E.ShortName == "sparse.bin").FileRanges);

            // false: dense write ignores ranges.
            Fs.SetFilesystemOption("xfs", "sparse-files", "false");
            var DenseWriter = Plugin.GetFilesystemWriter(Fs);
            DenseWriter.WriteFs(Fs);
            var DenseReader = new XfsReader(DenseWriter.RawStream);
            Assert.Equal(Content, DenseReader.Read("/sparse.bin"));
            Assert.Empty(DenseReader.ReadDir("/").Single(E => E.ShortName == "sparse.bin").FileRanges);

            // true on a dense file with zero blocks: generate holes.
            var Dense = new LinuxFilesystem();
            Dense.Fs.Root.Mode = 0x1ED;
            Dense.FsSize = 32L << 20;
            Dense.Fs.Root.Items.Add(new FFile("zeros.bin", 0, 0, 0x1A4, SparseContent(XfsBlock, Size, new[] { 0, 2, 5 })));
            Dense.SetFilesystemOption("xfs", "sparse-files", "true");
            var GenWriter = Plugin.GetFilesystemWriter(Dense);
            GenWriter.WriteFs(Dense);
            var GenEntry = new XfsReader(GenWriter.RawStream).ReadDir("/")
                .Single(E => E.ShortName == "zeros.bin");
            Assert.Equal(new[]
            {
                new FileRange(XfsBlock, XfsBlock, FileRangeKind.Hole),
                new FileRange(3 * XfsBlock, 2 * XfsBlock, FileRangeKind.Hole),
                new FileRange(6 * XfsBlock, 123, FileRangeKind.Hole)
            }, GenEntry.FileRanges);

            // auto on the same dense input keeps dense output.
            Dense.SetFilesystemOption("xfs", "sparse-files", "auto");
            var AutoWriter = Plugin.GetFilesystemWriter(Dense);
            AutoWriter.WriteFs(Dense);
            Assert.Empty(new XfsReader(AutoWriter.RawStream).ReadDir("/")
                .Single(E => E.ShortName == "zeros.bin").FileRanges);
        }
    }
}
