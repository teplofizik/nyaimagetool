using System;
using System.IO;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFs.Processor.Scripting.Commands;
using Xunit;

namespace NyaFsTests
{
    public class RemoveTests
    {
        private static ImageProcessor NewProcessor()
        {
            return new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
        }

        [Fact]
        public void Remove_Deletes_Local_File_And_Directory()
        {
            var Root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nyafs-remove-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);

            try
            {
                var FilePath = System.IO.Path.Combine(Root, "a.bin");
                System.IO.File.WriteAllText(FilePath, "delete me");

                var Sub = System.IO.Path.Combine(Root, "sub");
                Directory.CreateDirectory(Sub);
                System.IO.File.WriteAllText(System.IO.Path.Combine(Sub, "b.bin"), "delete me too");

                var Step = new Remove().Get(new ScriptArgs(1, new[] { FilePath, Sub }));
                var Result = Step.Exec(NewProcessor());

                Assert.Equal(ScriptStepStatus.Ok, Result.Status);
                Assert.False(System.IO.File.Exists(FilePath));
                Assert.False(Directory.Exists(Sub));
            }
            finally
            {
                if (Directory.Exists(Root))
                    Directory.Delete(Root, true);
            }
        }

        [Fact]
        public void Remove_Missing_Path_Fails_Unless_Forced()
        {
            var Missing = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nyafs-missing-" + Guid.NewGuid().ToString("N"));

            var Strict = new Remove().Get(new ScriptArgs(1, new[] { Missing })).Exec(NewProcessor());
            Assert.Equal(ScriptStepStatus.Error, Strict.Status);

            var Forced = new Remove().Get(new ScriptArgs(2, new[] { "-f", Missing })).Exec(NewProcessor());
            Assert.Equal(ScriptStepStatus.Ok, Forced.Status);
        }
    }
}
