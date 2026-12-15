using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFs.Processor.Scripting.Commands;
using NyaFs.Filesystem.Universal.Items;
using Xunit;

namespace NyaFsTests
{
    public class HashTests
    {
        private static ImageProcessor NewProcessor()
        {
            return new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
        }

        private static NyaFs.Processor.Scripting.ScriptStepResult RunHash(ImageProcessor Processor, params string[] Args)
        {
            var Generator = new Hash();
            var Step = Generator.Get(new ScriptArgs(Args.Length, Args));
            return Step.Exec(Processor);
        }

        private static string Sha256(byte[] Data)
        {
            using (var Alg = SHA256.Create())
                return BitConverter.ToString(Alg.ComputeHash(Data)).Replace("-", "").ToLowerInvariant();
        }

        private static string TempDir()
        {
            var Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nyafs-hash-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
            return Path;
        }

        [Fact]
        public void Local_Verify_Detects_Match_And_Mismatch()
        {
            var Dir = TempDir();
            try
            {
                var FilePath = System.IO.Path.Combine(Dir, "data.bin");
                var Data = Encoding.ASCII.GetBytes("hash me\n");
                System.IO.File.WriteAllBytes(FilePath, Data);

                var Manifest = System.IO.Path.Combine(Dir, "sha256sum.txt");
                System.IO.File.WriteAllText(Manifest, Sha256(Data) + "  data.bin\n");

                var Processor = NewProcessor();
                var Ok = RunHash(Processor, "verify", Manifest);
                Assert.Equal(ScriptStepStatus.Ok, Ok.Status);
                Assert.Contains("1 OK, 0 failed, 0 missing", Ok.Text);

                System.IO.File.WriteAllBytes(FilePath, Encoding.ASCII.GetBytes("changed\n"));
                var Bad = RunHash(Processor, "verify", Manifest);
                Assert.Equal(ScriptStepStatus.Error, Bad.Status);
                Assert.Contains("0 OK, 1 failed, 0 missing", Bad.Text);
            }
            finally
            {
                Directory.Delete(Dir, true);
            }
        }

        [Fact]
        public void Fs_Verify_Hashes_Content_Inside_The_Loaded_Filesystem()
        {
            var Dir = TempDir();
            try
            {
                var Content = Encoding.ASCII.GetBytes("rootfs content\n");
                var Lfs = new LinuxFilesystem();
                Lfs.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.File("hello.txt", 0, 0, 0x1A4, Content));

                var Manifest = System.IO.Path.Combine(Dir, "fs.txt");
                System.IO.File.WriteAllText(Manifest, Sha256(Content) + "  /hello.txt\n");

                var Processor = NewProcessor();
                Processor.SetFs(Lfs);

                var Ok = RunHash(Processor, "fs", "verify", Manifest);
                Assert.Equal(ScriptStepStatus.Ok, Ok.Status);
                Assert.Contains("1 OK, 0 failed, 0 missing", Ok.Text);

                System.IO.File.WriteAllText(Manifest, new string('0', 64) + "  /hello.txt\n");
                var Bad = RunHash(Processor, "fs", "verify", Manifest);
                Assert.Equal(ScriptStepStatus.Error, Bad.Status);
                Assert.Contains("0 OK, 1 failed, 0 missing", Bad.Text);
            }
            finally
            {
                Directory.Delete(Dir, true);
            }
        }

        [Fact]
        public void Local_Directory_Is_Hashed_Recursively()
        {
            var Dir = TempDir();
            try
            {
                Directory.CreateDirectory(System.IO.Path.Combine(Dir, "sub"));
                System.IO.File.WriteAllBytes(System.IO.Path.Combine(Dir, "a.bin"), new byte[] { 1, 2, 3 });
                System.IO.File.WriteAllBytes(System.IO.Path.Combine(Dir, "sub", "b.bin"), new byte[] { 4, 5 });

                var Result = RunHash(NewProcessor(), Dir);
                Assert.Equal(ScriptStepStatus.Ok, Result.Status);
                Assert.Contains("2 files hashed", Result.Text);
            }
            finally
            {
                Directory.Delete(Dir, true);
            }
        }
    }
}
