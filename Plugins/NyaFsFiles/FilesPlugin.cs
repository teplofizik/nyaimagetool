using NyaFs.Processor.Scripting;
using System;

namespace NyaFsFiles
{
    public class FilesPlugin : NyaFs.Processor.Scripting.Plugins.CommandPlugin
    {
        public override string Description => "File editing commands: copy, download, remove, loaddir, loadzip and gen.* helpers.";

        public FilesPlugin() : base("files")
        {

        }

        public override ScriptStepGenerator[] GetGenerators()
        {
            return new ScriptStepGenerator[] {
                new Commands.Copy(),
                new Commands.Download(),
                new Commands.Remove(),
                new Commands.LoadDir(),
                new Commands.LoadZip(),
                new Commands.Gen.GenDirs(),
                new Commands.Gen.GenFiles(),
                new Commands.Gen.GenSymlinks(),
                new Commands.Gen.GenTextFiles()
            };
        }
    }
}
