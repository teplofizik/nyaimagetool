using System;
using NyaFs.Filesystem.Universal.Items;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFs.Processor.Scripting.Params;

namespace NyaFsFiles.Commands.Gen
{
    /// <summary>
    /// gen.symlinks &lt;dir&gt; &lt;count&gt; &lt;name-format&gt; &lt;target&gt; [mode user group]
    /// Creates (or updates) count symlinks with the same target, named by a format string.
    /// </summary>
    public class GenSymlinks : ScriptStepGenerator
    {
        public GenSymlinks() : base("gen.symlinks")
        {
            AddConfig(new ScriptArgsConfig(0, new ScriptArgsParam[] {
                    new FsPathScriptArgsParam(),
                    new NumberScriptArgsParam("count"),
                    new StringScriptArgsParam("name-format"),
                    new StringScriptArgsParam("target")
                }));
            AddConfig(new ScriptArgsConfig(1, new ScriptArgsParam[] {
                    new FsPathScriptArgsParam(),
                    new NumberScriptArgsParam("count"),
                    new StringScriptArgsParam("name-format"),
                    new StringScriptArgsParam("target"),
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
                return new GenSymlinksStep(A[0], A[1], A[2], A[3], GenHelper.DefaultLinkMode, 0, 0);
            else
                return new GenSymlinksStep(A[0], A[1], A[2], A[3], Utils.ConvertMode(A[4]), Convert.ToUInt32(A[5]), Convert.ToUInt32(A[6]));
        }

        public class GenSymlinksStep : ScriptStep
        {
            private readonly string Path;
            private readonly string Count;
            private readonly string NameFormat;
            private readonly string Target;
            private readonly uint Mode;
            private readonly uint User;
            private readonly uint Group;

            public GenSymlinksStep(string Path, string Count, string NameFormat, string Target, uint Mode, uint User, uint Group) : base("gen.symlinks")
            {
                this.Path = Path;
                this.Count = Count;
                this.NameFormat = NameFormat;
                this.Target = Target;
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
                        if (Item.ItemType != FilesystemItemType.SymLink)
                            return new ScriptStepResult(ScriptStepStatus.Error, $"{FsPath} is not symlink");

                        var Link = (SymLink)Item;
                        Link.Mode = Mode;
                        Link.User = User;
                        Link.Group = Group;
                        Link.Target = Target;
                        Link.Modified = DateTime.Now;
                    }
                    else
                    {
                        Container.Items.Add(new SymLink(FsPath, User, Group, Mode, Target));
                    }
                }

                return new ScriptStepResult(ScriptStepStatus.Ok, $"Generated {Total} symlinks in {Path}");
            }
        }
    }
}
