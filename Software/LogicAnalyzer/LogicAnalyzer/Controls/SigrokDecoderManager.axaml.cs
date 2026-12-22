using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using LogicAnalyzer.Classes;
using LogicAnalyzer.Extensions;
using LogicAnalyzer.SigrokDecoderBridge;
using SharedDriver;
using SigrokDecoderBridge;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LogicAnalyzer.Controls;

public partial class SigrokDecoderManager : UserControl
{
    private SigrokProvider? _provider;

    public BatchObservableCollection<DecoderCategory> DecoderCategories { get;  } = new BatchObservableCollection<DecoderCategory>();

    internal ObservableCollection<SigrokDecoderOptions> decoderOptions = new ObservableCollection<SigrokDecoderOptions>();

    private AnalyzerChannel[]? channels;
    private int sampleRate;

    public event EventHandler<DecodingEventArgs>? DecodingComplete;

    int optCount = 0;

    Timer? decodeTimer;

    // The decoding that is running, if any, on a thread of its own, and what cancels it. Only the UI thread uses these (F177)
    Task<Dictionary<string, SigrokAnnotation[]>?>? decodingRun;
    CancellationTokenSource? decodingCancellation;
    bool decodeAgain;

    public AnalyzerChannel[]? Channels
    {
        get { return channels; }
    }

    public void SetChannels(int SampleRate, AnalyzerChannel[]? Channels)
    {
        channels = Channels;
        sampleRate = SampleRate;
        UpdateChannels();
    }

    private void UpdateChannels()
    {
        foreach(var opt in decoderOptions)
        {
            opt.UpdateChannels(channels);
        }
    }

    public SigrokDecoderManager()
    {
        InitializeComponent();
        DataContext = this;
    }

    private void TxtFilter_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        txtFilter.Text = "";
    }

    private void TxtFilter_TextChanged(object? sender, TextChangedEventArgs e)
    {
        GenerateCategories();
    }

    public void Initialize(SigrokProvider Provider)
    {

        DecoderCategories.Clear();

        _provider = Provider;

        GenerateCategories();

    }

    private void GenerateCategories()
    {
        if(_provider == null)
            return;

        var result = new Dictionary<string, List<SigrokDecoderBase>>();

        // Ordinal, culture-independent matching: with ToLower, a Turkish locale turns 'I2C' into 'ı2c' and matches nothing (F181)
        var decoders = string.IsNullOrWhiteSpace(txtFilter.Text) ?
            _provider.Decoders :
            _provider.Decoders.Where(d =>
            d.DecoderShortName.Contains(txtFilter.Text.Trim(), StringComparison.OrdinalIgnoreCase) ||
            d.DecoderName.Contains(txtFilter.Text.Trim(), StringComparison.OrdinalIgnoreCase)
            ).ToArray();

        if (decoders == null || decoders.Length == 0)
        {
            DecoderCategories.Clear();
            return;
        }

        result["All"] = new List<SigrokDecoderBase>();

        result["All"].AddRange(decoders);

        foreach (var decoder in decoders)
        {
            foreach (var category in decoder.Categories)
            {
                if (!result.ContainsKey(category))
                    result[category] = new List<SigrokDecoderBase>();

                result[category].Add(decoder);
            }
        }

        List<DecoderCategory> finalCats = new List<DecoderCategory>();

        foreach (var cat in result.OrderBy(c => c.Key))
        {
            var category = new DecoderCategory() { Name = cat.Key };

            foreach (var decoder in cat.Value.OrderBy(d => d.DecoderShortName))
            {
                category.Decoders.Add(decoder);
            }

            finalCats.Add(category);
        }

        DecoderCategories.BeginUpdate();
        DecoderCategories.Clear();
        DecoderCategories.AddRange(finalCats);
        DecoderCategories.EndUpdate();

        if (!string.IsNullOrWhiteSpace(txtFilter.Text))
        {

            var first = tvDecoders.Items.FirstOrDefault();

            if (first == null)
                return;

            var treeViewItem = (TreeViewItem?)tvDecoders.TreeContainerFromItem(first);

            if(treeViewItem == null)
                return;

            treeViewItem.IsExpanded = true;
        }
    }

    private void Button_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var decoder = (sender as Button)?.DataContext as SigrokDecoderBase;

        if (decoder == null || _provider == null)
            return;

        AddDecoder(decoder);
    }

    private SigrokDecoderOptions AddDecoder(SigrokDecoderBase decoder)
    {
        SigrokDecoderOptions options = new SigrokDecoderOptions(this, AnalyzerColors.GetColor(optCount++));
        options.OptionsUpdated += Options_OptionsUpdated;
        options.RemoveDecoder += Options_RemoveDecoder;
        options.Decoder = decoder;
        options.UpdateChannels(channels);
        pnlControls.Children.Add(options);
        decoderOptions.Add(options);
        return options;
    }

    // The decoders in use, as a profile keeps them (U8)
    public List<ProfileDecoder> GetProfileDecoders()
    {
        var panels = decoderOptions.Where(o => o.Decoder != null).ToList();
        var result = new List<ProfileDecoder>();

        foreach (var panel in panels)
        {
            var decoder = panel.GetProfileDecoder();
            int input = panel.ParentDecoder == null ? -1 : panels.IndexOf(panel.ParentDecoder);

            decoder.Input = input < 0 ? null : input;
            result.Add(decoder);
        }

        return result;
    }

    // Replaces the decoders in use with a profile's, and decodes the capture on screen with them. Returns the ids of those
    // that are not installed, which are left out (U8)
    public List<string> SetProfileDecoders(List<ProfileDecoder> Decoders)
    {
        var missing = new List<string>();
        var panels = new List<SigrokDecoderOptions?>();

        pnlControls.Children.Clear();
        decoderOptions.Clear();
        optCount = 0;

        foreach (var saved in Decoders)
        {
            var decoder = _provider?.Decoders?.FirstOrDefault(d => d.Id == saved.DecoderId);

            if (decoder == null)
            {
                missing.Add(saved.DecoderId);
                panels.Add(null);
                continue;
            }

            var panel = AddDecoder(decoder);
            panel.SetProfileDecoder(saved);
            panels.Add(panel);
        }

        // Once every decoder is there: one may take its input from a later one
        for (int buc = 0; buc < panels.Count; buc++)
        {
            int input = Decoders[buc].Input ?? -1;

            if (panels[buc] is SigrokDecoderOptions panel && input >= 0 && input < panels.Count && panels[input] is SigrokDecoderOptions source)
                panel.SetInput(source);
        }

        EnqueueDecoding();
        return missing;
    }

    private void Options_RemoveDecoder(object? sender, EventArgs e)
    {
        var options = sender as SigrokDecoderOptions;
        
        if(options == null)
            return;

        pnlControls.Children.Remove(options);

        decoderOptions.Remove(options);

        EnqueueDecoding();
    }

    private void Options_OptionsUpdated(object? sender, System.EventArgs e)
    {
        EnqueueDecoding();
    }


    private void EnqueueDecoding()
    {
        if(_provider == null)
            return;

        // What is being decoded has changed
        decodingCancellation?.Cancel();

        if (decodeTimer == null)
        {
            decodeTimer = new Timer((o) =>
            {
                Dispatcher.UIThread.InvokeAsync(() =>
                {
                    ExecuteDecoding();
                });

            }, null, 2000, Timeout.Infinite);
        }
        else
        {
            decodeTimer.Change(2000, Timeout.Infinite);
        }
    }

    // Decodes on a thread of its own, so that the window stays usable (F177)
    private async void ExecuteDecoding()
    {
        if (_provider == null)
            return;

        // The provider decodes one thing at a time: this waits until the one before has ended
        if (decodingRun != null)
        {
            decodingCancellation?.Cancel();
            decodeAgain = true;
            return;
        }

        var provider = _provider;
        var tree = GenerateDecodingTree();

        // Channels of the run's own: an edit of the capture gives the session's channels other samples
        int rate = sampleRate;
        var runChannels = channels?.Select(c => new AnalyzerChannel { ChannelNumber = c.ChannelNumber, ChannelName = c.ChannelName, Samples = c.Samples }).ToArray();

        // Decoder errors are collected per decoder and shown, instead of silently stopping the decoding (F170)
        var errors = new List<string>();

        Dictionary<string, SigrokAnnotation[]>? decoding = null;
        bool cancelled;

        using (var cancellation = new CancellationTokenSource())
        {
            decodingCancellation = cancellation;
            decodingRun = Task.Factory.StartNew(() => provider.Execute(rate, runChannels, tree, errors, cancellation.Token),
                                                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            txtDecoding.IsVisible = true;

            try
            {
                decoding = await decodingRun;
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                errors.Add(ex.Message);
            }

            // Also if it finished before it saw that it was cancelled: its result is out of date
            cancelled = cancellation.IsCancellationRequested;
            decodingCancellation = null;
            decodingRun = null;
            txtDecoding.IsVisible = false;
        }

        // Otherwise EnqueueDecoding, which cancelled it, has set the timer for the next
        if (decodeAgain)
        {
            decodeAgain = false;
            ExecuteDecoding();
            return;
        }

        if (cancelled)
            return;

        if (errors.Count > 0)
        {
            var window = TopLevel.GetTopLevel(this) as Window;

            if (window != null)
                _ = window.ShowError("Decoder error", string.Join(Environment.NewLine, errors));
        }

        if (DecodingComplete != null)
        {
            AnnotationsGroup[]? annotations = null;

            if (decoding != null)
            {
                List<AnnotationsGroup> anList = new List<AnnotationsGroup>();

                foreach (var pair in decoding)
                {
                    if ((pair.Value?.Length ?? 0) == 0)
                        continue;

                    var opt = decoderOptions.FirstOrDefault(o => o.OptionsName == pair.Key);

                    if (opt == null)
                        continue;

                    anList.Add(new AnnotationsGroup() { GroupColor = opt.OptColor, Annotations = pair.Value });
                }

                if(anList.Count != 0)
                    annotations = anList.ToArray();
                else
                    annotations = null;
            }

            DecodingComplete(this, new DecodingEventArgs() { Annotations = annotations });
        }
    }

    // Ends decoding for good, so that Python can be shut down. False if the decoding that runs has not ended in time: it holds
    // Python's lock, and Python cannot be shut down (F177)
    public bool StopDecoding(int TimeoutMs)
    {
        _provider = null;
        decodeTimer?.Dispose();
        decodingCancellation?.Cancel();

        try
        {
            return decodingRun?.Wait(TimeoutMs) ?? true;
        }
        catch (AggregateException)
        {
            return true;
        }
    }

    private SigrokDecodingTree GenerateDecodingTree()
    {
        var tree = new SigrokDecodingTree();

        var rootItems = decoderOptions.Where(o => o.RequiresInput == false);

        foreach(var opt in rootItems)
        {
            if(opt.Decoder == null)
                continue;

            var branch = new SigrokDecodingBranch() { Name = opt.OptionsName, Decoder = opt.Decoder, Channels = opt.SelectedChannels.Where(c => c.CaptureIndex != -1).ToArray(), Options = CopyValues(opt) };

            tree.Branches.Add(branch);

            PopulateBranch(opt, branch);
        }

        return tree;
    }

    // The option controls change the panel's own values, perhaps while they are being decoded with (F177)
    private static SigrokOptionValue[] CopyValues(SigrokDecoderOptions opt)
    {
        return opt.Values.Select(v => new SigrokOptionValue { OptionIndex = v.OptionIndex, Value = v.Value }).ToArray();
    }

    private void PopulateBranch(SigrokDecoderOptions opt, SigrokDecodingBranch branch)
    {
        var children = decoderOptions.Where(o => o.RequiresInput && o.ParentDecoder == opt);

        foreach (var child in children)
        {
            if (child.Decoder == null)
                continue;

            // Channels mapped to '<- None ->' (capture index -1) are dropped, as for a root decoder: kept, the decoder read
            // Captures[-1]
            var childBranch = new SigrokDecodingBranch() { Name = child.OptionsName, Decoder = child.Decoder, Channels = child.SelectedChannels.Where(c => c.CaptureIndex != -1).ToArray(), Options = CopyValues(child) };

            branch.Children.Add(childBranch);

            PopulateBranch(child, childBranch);
        }
    }

    public class DecodingEventArgs : EventArgs
    {
        public IEnumerable<AnnotationsGroup>? Annotations { get; set; }
    }
}