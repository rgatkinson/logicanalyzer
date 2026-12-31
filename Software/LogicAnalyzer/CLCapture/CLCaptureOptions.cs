using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using System.Threading.Tasks;
using CommandLine;
using SharedDriver;

namespace CLCapture
{
    [Verb(name: "capture", HelpText = "Start a signal capture.")]
    public class CLCaptureOptions
    {
        [Value(0, Required = true, HelpText = "Device's serial port or IP address and port; or, for chained devices, their serial ports separated by commas, the master first (2 to 5; a Complex or Fast trigger on the master, or with --history an Edge, Complex or Fast one; when every device has the Breadbox extensions at protocol 6 or later, a Complex or Fast capture within the history limits is taken as a history capture anyway, lined up on the chain line to within a sample; channels 1-24 on the first device, 25-48 on the second, and so on).")]
        public string? AddressPort { get; set; }

        [Value(1, Required = true, HelpText = "Desired sampling frequency.")]
        public int SamplingFrequency { get; set; }

        [Value(2, Required = true, HelpText = "List of channels to capture (channels separated by commas; a channel can be given a name after a colon, as in 1:CLK; no spaces allowed).")]
        public string? Channels { get; set; }

        [Value(3, Required = true, HelpText = "Number of samples to capture before the trigger.")]
        public int PreSamples { get; set; }

        [Value(4, Required = true, HelpText = "Number of samples to capture after the trigger.")]
        public int PostSamples { get; set; }

        // A string, parsed by Program.cs into a CLTrigger: the parser would hide CLTrigger's own error behind "defined
        // with a bad format" (F73)
        [Value(6, Required = true, HelpText = "Trigger definition in the form of \"TriggerType:(Edge, Blast, Fast or Complex),Channel:(base trigger channel),Value:(string containing 1's and 0's indicating each trigger channel's state; for Edge and Blast, 1 for a rising edge or 0 for a falling one)\".")]
        public string? Trigger { get; set; }
        [Value(7, Required = true, HelpText = "Name of the output file: .csv, .lac, or .vcd (a Value Change Dump on the device's real time scale); or - for none, and the channels' changes in the JSON summary (--json is then implied). With --on-request and --repeat it is -, or has {n} where each capture's number goes.")]
        public string? OutputFile { get; set; }
        [Option('b', "Bursts", Default = 0, HelpText = "Number of bursts to capture (0 or 1 to disable burst mode).")]
        public int BurstCount { get; set; }
        [Option('m', "Measure", Default = false, HelpText = "Measure burst data.")]
        public bool MeasureBurst { get; set; }
        [Option("burst-edges", Default = false, HelpText = "With bursts, wait for a trigger edge before each one (needs the BREADBOX firmware's extensions, protocol 8). Without it only the first burst waits for an edge, and a later one starts as soon as the trigger channel is at its active level, at once if it still is.")]
        public bool BurstEdges { get; set; }

        // The Breadbox extensions (I10, I12, I13): used whenever the device has them, unless --stock
        [Option('t', "timeout", Default = 0u, HelpText = "Stop a capture still running this many milliseconds after it starts, triggered or not, and fail it (needs the BREADBOX firmware's extensions). 0: no limit.")]
        public uint TimeoutMs { get; set; }
        [Option('j', "json", Default = false, HelpText = "End with a one-line JSON summary of the capture, with the device's status block when it has the Breadbox extensions.")]
        public bool Json { get; set; }
        [Option("stock", Default = false, HelpText = "Use the stock protocol only, even if the device has the Breadbox extensions.")]
        public bool Stock { get; set; }
        [Option("sysclk", Default = 0u, HelpText = "Run the device's system clock at this many Hz for the capture (Breadbox extensions, protocol 3), e.g. 399000000, so that a 4 MHz clock's period is 99.75 samples at the blast rate; the rates then follow it (blast: the clock itself). With chained devices, every one's. The device returns to its nominal clock when the port closes. 0: leave it.")]
        public uint SystemClockHz { get; set; }
        [Option("on-request", Default = false, HelpText = "Stay connected, and take a capture for each line read from the standard input (empty, or the word capture), until the input ends. Each one's answer is its JSON summary, a line, whether it succeeded or not. Needs --timeout, so that a trigger that never comes cannot hold it up.")]
        public bool OnRequest { get; set; }
        [Option("repeat", Default = 0, HelpText = "Stay connected, and take this many captures, one after the other, each with its JSON summary, a line. 0: one, as usual.")]
        public int Repeat { get; set; }
        [Option("history", Default = false, HelpText = "A history capture (Breadbox extensions, protocol 3): the Edge, Complex or Fast trigger, at any rate up to the device's max. frequency, or up to the blast rate with channels 1-14 only, with pre-trigger samples, the device finding the trigger in the data. Channels 1-6 fit 8-channel samples and 1-14 16-channel ones; the post-trigger samples must take at most 5 ms. With chained ports, every device needs protocol 6: the slaves record too, and are lined up with the master on the chain line.")]
        public bool History { get; set; }
    }

    public class CLTrigger
    {
        public CLTrigger(string Data) 
        {
            string[] parts = Data.Split(",", StringSplitOptions.RemoveEmptyEntries);

            if (parts == null || parts.Length != 3)
                throw new ArgumentException("Invalid trigger parameters.");

            foreach (var part in parts)
            {
                string[] components = part.Split(":", StringSplitOptions.RemoveEmptyEntries);

                if(components == null || components.Length != 2)
                    throw new ArgumentException("Invalid trigger parameters.");

                switch (components[0].ToLower())
                {
                    case "triggertype":

                        // By name only: Enum.TryParse also takes any number, and an undefined one reached the firmware
                        // as a falling-edge capture (F67)
                        TriggerType type = default;
                        var typeParsed = components[1].All(char.IsLetter) && Enum.TryParse<TriggerType>(components[1], true, out type) &&
                                         Enum.IsDefined(type);

                        if (!typeParsed)
                            throw new ArgumentException($"Unknown trigger type: {components[1]}. Use Edge, Blast, Fast or Complex.");

                        TriggerType = type;

                        break;
                    case "channel":

                        int channel;

                        if(!int.TryParse(components[1], out channel))
                            throw new ArgumentException($"Invalid value for trigger channel.");

                        Channel = channel;

                        break;

                    case "value":

                        if(components[1].Any(v => v != '0' && v != '1'))
                            throw new ArgumentException($"Trigger values can only be composed of '0's or '1's.");

                        Value = components[1];

                        break;
                    default:
                        throw new ArgumentException($"Unknown trigger parameter: {components[0]}");
                }
            }
        }
        public TriggerType TriggerType { get; set; }
        public int Channel { get; set; }
        public string? Value { get; set; }
    }
}
