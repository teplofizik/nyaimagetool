using NyaFs.Processor.Scripting;
using NyaFs.Processor.Scripting.Plugins;
using System;

namespace NyaFsFit
{
    public class NyaFsFitPlugin : CommandPlugin
    {
        public override string Description => "FIT source commands: exportfit, importfit, signfit and verifyfit.";

        public NyaFsFitPlugin() : base("fitsource") { }

        public override ScriptStepGenerator[] GetGenerators()
        {
            return new ScriptStepGenerator[]
            {
                new Commands.ExportFit(),
                new Commands.ImportFit(),
                new Commands.SignFit(),
                new Commands.VerifyFit()
            };
        }
    }
}
