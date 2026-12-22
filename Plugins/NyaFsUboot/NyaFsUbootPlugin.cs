using NyaFs.Processor.Scripting;
using NyaFs.Processor.Scripting.Plugins;

namespace NyaFsUboot
{
    public class NyaFsUbootPlugin : CommandPlugin
    {
        public override string Description => "U-Boot environment commands: env for reading and editing U-Boot env images.";

        public NyaFsUbootPlugin() : base("uboot") { }

        public override ScriptStepGenerator[] GetGenerators() =>
            new ScriptStepGenerator[] { new Commands.Env() };
    }
}
