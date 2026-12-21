using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace SigrokDecoderBridge
{
    public static class CodeTemplates
    {
        public const string ModuleTemplate = @"
using SigrokDecoderBridge;
using System;

namespace SigrokDynamicDecoders
{{

{0}

}}

";
        // {1} is a complete, escaped C# string literal (quotes included), so an odd folder name cannot break the
        // generated code (F166)
        public const string DecoderTemplate = @"
public class Decoder{0} : SigrokDecoderBase
{{
    protected override string decoderName => {1};
}}
";
    }
}
