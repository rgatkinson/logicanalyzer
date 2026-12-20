using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace SharedDriver
{

    public class CaptureSession
    {
        public int Frequency { get; set; }
        public int PreTriggerSamples { get; set; }
        public int PostTriggerSamples { get; set; }
        public int TotalSamples
        {
            get
            {
                return PostTriggerSamples * (LoopCount + 1) + PreTriggerSamples;
            }
        }
        public int LoopCount { get; set; }
        public bool MeasureBursts { get; set; }
        public AnalyzerChannel[] CaptureChannels { get; set; } = [];
        public BurstInfo[]? Bursts { get; set; }
        public TriggerType TriggerType { get; set; }
        public int TriggerChannel { get; set; }
        public bool TriggerInverted { get; set; }
        public int TriggerBitCount { get; set; }
        public ushort TriggerPattern { get; set; }

        // A history capture (the BREADBOX firmware's Breadbox extensions, protocol 3; plan, I16): the Edge, Complex or
        // Fast trigger, sampled from arming at up to LogicAnalyzerDriver.GetHistoryMaxFrequency (the blast rate with
        // channels 1-14 only, otherwise half that), with pre-trigger samples, the device finding the trigger in the
        // data. See LogicAnalyzerDriver.SupportsHistory
        public bool History { get; set; }

        public CaptureSession Clone()
        {
            var newInst = (CaptureSession)MemberwiseClone();
            for (int i = 0; i < CaptureChannels.Length; i++)
            {
                newInst.CaptureChannels[i] = CaptureChannels[i].Clone();
            }
            return newInst;
        }

        public CaptureSession CloneSettings()
        {
            var newInst = (CaptureSession)MemberwiseClone();
            for (int i = 0; i < CaptureChannels.Length; i++)
            {
                newInst.CaptureChannels[i] = CaptureChannels[i].Clone();
                newInst.CaptureChannels[i].Samples = null;
            }
            return newInst;
        }
    }

    public enum TriggerType
    {
        Edge,
        Complex,
        Fast,
        Blast
    }
}
