using System;
using System.Globalization;
using System.Text;
using NyaFs.Filesystem.Universal.Items;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFs.Processor.Scripting.Params;

namespace NyaFsFiles.Commands.Gen
{
    /// <summary>
    /// gen.textfiles &lt;dir&gt; &lt;count&gt; &lt;name-format&gt; &lt;content-format&gt; [mode user group]
    /// Creates (or updates) count UTF-8 text files whose content is built from a format string
    /// ({0} = index). Useful to stress compression with unique per-file content.
    /// </summary>
    public class GenTextFiles : ScriptStepGenerator
    {
        public GenTextFiles() : base("gen.textfiles")
        {
            AddConfig(new ScriptArgsConfig(0, new ScriptArgsParam[] {
                    new FsPathScriptArgsParam(),
                    new NumberScriptArgsParam("count"),
                    new StringScriptArgsParam("name-format"),
                    new StringScriptArgsParam("content-format")
                }));
            AddConfig(new ScriptArgsConfig(1, new ScriptArgsParam[] {
                    new FsPathScriptArgsParam(),
                    new NumberScriptArgsParam("count"),
                    new StringScriptArgsParam("name-format"),
                    new StringScriptArgsParam("content-format"),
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
                return new GenTextFilesStep(A[0], A[1], A[2], A[3], GenHelper.DefaultFileMode, 0, 0);
            else
                return new GenTextFilesStep(A[0], A[1], A[2], A[3], Utils.ConvertMode(A[4]), Convert.ToUInt32(A[5]), Convert.ToUInt32(A[6]));
        }

        public class GenTextFilesStep : ScriptStep
        {
            private readonly string Path;
            private readonly string Count;
            private readonly string NameFormat;
            private readonly string ContentFormat;
            private readonly uint Mode;
            private readonly uint User;
            private readonly uint Group;

            public GenTextFilesStep(string Path, string Count, string NameFormat, string ContentFormat, uint Mode, uint User, uint Group) : base("gen.textfiles")
            {
                this.Path = Path;
                this.Count = Count;
                this.NameFormat = NameFormat;
                this.ContentFormat = ContentFormat;
                this.Mode = Mode;
                this.User = User;
                this.Group = Group;
            }

            private bool TryFormatContent(uint Index, out byte[] Content, out string Error)
            {
                Content = null;
                Error = null;

                try
                {
                    Content = Encoding.UTF8.GetBytes(string.Format(CultureInfo.InvariantCulture, ContentFormat, Index));
                    return true;
                }
                catch (FormatException)
                {
                    Error = $"Invalid content format '{ContentFormat}'";
                    return false;
                }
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

                    if (!TryFormatContent(i, out var Content, out Error))
                        return new ScriptStepResult(ScriptStepStatus.Error, Error);

                    var FsPath = GenHelper.GetPath(Container, Name);

                    if (Fs.Exists(FsPath))
                    {
                        var Item = Fs.GetElement(FsPath);
                        if (Item.ItemType != FilesystemItemType.File)
                            return new ScriptStepResult(ScriptStepStatus.Error, $"{FsPath} is not file");

                        var File = (File)Item;
                        File.Mode = Mode;
                        File.User = User;
                        File.Group = Group;
                        File.Modified = DateTime.Now;
                        File.Content = Content;
                    }
                    else
                    {
                        Container.Items.Add(new File(FsPath, User, Group, Mode, Content));
                    }
                }

                return new ScriptStepResult(ScriptStepStatus.Ok, $"Generated {Total} text files in {Path}");
            }
        }
    }
}
