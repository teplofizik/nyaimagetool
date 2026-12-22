using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using System;

namespace NyaFsTftp
{
    public sealed class TFtpImagePlugin : NyaFs.Processor.Scripting.Plugins.CommandPlugin
    {
        public override string Description => "TFTP image mapping command for exposing loaded or exported images via the TFTP service.";

        public TFtpImagePlugin() : base("tftpimage")
        {
        }

        public override ScriptStepGenerator[] GetGenerators()
        {
            return new ScriptStepGenerator[]
            {
                new Commands.TFtpImage()
            };
        }
    }
}
