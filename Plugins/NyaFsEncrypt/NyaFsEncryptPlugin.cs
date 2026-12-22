using NyaFs.Processor.Scripting;
using System;

namespace NyaFsIncmEncrypt
{
    public class NyaFsEncryptPlugin : NyaFs.Processor.Scripting.Plugins.CommandPlugin
    {
        public override string Description => "Encrypt/decrypt commands for image payloads.";

        public NyaFsEncryptPlugin() : base("encrypt")
        {

        }

        public override ScriptStepGenerator[] GetGenerators()
        {
            return new ScriptStepGenerator[] {
                new Commands.Encrypt(),
                new Commands.Decrypt()
            };
        }
    }
}
