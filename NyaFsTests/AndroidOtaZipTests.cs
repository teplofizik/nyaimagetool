using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using NyaFs.Archives;
using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFs.Processor.Scripting.Commands;
using NyaFsAndroid;
using Xunit;

namespace NyaFsTests
{
    public class AndroidOtaZipTests
    {
        private static byte[] ReadGzip(string Relative)
        {
            var Path = System.IO.Path.Combine(AppContext.BaseDirectory, Relative);
            using (var Input = new GZipStream(File.OpenRead(Path), CompressionMode.Decompress))
            using (var Memory = new MemoryStream())
            {
                Input.CopyTo(Memory);
                return Memory.ToArray();
            }
        }

        private static string Sha256(byte[] Data) =>
            Convert.ToHexString(SHA256.HashData(Data));

        private static byte[] Ext4Image() =>
            ReadGzip(System.IO.Path.Combine("Fixtures", "ext4", "ext4-default.img.gz"));

        private static byte[] BrotliNewDat() =>
            ReadGzip(System.IO.Path.Combine("Fixtures", "androiddat", "system.new.dat.br.gz"));

        private static string TransferListText() =>
            File.ReadAllText(System.IO.Path.Combine(AppContext.BaseDirectory,
                "Fixtures", "androiddat", "system.transfer.list"));

        private static byte[] DecompressBrotli(byte[] Compressed)
        {
            using (var Input = new BrotliStream(new MemoryStream(Compressed), CompressionMode.Decompress))
            using (var Output = new MemoryStream())
            {
                Input.CopyTo(Output);
                return Output.ToArray();
            }
        }

        private static void WriteEntry(ZipArchive Zip, string Name, byte[] Content)
        {
            var Entry = Zip.CreateEntry(Name, CompressionLevel.Optimal);
            using (var Stream = Entry.Open())
                Stream.Write(Content, 0, Content.Length);
        }

        private static ScriptStepResult Run(ImageProcessor Processor, int Config, params string[] Args) =>
            new Archive().Get(new ScriptArgs(Config, Args)).Exec(Processor);

        private static string TempDir(string Prefix)
        {
            var Dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                Prefix + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Dir);
            return Dir;
        }

        [Fact]
        public void Android_Ota_Zip_Exposes_System_Img_From_New_Dat_Br()
        {
            var Ext4 = Ext4Image();
            var Brotli = BrotliNewDat();
            var Dir = TempDir("android-ota-zip");
            try
            {
                var ZipPath = System.IO.Path.Combine(Dir, "update.zip");
                using (var Stream = File.Create(ZipPath))
                using (var Zip = new ZipArchive(Stream, ZipArchiveMode.Create))
                {
                    WriteEntry(Zip, "system.new.dat.br", Brotli);
                    WriteEntry(Zip, "system.transfer.list", Encoding.ASCII.GetBytes(TransferListText()));
                    WriteEntry(Zip, "META-INF/com/android/metadata", Encoding.ASCII.GetBytes("ota-type=AB\n"));
                }

                var Plugin = new AndroidOtaZipArchivePlugin();
                var ZipBytes = File.ReadAllBytes(ZipPath);
                using (var Data = new ImageData(ZipBytes, ZipPath))
                    Assert.True(Plugin.DetectArchive(Data));

                string Error;
                using (var Archive = Plugin.Open(ZipBytes, out Error))
                {
                    Assert.NotNull(Archive);
                    var Entries = Archive.Entries.ToArray();
                    Assert.Contains(Entries, E => E.Name == "system.new.dat.br");
                    Assert.Contains(Entries, E => E.Name == "META-INF/com/android/metadata");
                    var SystemEntry = Assert.Single(Entries, E => E.Name == "system.img");
                    Assert.False(SystemEntry.IsDirectory);
                    Assert.Equal(Ext4.Length, SystemEntry.Size);
                    var Content = SystemEntry.ReadContent();
                    Assert.NotNull(Content);
                    Assert.Equal(Sha256(Ext4), Sha256(Content));
                }

                var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
                Proc.Plugins.Load(Plugin);
                var List = Run(Proc, 0, "list", ZipPath);
                Assert.Equal(ScriptStepStatus.Ok, List.Status);

                var Load = Run(Proc, 1, "load", ZipPath, "system.img");
                Assert.Equal(ScriptStepStatus.Ok, Load.Status);
                var Fs = Proc.GetFs();
                Assert.NotNull(Fs);
                Assert.True(Fs.Loaded);
                Assert.Equal("ext4", Fs.FilesystemFormat);
                Assert.Equal("nested\n", Encoding.ASCII.GetString(
                    ((NyaFs.Filesystem.Universal.Items.File)Fs.GetElement("/dir/sub/note.txt")).Content));

                var OutPath = System.IO.Path.Combine(Dir, "system.img");
                var Extract = Run(Proc, 4, "extract", ZipPath, "system.img", OutPath);
                Assert.Equal(ScriptStepStatus.Ok, Extract.Status);
                Assert.Equal(Sha256(Ext4), Sha256(File.ReadAllBytes(OutPath)));
            }
            finally
            {
                try { Directory.Delete(Dir, true); } catch { }
            }
        }

        [Fact]
        public void Android_Ota_Zip_Supports_Raw_New_Dat_And_Rejects_Other_Archives()
        {
            var Ext4 = Ext4Image();
            var RawNewDat = DecompressBrotli(BrotliNewDat());
            var Dir = TempDir("android-ota-zip-raw");
            try
            {
                var ZipPath = System.IO.Path.Combine(Dir, "raw-update.zip");
                using (var Stream = File.Create(ZipPath))
                using (var Zip = new ZipArchive(Stream, ZipArchiveMode.Create))
                {
                    WriteEntry(Zip, "vendor.new.dat", RawNewDat);
                    WriteEntry(Zip, "vendor.transfer.list", Encoding.ASCII.GetBytes(TransferListText()));
                }
                var Plugin = new AndroidOtaZipArchivePlugin();
                var Bytes = File.ReadAllBytes(ZipPath);
                using (var Data = new ImageData(Bytes, ZipPath))
                    Assert.True(Plugin.DetectArchive(Data));

                var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
                Proc.Plugins.Load(Plugin);
                var OutPath = System.IO.Path.Combine(Dir, "vendor.img");
                var Extract = Run(Proc, 4, "extract", ZipPath, "vendor.img", OutPath);
                Assert.Equal(ScriptStepStatus.Ok, Extract.Status);
                Assert.Equal(Sha256(Ext4), Sha256(File.ReadAllBytes(OutPath)));

                var PlainZip = System.IO.Path.Combine(Dir, "plain.zip");
                using (var Stream = File.Create(PlainZip))
                using (var Zip = new ZipArchive(Stream, ZipArchiveMode.Create))
                    WriteEntry(Zip, "readme.txt", Encoding.ASCII.GetBytes("not an OTA"));
                using (var Data = ImageData.OpenFile(PlainZip))
                    Assert.False(Plugin.DetectArchive(Data));

                // Incremental transfer lists are reported by the data plugin but do
                // not produce a synthetic image entry in the OTA ZIP archive.
                var IncZip = System.IO.Path.Combine(Dir, "inc.zip");
                using (var Stream = File.Create(IncZip))
                using (var Zip = new ZipArchive(Stream, ZipArchiveMode.Create))
                {
                    WriteEntry(Zip, "system.new.dat", new byte[4096]);
                    WriteEntry(Zip, "system.transfer.list", Encoding.ASCII.GetBytes(
                        "4\n1\n0\n0\nmove 0000000000000000000000000000000000000000 2,0,1 1,0,1\n"));
                }
                using (var Data = ImageData.OpenFile(IncZip))
                    Assert.False(Plugin.DetectArchive(Data));
            }
            finally
            {
                try { Directory.Delete(Dir, true); } catch { }
            }
        }
    }
}
