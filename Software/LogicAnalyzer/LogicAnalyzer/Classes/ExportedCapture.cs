using Newtonsoft.Json;
using SharedDriver;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace LogicAnalyzer.Classes
{
    public class ExportedCapture
    {
        public required CaptureSession Settings { get; set; }
        //Preserved to mantain compatibility with older versions
        public UInt128[]? Samples { get; set; }
        public SampleRegion[]? SelectedRegions { get; set; }
    }

    // The format of the captures saved by V3.x, as V4 to V5.1 read it (OldExportedCapture, OldCaptureSettings): the channels
    // are numbers, with their names apart (F138)
    public class OldExportedCapture
    {
        public OldCaptureSettings? Settings { get; set; }
        public UInt128[]? Samples { get; set; }
        public SampleRegion[]? SelectedRegions { get; set; }
    }

    public class OldCaptureSettings
    {
        public int Frequency { get; set; }
        public int PreTriggerSamples { get; set; }
        public int PostTriggerSamples { get; set; }
        public uint[] CaptureChannels { get; set; } = new uint[0];
        public string[]? ChannelTexts { get; set; } = new string[0];
        public int TriggerType { get; set; }
        public int TriggerChannel { get; set; }
        public bool TriggerInverted { get; set; }
        public int TriggerBitCount { get; set; }
        public ushort TriggerPattern { get; set; }
        public byte CaptureMode { get; set; }
    }
}
