using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsUefi;
using Xunit;

namespace NyaFsTests
{
    public class UefiTests
    {
        private static byte[] Fixture()
        {
            var Path = System.IO.Path.Combine(AppContext.BaseDirectory,
                "Fixtures", "uefi", "uefi-test.fd.gz");
            using (var Input = new GZipStream(File.OpenRead(Path), CompressionMode.Decompress))
            using (var Memory = new MemoryStream())
            {
                Input.CopyTo(Memory);
                return Memory.ToArray();
            }
        }

        private static string TempPath(string Name)
        {
            var Dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "uefi-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Dir);
            return System.IO.Path.Combine(Dir, Name);
        }

        private static void DeleteDirOf(string Path)
        {
            try
            {
                var Dir = System.IO.Path.GetDirectoryName(Path);
                if ((Dir != null) && Directory.Exists(Dir))
                    Directory.Delete(Dir, true);
            }
            catch { }
        }

        private static string DecodeUtf16(byte[] Data) =>
            Encoding.Unicode.GetString(Data).TrimEnd('\0');

        [Fact]
        public void Uefi_FirmwareVolume_Sections_Lzma_Compression_And_Embedded_Volume()
        {
            var Bytes = Fixture();
            var Image = UefiFirmwareImage.TryParse(Bytes);
            Assert.NotNull(Image);
            Assert.Equal(2, Image.Volumes.Length);
            Assert.Equal("FFS2", Image.Volumes[0].FileSystemName);
            Assert.Equal("FFS3", Image.Volumes[1].FileSystemName);
            Assert.Equal(8, Image.FileCount);
            Assert.Equal(1, Image.UnsupportedFiles);
            Assert.Equal(1, Image.UnsupportedSections);
            Assert.False(Image.Complete); // fixture deliberately contains a Tiano compression section

            var Reader = new UefiFsReader(Bytes);
            Assert.True(Reader.Correct);
            Assert.Equal(2, Reader.ReadDir("/").Length); // two firmware volumes
            Assert.Contains(Reader.ReadDir("/"), E => E.Path == "/fv0" && E.NodeType == NyaFs.Filesystem.Universal.Types.FilesystemItemType.Directory);
            Assert.Contains(Reader.ReadDir("/"), E => E.Path == "/fv1" && E.NodeType == NyaFs.Filesystem.Universal.Types.FilesystemItemType.Directory);

            Assert.StartsWith("MZPE32-PAYLOAD-TEST", Encoding.ASCII.GetString(Reader.Read("/fv0/TestDriver/pe32.efi")));
            Assert.Equal("TestDriver", DecodeUtf16(Reader.Read("/fv0/TestDriver/ui.ui")));
            var Version = Reader.Read("/fv0/TestDriver/version.ver");
            Assert.Equal(42, BitConverter.ToUInt16(Version, 0));
            Assert.Equal("1.2.3", DecodeUtf16(Version.Skip(2).ToArray()));
            Assert.Equal(new byte[] { 2, 1, 3 }, Reader.Read("/fv0/TestDriver/dxe_depex.bin"));
            Assert.Equal("DRIVER-RAW-SECTION", Encoding.ASCII.GetString(Reader.Read("/fv0/TestDriver/raw.bin")));

            Assert.Equal("RAW-FILE-DATA-1234",
                Encoding.ASCII.GetString(Reader.Read("/fv0/22222222-2222-2222-2222-222222222222/raw.bin")));

            Assert.Equal("CompressedUi", DecodeUtf16(Reader.Read("/fv0/CompressedUi/ui.ui")));
            Assert.Equal("UNCOMPRESSED-SECTION-DATA",
                Encoding.ASCII.GetString(Reader.Read("/fv0/CompressedUi/raw.bin")));

            Assert.StartsWith("MZLZMA-PE32-PAYLOAD", Encoding.ASCII.GetString(Reader.Read("/fv0/LzmaDriver/pe32.efi")));
            Assert.Equal("LZMA-RAW-DATA", Encoding.ASCII.GetString(Reader.Read("/fv0/LzmaDriver/raw.bin")));
            Assert.Equal("LzmaDriver", DecodeUtf16(Reader.Read("/fv0/LzmaDriver/ui.ui")));

            Assert.Equal("EMBEDDED-FV-DATA",
                Encoding.ASCII.GetString(Reader.Read("/fv0/55555555-5555-5555-5555-555555555555/firmware_volume/EmbeddedFile/raw.bin")));

            Assert.Equal("TIANO-COMPRESSED-BYTES",
                Encoding.ASCII.GetString(Reader.Read("/fv0/77777777-7777-7777-7777-777777777777/compressed_tiano.bin")));

            Assert.Equal("LargeFile", DecodeUtf16(Reader.Read("/fv1/LargeFile/ui.ui")));
            Assert.Equal("LARGE-FFS3-FILE-DATA",
                Encoding.ASCII.GetString(Reader.Read("/fv1/LargeFile/raw.bin")));
            Assert.Null(Reader.Read("/missing"));
            Assert.Empty(Reader.ReadDir("/fv0/TestDriver/pe32.efi"));
        }

        [Fact]
        public void Uefi_Plugin_Loads_Firmware_Tree_As_Filesystem()
        {
            var Bytes = Fixture();
            var FilePath = TempPath("uefi-test.fd");
            try
            {
                File.WriteAllBytes(FilePath, Bytes);
                var Plugin = new UefiFirmwarePlugin();
                using (var Data = ImageData.OpenFile(FilePath))
                {
                    Assert.True(Plugin.DetectFilesystem(Data));
                    Assert.NotNull(Plugin.GetFilesystemReader(Bytes));
                    var Reader = Plugin.GetFilesystemReader(Bytes);
                    // BaseFsReader imports the tree into the universal filesystem.
                }

                var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
                Proc.Plugins.Load(Plugin);
                Proc.Process(new ScriptParser(new ScriptBaseAll()).ParseScript("t", new[]
                {
                    "load \"" + FilePath + "\""
                }));
                var Fs = Proc.GetFs();
                Assert.NotNull(Fs);
                Assert.True(Fs.Loaded);
                Assert.Equal("uefi-fv", Fs.FilesystemFormat);
                var Ui = (NyaFs.Filesystem.Universal.Items.File)Fs.GetElement("/fv0/TestDriver/ui.ui");
                Assert.NotNull(Ui);
                Assert.Equal("TestDriver", DecodeUtf16(Ui.Content));
                Assert.NotNull(Fs.GetElement("/fv0/LzmaDriver/pe32.efi"));
                Assert.NotNull(Fs.GetElement("/fv0/55555555-5555-5555-5555-555555555555/firmware_volume/EmbeddedFile/raw.bin"));
                Assert.NotNull(Fs.GetElement("/fv1/LargeFile/raw.bin"));

                // Corrupt header checksum is rejected and garbage is not detected.
                var Corrupted = (byte[])Bytes.Clone();
                for (int Pos = 0; Pos + 4 <= Corrupted.Length; Pos++)
                {
                    if ((Corrupted[Pos] == (byte)'_') && (Corrupted[Pos + 1] == (byte)'F') &&
                        (Corrupted[Pos + 2] == (byte)'V') && (Corrupted[Pos + 3] == (byte)'H') &&
                        (Pos >= 0x28))
                        Corrupted[Pos - 0x28 + 0x32] ^= 0x01;
                }
                var CorruptedPlugin = new UefiFirmwarePlugin();
                using (var Bad = new ImageData(Corrupted, "bad.fd"))
                    Assert.False(CorruptedPlugin.DetectFilesystem(Bad));
                using (var Garbage = new ImageData(Enumerable.Repeat((byte)0xAA, 4096).ToArray(), "garbage.bin"))
                    Assert.False(CorruptedPlugin.DetectFilesystem(Garbage));
            }
            finally
            {
                DeleteDirOf(FilePath);
            }
        }

        [Fact]
        public void Uefi_Real_OVMF_Firmware_If_Available()
        {
            var Path = TestCorpus.Corpus("private", "vendor-raw", "ovmf-code-x64.fd");
            if (!File.Exists(Path))
                return;

            var Data = File.ReadAllBytes(Path);
            var Image = UefiFirmwareImage.TryParse(Data);
            Assert.NotNull(Image);
            Assert.Equal(2, Image.Volumes.Length);
            Assert.True(Image.Complete);
            Assert.Equal(0, Image.UnsupportedSections);
            Assert.Equal(0, Image.UnsupportedFiles);
            Assert.True(Image.FileCount > 100, $"unexpected file count {Image.FileCount}");
            Assert.True(Image.SectionCount > 400, $"unexpected section count {Image.SectionCount}");

            var Reader = new UefiFsReader(Data);
            Assert.True(Reader.Correct);
            Assert.True(Reader.IsComplete);
            var Pe32 = Reader.Read("/fv0/9e21fd93-9c72-4c15-8c4b-e77f1db2d792/firmware_volume/PeiCore/pe32.efi");
            Assert.NotNull(Pe32);
            Assert.True(Pe32.Length > 0x1000);
            Assert.Equal((byte)'M', Pe32[0]);
            Assert.Equal((byte)'Z', Pe32[1]);
            Assert.Equal("PeiCore", DecodeUtf16(Reader.Read("/fv0/9e21fd93-9c72-4c15-8c4b-e77f1db2d792/firmware_volume/PeiCore/ui.ui")));
        }
    }
}
