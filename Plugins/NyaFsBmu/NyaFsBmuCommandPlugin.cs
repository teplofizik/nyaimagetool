using NyaFs.Processor.Scripting;
using System;

namespace NyaFsBmu
{
    public class NyaFsBmuCommandPlugin : NyaFs.Processor.Scripting.Plugins.CommandPlugin
    {
        public override string Description => "Bitmain BMU commands: loadbmu and verifybmu for inspecting and verifying BMU firmware.";

        public NyaFsBmuCommandPlugin() : base("bmu")
        {

        }

        public override ScriptStepGenerator[] GetGenerators()
        {
            return new ScriptStepGenerator[] {
                new Commands.LoadBmu(),
                new Commands.VerifyBmu()
            };
        }
    }
}
