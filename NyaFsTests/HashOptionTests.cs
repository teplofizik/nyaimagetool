using System;
using System.IO;
using System.Text;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFs.Processor.Scripting.Helper;
using Xunit;

namespace NyaFsTests
{
    public class HashOptionTests
    {
        private static string RunScript(ImageProcessor Processor, params string[] Lines)
        {
            var Old = Console.Out;
            var Writer = new StringWriter();

            Console.SetOut(Writer);
            try
            {
                var Script = Processor.Parser.ParseScript("test", Lines);
                Processor.Process(Script);
            }
            finally
            {
                Console.SetOut(Old);
            }

            return Writer.ToString();
        }

        private static ImageProcessor NewProcessor()
        {
            var Parser = new ScriptParser(new ScriptBaseAll());
            return new ImageProcessor(Parser, new string[0]);
        }

        [Fact]
        public void Ls_Hash_Prints_Sha256_For_Files()
        {
            var Content = Encoding.ASCII.GetBytes("ls hash\n");
            var Lfs = new LinuxFilesystem();
            Lfs.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.File("a.txt", 0, 0, 0x1A4, Content));

            var Processor = NewProcessor();
            Processor.SetFs(Lfs);

            var Output = RunScript(Processor, "ls --hash");
            Assert.Contains(HashHelper.HashBytes(Content, HashKind.Sha256), Output);
            Assert.Contains("a.txt", Output);
        }

        [Fact]
        public void HashImageData_Hashes_Only_The_Window()
        {
            var Base = new NyaFs.ImageFormat.ImageData(new byte[] { 1, 2, 3, 4, 5, 6 });
            var Window = Base.Window(2, 3);

            Assert.Equal(
                HashHelper.HashBytes(new byte[] { 3, 4, 5 }, HashKind.Sha256),
                HashHelper.HashImageData(Window, HashKind.Sha256));
        }

        [Fact]
        public void Inspect_Hash_Prints_Sha256_Of_The_File()
        {
            var Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nyafs-inspect-" + Guid.NewGuid().ToString("N") + ".bin");
            var Data = Encoding.ASCII.GetBytes("inspect hash\n");

            try
            {
                System.IO.File.WriteAllBytes(Path, Data);

                var Output = RunScript(NewProcessor(), "inspect " + Path + " --hash");
                Assert.Contains("sha256=" + HashHelper.HashBytes(Data, HashKind.Sha256), Output);
            }
            finally
            {
                if (System.IO.File.Exists(Path))
                    System.IO.File.Delete(Path);
            }
        }
    }
}
