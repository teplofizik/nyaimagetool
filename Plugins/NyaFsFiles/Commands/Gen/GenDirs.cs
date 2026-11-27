using System;
using NyaFs.Filesystem.Universal.Items;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFs.Processor.Scripting.Params;

namespace NyaFsFiles.Commands.Gen
{
    /// <summary>
    /// gen.dirs &lt;dir&gt; &lt;count&gt; &lt;name-format&gt; [mode user group]
    /// Creates (or updates) count directories named by a .NET format string, {0} = index.
    /// </summary>
    public class GenDirs : ScriptStepGenerator
    {
        public GenDirs() : base("gen.dirs")
        {
            AddConfig(new ScriptArgsConfig(0, new ScriptArgsParam[] {
                    new FsPathScriptArgsParam(),
                    new NumberScriptArgsParam("count"),
                    new StringScriptArgsParam("name-format")
                }));
            AddConfig(new ScriptArgsConfig(1, new ScriptArgsParam[] {
                    new FsPathScriptArgsParam(),
                    new NumberScriptArgsParam("count"),
                    new StringScriptArgsParam("name-format"),
                    new ModeScriptArgsParam(),
                    new NumberScriptArgsParam("user"),
                    new NumberScriptArgsParam("group")
                }));
        }

        public override bool MutatesFilesystem => true;

        public override ScriptStep Get(ScriptArgs Args)
        {
            var A = Args.RawArgs;

            if (Args.ArgConfig == 0)
                return new GenDirsStep(A[0], A[1], A[2], GenHelper.DefaultDirMode, 0, 0);
            else
                return new GenDirsStep(A[0], A[1], A[2], Utils.ConvertMode(A[3]), Convert.ToUInt32(A[4]), Convert.ToUInt32(A[5]));
        }

        public class GenDirsStep : ScriptStep
        {
            private readonly string Path;
            private readonly string Count;
            private readonly string NameFormat;
            private readonly uint Mode;
            private readonly uint User;
            private readonly uint Group;

            public GenDirsStep(string Path, string Count, string NameFormat, uint Mode, uint User, uint Group) : base("gen.dirs")
            {
                this.Path = Path;
                this.Count = Count;
                this.NameFormat = NameFormat;
                this.Mode = Mode;
                this.User = User;
                this.Group = Group;
            }

            public override ScriptStepResult Exec(ImageProcessor Processor)
            {
                if (!GenHelper.TryParseCount(Count, out var Total, out var Error))
                    return new ScriptStepResult(ScriptStepStatus.Error, Error);

                if (!GenHelper.TryValidateNameFormat(NameFormat, Total, out Error))
                    return new ScriptStepResult(ScriptStepStatus.Error, Error);

                if (!GenHelper.TryResolveContainer(Processor, Path, out var Fs, out var Container, out Error))
                    return new ScriptStepResult(ScriptStepStatus.Error, Error);

                for (uint i = 0; i < Total; i++)
                {
                    if (!GenHelper.TryFormatName(NameFormat, i, out var Name, out Error))
                        return new ScriptStepResult(ScriptStepStatus.Error, Error);

                    var FsPath = GenHelper.GetPath(Container, Name);

                    if (Fs.Exists(FsPath))
                    {
                        var Item = Fs.GetElement(FsPath);
                        if (Item.ItemType != FilesystemItemType.Directory)
                            return new ScriptStepResult(ScriptStepStatus.Error, $"{FsPath} is not dir");

                        var Dir = (Dir)Item;
                        Dir.Mode = Mode;
                        Dir.User = User;
                        Dir.Group = Group;
                        Dir.Modified = DateTime.Now;
                    }
                    else
                    {
                        Container.Items.Add(new Dir(FsPath, User, Group, Mode));
                    }
                }

                return new ScriptStepResult(ScriptStepStatus.Ok, $"Generated {Total} dirs in {Path}");
            }
        }
    }
}
