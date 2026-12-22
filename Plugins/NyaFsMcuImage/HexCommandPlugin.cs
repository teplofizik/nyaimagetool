using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using NyaFs;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using Params = NyaFs.Processor.Scripting.Params;
using NyaFs.Processor.Scripting.Plugins;

namespace NyaFsMcuImage
{
    /// <summary>
    /// `tohex &lt;input&gt; &lt;output&gt; [base]` — convert a raw MCU image to Intel HEX
    /// (16 data bytes per record, type 04 for the upper 16 address bits, EOF).
    /// Useful after writing a small filesystem image with `store`.
    /// </summary>
    public sealed class HexCommandPlugin : CommandPlugin
    {
        public override string Description =>
            "`tohex [base]` — convert a raw MCU image to Intel HEX (16 data bytes per record, type 04 for the upper 16 " +
            "address bits, EOF). Useful after writing a small filesystem image with `store`.";

        public HexCommandPlugin() : base("mcu-hex")
        {
        }

        public override ScriptStepGenerator[] GetGenerators() =>
            new ScriptStepGenerator[] { new ToHexCommand() };
    }

    public sealed class ToHexCommand : ScriptStepGenerator
    {
        public ToHexCommand() : base("tohex")
        {
            AddConfig(new ScriptArgsConfig(2, new ScriptArgsParam[]
            {
                new Params.StringScriptArgsParam("input"),
                new Params.StringScriptArgsParam("output")
            }));

            AddConfig(new ScriptArgsConfig(3, new ScriptArgsParam[]
            {
                new Params.StringScriptArgsParam("input"),
                new Params.StringScriptArgsParam("output"),
                new Params.StringScriptArgsParam("base")
            }));
        }

        public override ScriptStep Get(ScriptArgs Args) =>
            new ToHexScriptStep(Args.RawArgs);

        private sealed class ToHexScriptStep : ScriptStep
        {
            private const long MaxSize = 64L * 1024 * 1024;
            private readonly string[] Args;

            public ToHexScriptStep(string[] Args) : base("tohex")
            {
                this.Args = Args;
            }

            public override ScriptStepResult Exec(ImageProcessor Processor)
            {
                if (Args.Length < 2)
                    return new ScriptStepResult(ScriptStepStatus.Error, "tohex expects <input> <output> [base]");

                var Input = Args[0];
                var Output = Args[1];
                var Base = 0u;

                if ((Args.Length >= 3) && !TryParseBase(Args[2], out Base))
                    return new ScriptStepResult(ScriptStepStatus.Error, $"Invalid base address '{Args[2]}'");

                if (!File.Exists(Input))
                    return new ScriptStepResult(ScriptStepStatus.Error, $"Input file not found: {Input}");

                var Length = new FileInfo(Input).Length;
                if ((Length <= 0) || (Length > MaxSize))
                    return new ScriptStepResult(ScriptStepStatus.Error, $"Input size must be 1..{MaxSize} bytes");

                if ((ulong)Base + (ulong)Length > UInt32.MaxValue)
                    return new ScriptStepResult(ScriptStepStatus.Error, "Image does not fit into the 32-bit Intel HEX address space");

                byte[] Data;
                try { Data = File.ReadAllBytes(Input); }
                catch (Exception E)
                {
                    return new ScriptStepResult(ScriptStepStatus.Error, $"Cannot read {Input}: {E.Message}");
                }

                var Text = new StringBuilder();
                var Upper = 0u;
                var Offset = 0;

                while (Offset < Data.Length)
                {
                    var Count = Math.Min(16, Data.Length - Offset);
                    var Address = Base + (uint)Offset;
                    var ThisUpper = Address >> 16;

                    if (ThisUpper != Upper)
                    {
                        Append(Text, 0x04, 0, new[]
                        {
                            (byte)(ThisUpper >> 8),
                            (byte)ThisUpper
                        });
                        Upper = ThisUpper;
                    }

                    var Payload = new byte[Count];
                    Buffer.BlockCopy(Data, Offset, Payload, 0, Count);
                    Append(Text, 0x00, (ushort)(Address & 0xFFFF), Payload);
                    Offset += Count;
                }

                Append(Text, 0x01, 0, Array.Empty<byte>());

                try { File.WriteAllText(Output, Text.ToString(), Encoding.ASCII); }
                catch (Exception E)
                {
                    return new ScriptStepResult(ScriptStepStatus.Error, $"Cannot write {Output}: {E.Message}");
                }

                return new ScriptStepResult(ScriptStepStatus.Ok,
                    $"Intel HEX written to {Output} ({Data.Length} bytes, base 0x{Base:x8})");
            }

            private static void Append(StringBuilder Text, byte Type, ushort Address, byte[] Payload)
            {
                var Sum = Payload.Length + ((Address >> 8) & 0xFF) + (Address & 0xFF) + Type;
                Text.Append(':');
                Text.Append(Payload.Length.ToString("X2"));
                Text.Append(Address.ToString("X4"));
                Text.Append(Type.ToString("X2"));

                foreach (var B in Payload)
                {
                    Text.Append(B.ToString("X2"));
                    Sum += B;
                }

                Text.Append(((byte)(0x100 - (Sum & 0xFF))).ToString("X2"));
                Text.Append("\r\n");
            }

            private static bool TryParseBase(string Text, out uint Base)
            {
                Base = 0;
                if (String.IsNullOrWhiteSpace(Text))
                    return false;

                Text = Text.Trim();
                if (Text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                    return UInt32.TryParse(Text.Substring(2), NumberStyles.HexNumber,
                        CultureInfo.InvariantCulture, out Base);

                return UInt32.TryParse(Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out Base);
            }
        }
    }
}
