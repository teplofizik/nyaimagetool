using NyaFs.Processor.Scripting;
using System;

namespace NyaFsSwupdate
{
    public class NyaFsSwupdatePlugin : NyaFs.Processor.Scripting.Plugins.CommandPlugin
    {
        public override string Description => "SWUpdate .swu commands: loadswu, lsswu and readswu for extracting CPIO members.";

        // https://github.com/sbabic/swupdate
        public NyaFsSwupdatePlugin() : base("swupdate")
        {

        }

        public override ScriptStepGenerator[] GetGenerators()
        {
            return new ScriptStepGenerator[] {
                new Commands.LoadSwu(),
                new Commands.LsSwu(),
                new Commands.ReadSwu()
            };
        }
    }
}
