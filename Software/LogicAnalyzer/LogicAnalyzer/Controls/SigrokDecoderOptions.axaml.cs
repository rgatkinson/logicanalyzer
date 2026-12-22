using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Threading;
using LogicAnalyzer.Classes;
using MsBox.Avalonia.Base;
using SharedDriver;
using SigrokDecoderBridge;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;

namespace LogicAnalyzer.Controls;

public partial class SigrokDecoderOptions : UserControl
{
    private SigrokDecoderBase? decoder;
    public SigrokDecoderBase? Decoder 
    {
        get => decoder;
        set
        {
            decoder = value;
            CreateOptions();
        }
    }

    private SigrokDecoderManager? manager;

    public event EventHandler? RemoveDecoder;
    public event EventHandler? OptionsUpdated;

    public ObservableCollection<AnalyzerChannel> Channels { get; } = new ObservableCollection<AnalyzerChannel>();
    List<ComboBox> channelSelectors = new List<ComboBox>();

    // The control of each option, by the option's index
    Dictionary<int, Control> optionControls = new Dictionary<int, Control>();

    // Channel numbers a loaded profile gives to signals, by signal index, until a capture has those channels (U8)
    Dictionary<int, int> pendingChannels = new Dictionary<int, int>();
    bool updatingChannels = false;

    Dictionary<int, SigrokSelectedChannel> selectedChannels = new Dictionary<int, SigrokSelectedChannel>();
    public IEnumerable<SigrokSelectedChannel> SelectedChannels { get { return selectedChannels.Values; } }

    Dictionary<int, SigrokOptionValue> values = new Dictionary<int, SigrokOptionValue>();
    public IEnumerable<SigrokOptionValue> Values { get { return values.Values; } }

    ObservableCollection<CBOption>? sourceOptions;
    ComboBox? cbInputs;

    public int DecoderIndex { get; private set; }

    public string OptionsName { get; private set; } = "";

    public bool RequiresInput { get; private set; }

    public SigrokDecoderOptions? ParentDecoder { get; private set; }

    public Color OptColor { get; set; } = AnalyzerColors.GetColor(0);

    private void CreateOptions()
    {
        channelSelectors.Clear();
        optionControls.Clear();
        pendingChannels.Clear();
        pnlOptions.Children.Clear();

        selectedChannels.Clear();
        values.Clear();

        if (decoder == null)
            return;

        var same = manager?.decoderOptions.Where(o => o.decoder?.Id == decoder.Id).ToArray();

        if(same != null && same.Length > 0)
            DecoderIndex = same.Select(decoder => decoder.DecoderIndex).Max() + 1;
        
        if(DecoderIndex == 0)
            OptionsName = $"{decoder.DecoderShortName}";
        else
            OptionsName = $"{decoder.DecoderShortName} ({DecoderIndex})";

        txtDecoder.Text = OptionsName;

        bool hasContent = false;

        var signals = decoder?.Channels;
        var options = decoder?.Options;
        var inputs = decoder?.Inputs;
        var outputs = decoder?.Outputs;

        //For now, assume single input
        if (inputs != null && inputs.Length > 0 && inputs[0] != "logic")
        {
            RequiresInput = true;

            Grid gridInputs = new Grid();
            gridInputs.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
            gridInputs.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top;
            gridInputs.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            gridInputs.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(100, GridUnitType.Pixel) });
            gridInputs.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Star });
            gridInputs.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            TextBlock txtInputs = new TextBlock();
            Grid.SetColumnSpan(txtInputs, 2);
            txtInputs.Text = "Inputs";
            txtInputs.Margin = new Thickness(0, 0, 0, 10);

            gridInputs.Children.Add(txtInputs);

            gridInputs.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            TextBlock txtInput = new TextBlock();
            txtInput.Text = inputs[0];
            txtInput.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center;

            cbInputs = new ComboBox();
            cbInputs.SelectedIndex = 0;
            cbInputs.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
            cbInputs.SelectionChanged += (o, e) =>
                {
                    var selected = cbInputs.SelectedItem as CBOption;

                    if (selected == null)
                        ParentDecoder = null;
                    else
                        ParentDecoder = selected.Options;

                    OptionsUpdated?.Invoke(this, EventArgs.Empty);
                };

            cbInputs.Margin = new Thickness(0, 0, 0, 5);

            gridInputs.Children.Add(txtInput);
            gridInputs.Children.Add(cbInputs);

            Grid.SetRow(txtInput, 1);
            Grid.SetColumn(txtInput, 0);
            Grid.SetRow(cbInputs, 1);
            Grid.SetColumn(cbInputs, 1);

            sourceOptions = new ObservableCollection<CBOption>();
            cbInputs.ItemsSource = sourceOptions;
            GenerateSources();

            pnlOptions.Children.Add(gridInputs);

            hasContent = true;
        }

        if (signals != null && signals.Length > 0)
        {
            if (hasContent)
            {
                Separator sep = new Separator();
                sep.Margin = new Thickness(0, 10, 0, 10);
                pnlOptions.Children.Add(sep);
            }

            Grid gridChannels = new Grid();
            gridChannels.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
            gridChannels.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top;
            gridChannels.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            gridChannels.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(100, GridUnitType.Pixel) });
            gridChannels.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Star });
            gridChannels.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            TextBlock txtChannels = new TextBlock();
            Grid.SetColumnSpan(txtChannels, 2);
            txtChannels.Text = "Channels";
            txtChannels.Margin = new Thickness(0, 0, 0, 10);

            gridChannels.Children.Add(txtChannels);

            int row = 1;

            foreach (var signal in signals)
            {
                gridChannels.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                TextBlock txtSignal = new TextBlock();
                txtSignal.Text = signal.Name;
                txtSignal.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center;

                if (signal.Required)
                    txtSignal.Foreground = new SolidColorBrush(Colors.PaleVioletRed);
                else
                    txtSignal.Foreground = new SolidColorBrush(Colors.LimeGreen);

                ComboBox cbChannel = new ComboBox();
                cbChannel.ItemsSource = Channels;
                cbChannel.SelectedIndex = 0;
                cbChannel.Tag = signal;
                cbChannel.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
                cbChannel.SelectionChanged += (o, e) =>
                {
                    var selectedChannel = cbChannel.SelectedItem as AnalyzerChannel;
                    if (selectedChannel == null)
                        return;

                    // A channel chosen by hand replaces the profile's
                    if (!updatingChannels)
                        pendingChannels.Remove(signal.Index);

                    selectedChannels[signal.Index] = new SigrokSelectedChannel { SigrokIndex = signal.Index, CaptureIndex = Channels.IndexOf(selectedChannel) - 1 };

                    OptionsUpdated?.Invoke(this, EventArgs.Empty);
                };

                cbChannel.Margin = new Thickness(0, 0, 0, 5);
                channelSelectors.Add(cbChannel);

                gridChannels.Children.Add(txtSignal);
                gridChannels.Children.Add(cbChannel);

                Grid.SetRow(txtSignal, row);
                Grid.SetColumn(txtSignal, 0);
                Grid.SetRow(cbChannel, row);
                Grid.SetColumn(cbChannel, 1);

                row++;
            }

            pnlOptions.Children.Add(gridChannels);

            hasContent = true;
        }

        

        

        if (options != null && options.Length > 0)
        {

            if (hasContent)
            {
                Separator sep = new Separator();
                sep.Margin = new Thickness(0, 10, 0, 10);
                pnlOptions.Children.Add(sep);
            }

            Grid gridOptions = new Grid();
            gridOptions.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
            gridOptions.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top;
            gridOptions.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            gridOptions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(100, GridUnitType.Pixel) });
            gridOptions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Star });
            gridOptions.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            TextBlock txtOptions = new TextBlock();
            Grid.SetColumnSpan(txtOptions, 2);
            txtOptions.Text = "Options";
            txtOptions.Margin = new Thickness(0, 10, 0, 5);

            gridOptions.Children.Add(txtOptions);

            int row = 1;
            int idx = 0;
            
            foreach (var option in options)
            {

                SigrokOptionValue optValue = new SigrokOptionValue { OptionIndex = option.Index, Value = option.DefaultValue };

                values[optValue.OptionIndex] = optValue;

                gridOptions.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                gridOptions.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                TextBlock txtOption = new TextBlock();
                txtOption.Text = option.Caption;
                txtOption.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center;
                txtOption.Margin = new Thickness(0, 10, 0, 0);

                Control? optControl = null;
                switch (option.OptionType)
                {
                    case SigrokOptionType.Boolean:

                        var ck = new CheckBox { IsVisible = true, Name = $"Check_Index{idx++}", Content = option.CheckCaption, Margin = new Thickness(0, 10, 0, 0) };

                        if (option.DefaultValue != null)
                        {
                            ck.IsChecked = (bool)option.DefaultValue;
                        }

                        ck.IsCheckedChanged += (o, e) =>
                        {
                            optValue.Value = ck.IsChecked ?? false;
                            OptionsUpdated?.Invoke(this, EventArgs.Empty);
                        };

                        optControl = ck;

                        break;

                    case SigrokOptionType.String:

                        var tb = new TextBox { IsVisible = true, Name = $"Text_Index{idx++}", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch, Margin = new Thickness(0, 10, 0, 0) };

                        if (option.DefaultValue != null)
                        {
                            tb.Text = option.DefaultValue.ToString();
                        }

                        tb.TextChanged += (o, e) =>
                        {
                            optValue.Value = tb.Text;
                            OptionsUpdated?.Invoke(this, EventArgs.Empty);
                        };

                        optControl = tb;
                        
                        break;

                    case SigrokOptionType.Integer:
                    case SigrokOptionType.Double:

                        var nud = new NumericUpDown { IsVisible = true, Name = $"Numeric_Index{idx++}", Minimum = (decimal)option.MinimumValue, Maximum = (decimal)option.MaximumValue, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch, Margin = new Thickness(0, 10, 0, 0), Value = Math.Max((decimal)option.MinimumValue, 0) };

                        // "0.00" rounded floats to two decimals (2.048 became 2.05), and integers accepted fractions that
                        // were then truncated: show floats in full, and parse integers as integers only (F179)
                        if (option.OptionType == SigrokOptionType.Double)
                            nud.FormatString = "G";
                        else
                        {
                            nud.FormatString = "0";
                            nud.ParsingNumberStyle = System.Globalization.NumberStyles.Integer;
                        }

                        if (option.DefaultValue != null)
                        {
                            nud.Value = Convert.ToDecimal(option.DefaultValue);
                        }

                        nud.ValueChanged += (o, e) =>
                        {
                            // A cleared box has no value, and the casts threw on it: the option keeps its last value until a
                            // number is entered
                            if (nud.Value == null)
                                return;

                            optValue.Value = option.OptionType == SigrokOptionType.Integer ? (object)(int)nud.Value : (object)(double)nud.Value;
                            OptionsUpdated?.Invoke(this, EventArgs.Empty);
                        };

                        optControl = nud;
                        
                        break;

                    case SigrokOptionType.List:

                        var list = new ComboBox { IsVisible = true, Name = $"List_Index{idx++}", ItemsSource = option.ListValues, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch, Margin = new Thickness(0, 10, 0, 0) };

                        if (option.DefaultValue != null && option.ListValues != null)
                        {
                            list.SelectedIndex = Array.IndexOf(option.ListValues, option.DefaultValue);
                        }

                        list.SelectionChanged += (o, e) =>
                        {
                            optValue.Value = list.SelectedItem?.ToString();
                            OptionsUpdated?.Invoke(this, EventArgs.Empty);
                        };

                        optControl = list;
                        
                        break;


                }


                if (optControl == null)
                    continue;

                optControl.Tag = option;
                optionControls[option.Index] = optControl;

                gridOptions.Children.Add(txtOption);
                gridOptions.Children.Add(optControl);

                optControl.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;

                Grid.SetRow(txtOption, row++);
                Grid.SetColumnSpan(txtOption, 2);
                Grid.SetRow(optControl, row++);
                Grid.SetColumnSpan(optControl, 2);

            }

            pnlOptions.Children.Add(gridOptions);

            hasContent = true;
        }

        

        if ((inputs != null && inputs.Length > 0) || (outputs != null && outputs.Length > 0))
        {
            if (hasContent)
            {
                Separator sep = new Separator();
                sep.Margin = new Thickness(0, 10, 0, 10);
                pnlOptions.Children.Add(sep);
            }

            Grid gridInfo = new Grid();
            gridInfo.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
            gridInfo.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top;
            gridInfo.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            gridInfo.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(100, GridUnitType.Pixel) });
            gridInfo.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Star });
            gridInfo.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            TextBlock txtInfo = new TextBlock();
            Grid.SetColumnSpan(txtInfo, 2);
            txtInfo.Text = "Info";
            txtInfo.Margin = new Thickness(0, 0, 0, 10);

            gridInfo.Children.Add(txtInfo);

            int row = 1;

            if(inputs != null && inputs.Length > 0)
            {
                gridInfo.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                TextBlock txtInputs = new TextBlock();
                txtInputs.Text = "Inputs:";
                txtInputs.Margin = new Thickness(0, 0, 0, 5);
                Grid.SetRow(txtInputs, row);

                gridInfo.Children.Add(txtInputs);

                TextBlock txtInput = new TextBlock();
                txtInput.Text = string.Join(", ", inputs);

                gridInfo.Children.Add(txtInput);

                Grid.SetRow(txtInput, row++);
                Grid.SetColumn(txtInput, 1);
            }

            if (outputs != null && outputs.Length > 0)
            {
                gridInfo.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                TextBlock txtOutputs = new TextBlock();
                Grid.SetColumnSpan(txtOutputs, 2);
                txtOutputs.Text = "Outputs:";
                txtOutputs.Margin = new Thickness(0, 0, 0, 5);
                Grid.SetRow(txtOutputs, row);

                gridInfo.Children.Add(txtOutputs);

                TextBlock txtOutput = new TextBlock();
                txtOutput.Text = string.Join(", ", outputs);

                gridInfo.Children.Add(txtOutput);

                Grid.SetRow(txtOutput, row++);
                Grid.SetColumn(txtOutput, 1);
            }

            pnlOptions.Children.Add(gridInfo);

            hasContent = true;
        }

        OptionsUpdated?.Invoke(this, EventArgs.Empty);
    }

    public SigrokDecoderOptions(SigrokDecoderManager Manager, Color OptionColor) : this()
    {
        manager = Manager;
        manager.decoderOptions.CollectionChanged += DecoderOptions_CollectionChanged;
        OptColor = OptionColor;
        elColor.Fill = GraphicObjectsCache.GetBrush(OptionColor);
    }

    private void DecoderOptions_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // A panel removed from the manager stops listening, instead of rebuilding its sources forever (F182)
        if (manager != null && (e.Action == NotifyCollectionChangedAction.Remove || e.Action == NotifyCollectionChangedAction.Reset) && !manager.decoderOptions.Contains(this))
        {
            manager.decoderOptions.CollectionChanged -= DecoderOptions_CollectionChanged;
            return;
        }

        GenerateSources();
    }

    private void GenerateSources()
    {
        if (sourceOptions != null && cbInputs != null)
        {
            var selectedItem = cbInputs.SelectedItem as CBOption;
            var requiredInput = decoder?.Inputs?[0];

            if (requiredInput == null)
                return;

            sourceOptions.Clear();

            var sources = manager?.decoderOptions.Where(o => o.decoder?.Outputs?.Contains(requiredInput) == true && o != this).ToArray();

            if (sources != null)
            {
                foreach (var source in sources)
                {
                    sourceOptions.Add(new CBOption { Options = source });
                }

                if (selectedItem != null)
                {
                    var sel = sourceOptions.FirstOrDefault(o => o.Options == selectedItem.Options);
                    if (sel != null)
                        cbInputs.SelectedItem = sel;
                }
            }

        }
    }

    public SigrokDecoderOptions()
    {
        InitializeComponent();
        DataContext = this;
        Channels.Add(new AnalyzerChannel { ChannelNumber = -1, ChannelName = "<- None ->" });
    }
    
    private void ButtonRemove_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if(RemoveDecoder != null)
        {
            RemoveDecoder(this, EventArgs.Empty);
        }
    }

    public void UpdateChannels(IEnumerable<AnalyzerChannel>? Channels)
    {
        // Remember each mapping by channel number, not by position in the list: a capture with a different channel
        // set puts a different channel at the same position (F180)
        var selectedNumbers = selectedChannels.Values
            .Where(s => s.CaptureIndex >= 0 && s.CaptureIndex + 1 < this.Channels.Count)
            .ToDictionary(s => s.SigrokIndex, s => this.Channels[s.CaptureIndex + 1].ChannelNumber);

        updatingChannels = true;

        this.Channels.Clear();
        this.Channels.Add(new AnalyzerChannel { ChannelNumber = -1, ChannelName = "<- None ->" });

        var selected = selectedChannels.Values.ToArray();
        selectedChannels.Clear();

        if (Channels != null)
        {
            foreach (var channel in Channels)
            {
                this.Channels.Add(channel);
            }

            var newChannels = Channels.ToList();

            foreach (var sel in selected)
            {
                if (!selectedNumbers.TryGetValue(sel.SigrokIndex, out var channelNumber))
                    continue;

                int captureIndex = newChannels.FindIndex(c => c.ChannelNumber == channelNumber);

                if (captureIndex >= 0)
                {
                    selectedChannels[sel.SigrokIndex] = new SigrokSelectedChannel { SigrokIndex = sel.SigrokIndex, CaptureIndex = captureIndex };
                    channelSelectors[sel.SigrokIndex].SelectedIndex = captureIndex + 1;
                    continue;
                }
            }

        }

        // Clearing the list left unmapped selectors blank; show '<- None ->' as a new panel does (F182)
        for (int buc = 0; buc < channelSelectors.Count; buc++)
        {
            if (!selectedChannels.ContainsKey(buc))
            {
                channelSelectors[buc].SelectedIndex = 0;
                // The selection handler records '<- None ->' as capture index -1; leave the signal unmapped, as before
                selectedChannels.Remove(buc);
            }
        }

        ApplyPendingChannels();
        updatingChannels = false;

        OptionsUpdated?.Invoke(this, EventArgs.Empty);
    }

    // Selects the channels a profile gives to the signals, those that the capture has. The others are shown as not captured,
    // and are selected when a capture has them (U8)
    private void ApplyPendingChannels()
    {
        foreach (var pending in pendingChannels.ToArray())
        {
            var selector = channelSelectors.FirstOrDefault(c => c.Tag is SigrokChannel signal && signal.Index == pending.Key);

            if (selector == null)
            {
                pendingChannels.Remove(pending.Key);
                continue;
            }

            var channel = this.Channels.FirstOrDefault(c => c.ChannelNumber == pending.Value);

            if (channel != null)
            {
                selector.SelectedItem = channel;
                pendingChannels.Remove(pending.Key);
            }
            else
            {
                selector.PlaceholderText = $"Channel {pending.Value + 1} (not captured)";
                selector.SelectedIndex = -1;
                selectedChannels.Remove(pending.Key);
            }
        }
    }

    // This decoder as a profile keeps it, without its input, which the manager knows (U8)
    public ProfileDecoder GetProfileDecoder()
    {
        if (decoder == null)
            throw new InvalidOperationException("The panel has no decoder.");

        var profile = new ProfileDecoder { DecoderId = decoder.Id };

        foreach (var option in decoder.Options ?? [])
            if (values.TryGetValue(option.Index, out var value))
                profile.Options.Add(new ProfileDecoderOption { Id = option.Id, Value = value.Value });

        foreach (var signal in decoder.Channels ?? [])
        {
            if (pendingChannels.TryGetValue(signal.Index, out var number))
                profile.Channels.Add(new ProfileDecoderChannel { Id = signal.Id, ChannelNumber = number });
            else if (selectedChannels.TryGetValue(signal.Index, out var selected) && selected.CaptureIndex >= 0 && selected.CaptureIndex + 1 < this.Channels.Count)
                profile.Channels.Add(new ProfileDecoderChannel { Id = signal.Id, ChannelNumber = this.Channels[selected.CaptureIndex + 1].ChannelNumber });
        }

        return profile;
    }

    // Sets the options and channels a profile has for this decoder. An option it does not have any more, or whose value it
    // cannot take, keeps its default (U8)
    public void SetProfileDecoder(ProfileDecoder Profile)
    {
        foreach (var saved in Profile.Options)
        {
            var option = decoder?.Options?.FirstOrDefault(o => o.Id == saved.Id);

            if (option == null || saved.Value == null || !optionControls.TryGetValue(option.Index, out var control))
                continue;

            try
            {
                // The controls' handlers record the values, with the types the decoder expects: the file's integers come
                // back as long
                switch (control)
                {
                    case CheckBox check:
                        check.IsChecked = Convert.ToBoolean(saved.Value);
                        break;

                    case TextBox text:
                        text.Text = saved.Value.ToString();
                        break;

                    case NumericUpDown number:
                        number.Value = Math.Clamp(Convert.ToDecimal(saved.Value), number.Minimum, number.Maximum);
                        break;

                    case ComboBox list:
                        int index = Array.IndexOf(option.ListValues ?? [], saved.Value.ToString());

                        if (index >= 0)
                            list.SelectedIndex = index;

                        break;
                }
            }
            catch (Exception ex) when (ex is FormatException || ex is InvalidCastException || ex is OverflowException) { }
        }

        foreach (var saved in Profile.Channels)
        {
            var signal = decoder?.Channels?.FirstOrDefault(c => c.Id == saved.Id);

            if (signal != null)
                pendingChannels[signal.Index] = saved.ChannelNumber;
        }

        updatingChannels = true;
        ApplyPendingChannels();
        updatingChannels = false;
    }

    // Selects the decoder this one takes its input from (U8)
    public void SetInput(SigrokDecoderOptions Input)
    {
        var source = sourceOptions?.FirstOrDefault(o => o.Options == Input);

        if (source != null && cbInputs != null)
            cbInputs.SelectedItem = source;
    }

    class CBOption
    {
        public SigrokDecoderOptions Options { get; set; }

        public override string ToString()
        {
            return Options?.OptionsName ?? "";
        }
    }
}