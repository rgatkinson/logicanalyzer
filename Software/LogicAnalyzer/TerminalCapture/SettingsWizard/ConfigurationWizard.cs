using SharedDriver;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Terminal.Gui;

namespace TerminalCapture.SettingsWizard
{
    public class ConfigurationWizard : Wizard
    {
        BasicParametersStep _basicParameters;
        TriggerTypeStep _triggerType;
        EdgeTriggerStep _edgeTrigger;
        PatternTriggerStep _patternTrigger;

        bool _back = false;
        AnalyzerDeviceInfo? _info;

        // The configuration being edited, whose channels' names, colours and Hidden flags are kept (F110)
        CaptureSession? _original;

        public bool Success { get; private set; }

        public CaptureSession? Configuration { get; private set; }

        public ConfigurationWizard(AnalyzerDeviceInfo? Info, CaptureSession? Config)
        {
            Width = 80;
            Height = 24;
            Title = "Configuration Wizard";

            _info = Info; ;
            _original = Config;

            _basicParameters = new BasicParametersStep(_info);
            _triggerType = new TriggerTypeStep();
            _edgeTrigger = new EdgeTriggerStep();
            _patternTrigger = new PatternTriggerStep();

            if (Config != null)
            {
                _basicParameters.SampleRate = Config.Frequency;
                _basicParameters.PreSamples = Config.PreTriggerSamples;
                _basicParameters.PostSamples = Config.PostTriggerSamples;
                _basicParameters.SelectedChannels = Config.CaptureChannels.Select(x => x.ChannelNumber).ToArray();

                if (Config.TriggerType == TriggerType.Edge || Config.TriggerType == TriggerType.Blast)
                {
                    _triggerType.SelectedTrigger = TriggerTypeStep.TriggerType.Edge;
                    _edgeTrigger.Channel = Config.TriggerChannel;
                    _edgeTrigger.NegativeEdge = Config.TriggerInverted;
                    _edgeTrigger.Blast = Config.TriggerType == TriggerType.Blast;

                    // Burst mode, restored as the GUI does: LoopCount is the bursts after the first (F98)
                    _edgeTrigger.Burst = Config.LoopCount > 0;
                    _edgeTrigger.Bursts = Config.LoopCount > 0 ? Config.LoopCount + 1 : 1;
                    _edgeTrigger.Measure = Config.LoopCount > 0 && Config.MeasureBursts;
                }
                else
                {
                    _triggerType.SelectedTrigger = TriggerTypeStep.TriggerType.Pattern;
                    _patternTrigger.Channel = Config.TriggerChannel;
                    _patternTrigger.Pattern = PatternToString(Config.TriggerPattern, Config.TriggerBitCount);

                    // Or a Fast configuration was saved back as Complex (F99)
                    _patternTrigger.Fast = Config.TriggerType == TriggerType.Fast;
                }
            }

            AddStep(_basicParameters);
            AddStep(_triggerType);
            AddStep(_edgeTrigger);
            AddStep(_patternTrigger);

            MovingNext += ConfigurationWizard_MovingNext;
            MovingBack += ConfigurationWizard_MovingBack;
            Finished += ConfigurationWizard_Finished;

            // A Back that moved clears the flag: only a Back that fails passes its Accept on to the default (Next) button,
            // which the flag exists to swallow; set by every Back, it swallowed the next real Next (F102)
            StepChanged += (s, e) => { _back = false; };
        }

        private void ConfigurationWizard_MovingBack(object? sender, WizardButtonEventArgs e)
        {
            _back = true;
        }

        private void ConfigurationWizard_Finished(object? sender, WizardButtonEventArgs e)
        {
            if (CurrentStep is IStepValidate oldStepValidate)
            {
                var args = new StepValidateArgs() { Sequence = new WizardStep[] { _basicParameters, _triggerType, _edgeTrigger, _patternTrigger } };
                oldStepValidate.OnValidate(args);
                e.Cancel = !args.IsValid;

                if (args.IsValid)
                {
                    Success = true;
                    Configuration = new CaptureSession()
                    {
                        Frequency = _basicParameters.SampleRate,
                        PreTriggerSamples = _basicParameters.PreSamples,
                        PostTriggerSamples = _basicParameters.PostSamples,
                        CaptureChannels = BuildChannels(_basicParameters.SelectedChannels)
                    };

                    if (_triggerType.SelectedTrigger == TriggerTypeStep.TriggerType.Edge)
                    {
                        if (_edgeTrigger.Blast)
                        {
                            Configuration.TriggerType = TriggerType.Blast;

                            // The driver takes a blast capture only at the blast frequency and with no pre-trigger samples,
                            // as the GUI sets them; the typed rate and pre-samples failed with BadParams (F96). Without
                            // device info the blast frequency is unknown, and the typed rate is kept
                            Configuration.PreTriggerSamples = 0;

                            if (_info != null)
                                Configuration.Frequency = _info.BlastFrequency;
                        }
                        else
                        {
                            Configuration.TriggerType = TriggerType.Edge;

                            // Burst mode, as the GUI sets it: the bursts after the first, edge (not blast) only (F98)
                            if (_edgeTrigger.Burst)
                            {
                                Configuration.LoopCount = _edgeTrigger.Bursts - 1;
                                Configuration.MeasureBursts = _edgeTrigger.Measure;
                            }
                        }

                        Configuration.TriggerInverted = _edgeTrigger.NegativeEdge;
                        Configuration.TriggerChannel = _edgeTrigger.Channel;
                    }
                    else
                    {
                        if(_patternTrigger.Fast)
                            Configuration.TriggerType = TriggerType.Fast;
                        else
                            Configuration.TriggerType = TriggerType.Complex;

                        Configuration.TriggerBitCount = _patternTrigger.Pattern.Length;
                        Configuration.TriggerPattern = StringToPattern(_patternTrigger.Pattern);
                        Configuration.TriggerChannel = _patternTrigger.Channel;
                    }
                }
            }
        }

        private void ConfigurationWizard_MovingNext(object? sender, WizardButtonEventArgs e)
        {
            if (_back)
            {
                _back = false;
                e.Cancel = true;
                return;

            }

            if (CurrentStep is IStepValidate oldStepValidate)
            {
                var args = new StepValidateArgs() { Sequence =new WizardStep[] { _basicParameters, _triggerType, _edgeTrigger, _patternTrigger } };
                oldStepValidate.OnValidate(args);
                e.Cancel = !args.IsValid;
            }
        }

        // The selected channels, in the edited configuration's order, keeping its channels' names, colours and Hidden
        // flags (without their samples); new channels follow, bare. Rebuilt bare from the checkboxes, a reconfigured
        // file lost them (F110)
        private AnalyzerChannel[] BuildChannels(int[] selected)
        {
            var kept = (_original?.CaptureChannels ?? []).Where(c => selected.Contains(c.ChannelNumber)).Select(c =>
            {
                var channel = c.Clone();
                channel.Samples = null;
                return channel;
            });

            var added = selected.Where(n => _original == null || !_original.CaptureChannels.Any(c => c.ChannelNumber == n)).Select(n => new AnalyzerChannel() { ChannelNumber = n });

            return kept.Concat(added).ToArray();
        }

        private ushort StringToPattern(string pattern)
        {
            ushort triggerPattern = 0;

            for (int buc = 0; buc < pattern.Length; buc++)
            {
                if (pattern[buc] == '1')
                    triggerPattern |= (UInt16)(1 << buc);
            }

            return triggerPattern;
        }

        private string PatternToString(ushort triggerPattern, int triggerBitCount)
        {
            string pattern = "";

            for (int buc = 0; buc < triggerBitCount; buc++)
                pattern += (triggerPattern & (1 << buc)) == 0 ? "0" : "1";

            return pattern;
        }

    }
}
