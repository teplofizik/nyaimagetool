using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFs.Processor.Scripting.Commands;
using NyaFsAndroid;
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using Xunit;

namespace NyaFsTests
{
    public class FactoryArchiveTests
    {
        private static ImageProcessor CreateProcessor()
        {
            var Processor = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Processor.Plugins.Load(new GoogleFactoryArchivePlugin());
            return Processor;
        }

        private static string Fixture(string Name) =>
            Path.Combine(AppContext.BaseDirectory, "Fixtures", Name);

        private static ScriptStepResult Run(ImageProcessor Processor, int Config, params string[] Args) =>
            new Archive().Get(new ScriptArgs(Config, Args)).Exec(Processor);

        [Fact]
        public void Detects_Google_Factory_Bundle_Before_Generic_Zip()
        {
            var Root = Path.Combine(Path.GetTempPath(), "nyafs-factory-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);

            try
            {
                var Iso = File.ReadAllBytes(Fixture("iso_sample.iso"));
                var Outer = Path.Combine(Root, "factory.zip");
                BuildFactory(Outer, Iso);

                var Processor = CreateProcessor();
                var Data = File.ReadAllBytes(Outer);
                var Plugin = Processor.Plugins.DetectArchive(new ImageData(Data, Outer));
                Assert.NotNull(Plugin);
                Assert.Equal("google-factory", Plugin.Format);

                using var Archive = Plugin.Open(Data, out var Error);
                Assert.Null(Error);
                var Names = Archive.Entries.Select(E => E.Name).ToArray();
                Assert.Contains("hammerhead-test/flash-all.sh", Names);
                Assert.Contains("hammerhead-test/bootloader-test.img", Names);
                Assert.Contains("hammerhead-test/image-test.zip", Names);
                Assert.Contains("hammerhead-test/image-test.zip/boot.img", Names);
                Assert.Contains("hammerhead-test/image-test.zip/system.img", Names);

                var Load = Run(Processor, 1, "load", Outer, "hammerhead-test/image-test.zip/boot.img");
                Assert.Equal(ScriptStepStatus.Ok, Load.Status);
                Assert.NotNull(Processor.GetFs());
                Assert.Equal("iso9660", Processor.GetFs().FilesystemFormat);

                var Out = Path.Combine(Root, "boot.img");
                var Extract = Run(Processor, 4, "extract", Outer, "hammerhead-test/image-test.zip/boot.img", Out);
                Assert.Equal(ScriptStepStatus.Ok, Extract.Status);
                Assert.Equal(Iso, File.ReadAllBytes(Out));
            }
            finally
            {
                try { Directory.Delete(Root, true); } catch { }
            }
        }

        [Fact]
        public void Generic_Zip_Still_Uses_Zip_Plugin()
        {
            var Root = Path.Combine(Path.GetTempPath(), "nyafs-factory-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);

            try
            {
                var ZipPath = Path.Combine(Root, "plain.zip");
                using (var Stream = File.Create(ZipPath))
                using (var Zip = new ZipArchive(Stream, ZipArchiveMode.Create))
                    Write(Zip, "readme.txt", System.Text.Encoding.ASCII.GetBytes("hello"), CompressionLevel.Optimal);

                var Processor = CreateProcessor();
                var Plugin = Processor.Plugins.DetectArchive(new ImageData(File.ReadAllBytes(ZipPath), ZipPath));
                Assert.NotNull(Plugin);
                Assert.Equal("zip", Plugin.Format);
            }
            finally
            {
                try { Directory.Delete(Root, true); } catch { }
            }
        }

        private static void BuildFactory(string Path, byte[] Boot)
        {
            using var Stream = File.Create(Path);
            using var Zip = new ZipArchive(Stream, ZipArchiveMode.Create);

            Write(Zip, "hammerhead-test/flash-all.sh", System.Text.Encoding.ASCII.GetBytes("#!/bin/sh\nfastboot update image-test.zip\n"), CompressionLevel.Optimal);
            Write(Zip, "hammerhead-test/bootloader-test.img", System.Text.Encoding.ASCII.GetBytes("BOOTLDR!"), CompressionLevel.Optimal);
            Write(Zip, "hammerhead-test/radio-test.img", new byte[] { 1, 2, 3, 4 }, CompressionLevel.Optimal);

            var Nested = new MemoryStream();
            using (var Inner = new ZipArchive(Nested, ZipArchiveMode.Create, true))
            {
                Write(Inner, "boot.img", Boot, CompressionLevel.NoCompression);
                Write(Inner, "system.img", System.Text.Encoding.ASCII.GetBytes("not an image"), CompressionLevel.NoCompression);
            }
            Nested.Position = 0;
            Write(Zip, "hammerhead-test/image-test.zip", Nested.ToArray(), CompressionLevel.NoCompression);
        }

        private static void Write(ZipArchive Zip, string Name, byte[] Content, CompressionLevel Level)
        {
            var Entry = Zip.CreateEntry(Name, Level);
            using var Stream = Entry.Open();
            Stream.Write(Content, 0, Content.Length);
        }
    }
}
