using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using LogicAnalyzer.Classes;
using LogicAnalyzer.Controls;
using LogicAnalyzer.Dialogs;
using LogicAnalyzer.Extensions;
using LogicAnalyzer.Interfaces;
using MsBox.Avalonia;
using MsBox.Avalonia.Dto;
using MsBox.Avalonia.Models;
using Newtonsoft.Json;
using SharedDriver;
using SigrokDecoderBridge;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Ports;
using System.Linq;
using System.Net.WebSockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using static System.Net.Mime.MediaTypeNames;

namespace LogicAnalyzer
{
    public partial class MainWindow : PersistableWindowBase
    {
        // The connected device, or null
        AnalyzerDriverBase? driver;
        CaptureSession session;

        // The emulator that File > New and Open use for their documents' limits and sample generation, kept apart from the
        // connected device: they replaced the device's driver with it, so the device stayed connected but unusable, with its
        // port held, Capture failing, and the button closing the emulator instead (F135)
        readonly EmulatedAnalyzerDriver emulator = new EmulatedAnalyzerDriver(5);

        // The device that captured the current session, or null if the session came from New or Open (F135)
        AnalyzerDriverBase? sessionDevice;

        SigrokProvider? decoderProvider;
        public static MainWindow? Instance { get; private set; }

        // The copied samples by channel number, materialised: a lazy query pasted whatever the arrays held at paste time (after
        // a Cut, the samples that followed it), and pasting by position put data on the wrong channels. Cleared when the session
        // changes (F119)
        Dictionary<int, byte[]>? copiedSamples;

        // The session's settings as it was captured or loaded, for Repeat: edits rewrite the session's pre- and post-trigger
        // counts and loop count, and Repeat captured with the edited ones (F140)
        CaptureSession? repeatSettings;

        // What the device said of the current session's capture that its user should know: fill among the pre-trigger samples,
        // which edits remove, and samples lost (U7). Null for none
        string? fillNote;
        string? lossNote;

        // The window's title without a file's name (U9)
        readonly string baseTitle;

        ProfilesSet profiles = new ProfilesSet();

        MenuItem? mnuRepeatAnalysis;

        AnalysisSettings? analysisSettings;

        //bool preserveSamples = false;
        Timer tmrPower;
        Timer tmrHideSamples;

        List<ISampleDisplay> sampleDisplays = new List<ISampleDisplay>();
        List<IRegionDisplay> regionDisplays = new List<IRegionDisplay>();
        List<IMarkerDisplay> markerDisplays = new List<IMarkerDisplay>();

        List<KnownDevice> knownDevices = new List<KnownDevice>();
        KnownDevice? currentKnownDevice = null;

        public MainWindow()
        {
            Instance = this;
            InitializeComponent();
            baseTitle = Title ?? "LogicAnalyzer";
            btnRefresh.Click += btnRefresh_Click;
            btnOpenClose.Click += btnOpenClose_Click;
            btnRepeat.Click += btnRepeat_Click;
            btnCapture.Click += btnCapture_Click;
            btnAbort.Click += btnAbort_Click;

            sampleMarker.RegionCreated += sampleMarker_RegionCreated;
            sampleMarker.RegionDeleted += sampleMarker_RegionDeleted;
            sampleMarker.UserMarkerSelected += SampleMarker_UserMarkerSelected;

            sampleMarker.MeasureSamples += SampleMarker_MeasureSamples;
            sampleMarker.ShiftSamples += SampleMarker_ShiftSamples;
            sampleMarker.SamplesCutted += SampleMarker_SamplesCutted;
            sampleMarker.SamplesCopied += SampleMarker_SamplesCopied;
            sampleMarker.SamplesPasted += SampleMarker_SamplesPasted;
            sampleMarker.SamplesInserted += SampleMarker_SamplesInserted;
            sampleMarker.SamplesDeleted += SampleMarker_SamplesDeleted;

            samplePreviewer.PinnedChanged += SamplePreviewer_PinnedChanged;

            sampleViewer.PointerWheelChanged += SampleViewer_PointerWheelChanged;
            tkInScreen.PointerWheelChanged += TkInScreen_PointerWheelChanged;
            scrSamplePos.PointerWheelChanged += ScrSamplePos_PointerWheelChanged;
            samplePreviewer.PointerWheelChanged += ScrSamplePos_PointerWheelChanged;

            lblInfo.PointerPressed += LblInfo_PointerPressed;
            lblBootloader.PointerPressed += LblBootloader_PointerPressed;
            lblForget.PointerPressed += LblForget_PointerPressed;

            channelViewer.ChannelClick += ChannelViewer_ChannelClick;
            channelViewer.ChannelVisibilityChanged += ChannelViewer_ChannelVisibilityChanged;
            tkInScreen.PropertyChanged += tkInScreen_ValueChanged;
            scrSamplePos.Scroll += scrSamplePos_ValueChanged;
            scrSamplePos.PointerEntered += ScrSamplePos_PointerEnter;
            scrSamplePos.PointerExited += ScrSamplePos_PointerLeave;
            mnuNew.Click += MnuNew_Click;
            mnuOpen.Click += mnuOpen_Click;
            mnuSave.Click += mnuSave_Click;
            mnuExit.Click += MnuExit_Click;
            mnuExport.Click += MnuExport_Click;
            mnuNetSettings.Click += MnuNetSettings_Click;
            mnuDocs.Click += MnuDocs_Click;
            mnuAbout.Click += MnuAbout_Click;
            AddHandler(InputElement.KeyDownEvent, MainWindow_KeyDown, handledEventsToo: true);

            tmrPower = new Timer((o) =>
            {
                Dispatcher.UIThread.InvokeAsync(() =>
                {
                    GetPowerStatus();

                    // The timer is one-shot: re-armed here, the readout follows the device while idle (F158)
                    if (driver != null && driver.IsNetwork)
                        tmrPower.Change(30000, Timeout.Infinite);
                });
            });

            tmrHideSamples = new Timer((o) =>
            {
                Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if(!samplePreviewer.Pinned)
                        samplePreviewer.IsVisible = false;
                });
            });

            this.Closed += (o, e) =>
            {
                // The device is closed with the window: an armed capture was left running, and over USB the next connection
                // then met the firmware still capturing. Dispose cancels an armed capture before closing the connection (F112)
                if (driver != null)
                {
                    driver.Dispose();
                    driver = null;
                }

                // Python is shut down only once no decoding uses it (F177); otherwise it ends with the program
                if(decoderProvider != null && sgManager.StopDecoding(5000))
                    decoderProvider.Dispose();
            };

            sampleDisplays.Add(sampleViewer);
            sampleDisplays.Add(samplePreviewer);
            sampleDisplays.Add(annotationsViewer);
            sampleDisplays.Add(sampleMarker);

            markerDisplays.Add(sampleViewer);
            markerDisplays.Add(annotationsViewer);

            regionDisplays.Add(sampleViewer);
            regionDisplays.Add(sampleMarker);
            regionDisplays.Add(annotationsViewer);

            // Loaded before the window can be used: on a background task, nothing ordered the load against a connection
            // reading or adding to the list (F163)
            LoadKnownDevices();
            profiles = AppSettingsManager.GetSettings<ProfilesSet>(ProfilesSet.FileName) ?? new ProfilesSet();
            UpdateProfilesMenu();

            RefreshPorts();
            try
            {
                decoderProvider = new SigrokProvider();
                sgManager.Initialize(decoderProvider);
                sgManager.DecodingComplete += SgManager_DecodingComplete;
            }
            catch
            {
                _ = this.ShowError("Error loading decoders.", "Cannot load Sigrok decoders. Make sure Python is installed on your computer. If, despite being installed, you still have problems, you can specify the path to the Python library in \"python.cfg\".");
            }
        }

        #region Profiles (U8)

        private void UpdateProfilesMenu()
        {
            mnuProfiles.Items.Clear();

            var mnuSaveProfile = new MenuItem { Header = "Save current settings as a profile..." };
            mnuSaveProfile.Click += MnuSaveProfile_Click;
            mnuProfiles.Items.Add(mnuSaveProfile);

            if (profiles.Profiles.Count > 0)
                mnuProfiles.Items.Add(new Separator());

            foreach (var profile in profiles.Profiles)
            {
                // In a TextBlock: a menu item's own text takes an underscore as an access key
                var mnuProfile = new MenuItem { Header = new TextBlock { Text = profile.Name } };

                var mnuLoad = new MenuItem { Header = "Load" };
                mnuLoad.Click += async (o, e) => await LoadProfile(profile);
                mnuProfile.Items.Add(mnuLoad);

                var mnuDelete = new MenuItem { Header = "Delete" };
                mnuDelete.Click += async (o, e) => await DeleteProfile(profile);
                mnuProfile.Items.Add(mnuDelete);

                mnuProfiles.Items.Add(mnuProfile);
            }
        }

        private async Task PersistProfiles()
        {
            UpdateProfilesMenu();

            if (!AppSettingsManager.PersistSettings(ProfilesSet.FileName, profiles))
                await this.ShowError("Profiles", "The profiles could not be written to the settings folder: the change lasts until the application closes.");
        }

        private async void MnuSaveProfile_Click(object? sender, RoutedEventArgs e)
        {
            var box = MessageBoxManager.GetMessageBoxCustom(new MessageBoxCustomParams
            {
                ButtonDefinitions = new List<ButtonDefinition>
                {
                    new ButtonDefinition { Name = "Save", IsDefault = true },
                    new ButtonDefinition { Name = "Cancel", IsCancel = true }
                },
                InputParams = new InputParams { Label = "Name:", Multiline = false },
                ContentTitle = "Save profile",
                ContentMessage = session == null ?
                    "The profile will hold the decoders only: there is no capture to take the settings from." :
                    "The profile will hold the current capture's settings and channels, and the decoders.",
                Width = 420,
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            });

            if (await box.ShowWindowDialogAsync(this) != "Save" || string.IsNullOrWhiteSpace(box.InputValue))
                return;

            string name = box.InputValue.Trim();
            var existing = profiles.Profiles.FirstOrDefault(p => p.Name == name);

            if (existing != null && !await this.ShowConfirm("Save profile", $"There is already a profile \"{name}\". Do you want to replace it?"))
                return;

            var settings = session == null ? null : GetSessionSettings();

            if (settings != null)
                settings.Bursts = null;

            var profile = new Profile
            {
                Name = name,
                DriverType = (sessionDevice ?? driver)?.DriverType ?? AnalyzerDriverType.Serial,
                CaptureSettings = settings,
                Decoders = sgManager.GetProfileDecoders()
            };

            if (existing != null)
                profiles.Profiles[profiles.Profiles.IndexOf(existing)] = profile;
            else
                profiles.Profiles.Add(profile);

            await PersistProfiles();
        }

        // The capture settings become those the capture dialog opens with, and the decoders replace those in use. The capture
        // on screen stays, decoded with them where it has their channels
        private async Task LoadProfile(Profile profile)
        {
            var problems = new List<string>();

            if (profile.CaptureSettings != null)
            {
                var driverType = driver?.DriverType ?? profile.DriverType;

                if (!AppSettingsManager.PersistSettings($"cpSettings{driverType}.json", profile.CaptureSettings.CloneSettings()))
                    problems.Add("Its capture settings could not be written to the settings folder, so the capture dialog will not have them.");
            }

            var missing = sgManager.SetProfileDecoders(profile.Decoders);

            if (missing.Count > 0)
                problems.Add($"These decoders are not available: {string.Join(", ", missing)}.");

            if (problems.Count > 0)
                await this.ShowError("Load profile", string.Join(Environment.NewLine, problems));
        }

        private async Task DeleteProfile(Profile profile)
        {
            if (!await this.ShowConfirm("Delete profile", $"Are you sure you want to delete the profile \"{profile.Name}\"?"))
                return;

            profiles.Profiles.Remove(profile);
            await PersistProfiles();
        }

        #endregion

        private async void LblForget_PointerPressed(object? sender, PointerPressedEventArgs e)
        {
            // Not during a capture: closing the device then left the units armed and the capture controls disabled (F144)
            if (driver != null && driver.IsCapturing)
            {
                await this.ShowError("Forget device", "Stop the capture before forgetting the device.");
                return;
            }

            if(currentKnownDevice != null)
            {

                // Checked again after the confirmation, as the state can change while it is open (F144)
                if (await this.ShowConfirm("Forget device", "Are you sure you want to forget this device?") && currentKnownDevice != null && !(driver?.IsCapturing ?? false))
                {

                    knownDevices.Remove(currentKnownDevice);
                    currentKnownDevice = null;
                    AppSettingsManager.PersistSettings("knownDevices.json", knownDevices);
                    lblForget.IsVisible = false;

                    if (driver != null)
                        btnOpenClose_Click(sender, e);
                }
            }
        }

        private void LoadKnownDevices()
        {
            var knownDevices = AppSettingsManager.GetSettings<List<KnownDevice>>("knownDevices.json");

            if(knownDevices != null)
                this.knownDevices = knownDevices;
        }

        private async void LblBootloader_PointerPressed(object? sender, PointerPressedEventArgs e)
        {
            if (driver != null && !driver.IsCapturing)
            {

                if (await this.ShowConfirm("Bootloader", "Are you sure you want to put the device in bootloader mode?"))
                {

                    // The device may have been closed, or a capture started, while the confirmation was open (F116)
                    if (driver == null || driver.IsCapturing)
                        return;

                    if (driver.EnterBootloader())
                    {
                        driver.Dispose();
                        driver = null;
                        lblConnectedDevice.Text = "< None >";
                        ddPorts.IsEnabled = true;
                        btnRefresh.IsEnabled = true;
                        btnOpenClose.Content = "Open device";
                        RefreshPorts();
                        btnCapture.IsEnabled = false;
                        btnRepeat.IsEnabled = false;
                        mnuSettings.IsEnabled = false;
                        tmrPower.Change(Timeout.Infinite, Timeout.Infinite);
                        // Hidden with the device, as Close does (F163): they stayed, and a later Forget deleted this device's
                        // registration and closed whichever device was connected by then
                        lblBootloader.IsVisible = false;
                        lblInfo.IsVisible = false;
                        lblForget.IsVisible = false;
                        currentKnownDevice = null;
                        await this.ShowInfo("Bootloader", "Device entered bootloader mode.");
                    }
                    else
                    {
                        await this.ShowError("Bootloader", "Error entering bootloader mode. Device may need to be disconnected.");
                    }
                }
            }
        }

        private async void LblInfo_PointerPressed(object? sender, PointerPressedEventArgs e)
        {
            if(driver != null)
            {
                var dlg = new AnalyzerInfoDialog();
                dlg.Initialize(driver);
                await dlg.ShowDialog(this);

                if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux) || RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                    e.Pointer.Capture(null);
            }
        }

        private void ScrSamplePos_PointerWheelChanged(object? sender, PointerWheelEventArgs e)
        {
            if(e.Delta.Y > 0)
            {
                var currentVal = scrSamplePos.Value;
                int newVal = (int)(currentVal - scrSamplePos.Maximum / 20);

                if (newVal < 0)
                    newVal = 0;

                updateSamplesInDisplay(newVal, (int)tkInScreen.Value);
            }
            else if (e.Delta.Y < 0)
            {
                var currentVal = scrSamplePos.Value;
                int newVal = (int)(currentVal + scrSamplePos.Maximum / 20);

                if (newVal > scrSamplePos.Maximum)
                    newVal = (int)scrSamplePos.Maximum;

                updateSamplesInDisplay(newVal, (int)tkInScreen.Value);
            }
        }

        private void SampleViewer_PointerWheelChanged(object? sender, PointerWheelEventArgs e)
        {
            if (e.KeyModifiers == KeyModifiers.Shift)
            {
                e.Handled = true;

                if (e.Delta.Y > 0)
                {
                    var currentVal = tkInScreen.Value;
                    int newVal = (int)currentVal * 2;

                    if (newVal > tkInScreen.Maximum)
                        newVal = (int)tkInScreen.Maximum;


                    updateSamplesInDisplay((int)scrSamplePos.Value, newVal);
                }
                else if (e.Delta.Y < 0)
                {
                    var currentVal = tkInScreen.Value;
                    int newVal = (int)currentVal / 2;

                    if (newVal < tkInScreen.Minimum)
                        newVal = (int)tkInScreen.Minimum;

                    updateSamplesInDisplay((int)scrSamplePos.Value, newVal);
                }
            }
            else if (e.KeyModifiers == KeyModifiers.Control)
            {
                e.Handled = true;

                if (e.Delta.Y > 0)
                {
                    var increment = tkInScreen.Value / 4.0;
                    var currentValue = scrSamplePos.Value;
                    currentValue += (int)increment;

                    if(currentValue > scrSamplePos.Maximum)
                        currentValue = (int)scrSamplePos.Maximum;

                    updateSamplesInDisplay((int)currentValue, (int)tkInScreen.Value);
                }
                else if (e.Delta.Y < 0)
                {
                    var increment = tkInScreen.Value / 4.0;
                    var currentValue = scrSamplePos.Value;
                    currentValue -= (int)increment;

                    if (currentValue < 0)
                        currentValue = 0;

                    updateSamplesInDisplay((int)currentValue, (int)tkInScreen.Value);
                }
            }
        }

        private void SamplePreviewer_PinnedChanged(object? sender, SamplePreviewer.PinnedEventArgs e)
        {
            if (e.Pinned)
            {
                tmrHideSamples.Change(Timeout.Infinite, Timeout.Infinite);
                samplePreviewer.IsVisible = true;
                grdContent.Margin = new Thickness(0, 0, 0, samplePreviewer.Bounds.Height);
            }
            else
            {
                tmrHideSamples.Change(Timeout.Infinite, Timeout.Infinite);
                samplePreviewer.IsVisible = false;
                grdContent.Margin = new Thickness(0);
            }
        }

        private void ChannelViewer_ChannelVisibilityChanged(object? sender, EventArgs e)
        {
            UpdateVisibility();
        }

        private void Visibility_PointerPressed(object? sender, PointerPressedEventArgs e)
        {
            if(session?.CaptureChannels == null)
                return;

            foreach(var channel in session.CaptureChannels)
                channel.Hidden = false;

            UpdateVisibility();
        }

        private void UpdateVisibility()
        {
            channelViewer.UpdateChannelVisibility();
            sampleViewer.InvalidateVisual();
        }

        private void TkInScreen_PointerWheelChanged(object? sender, PointerWheelEventArgs e)
        {
            if (e.Delta.Y > 0)
            {
                tkInScreen.Value = Math.Min(tkInScreen.Maximum, tkInScreen.Value * 1.5);
            }
            else if(e.Delta.Y < 0)
            {
                tkInScreen.Value = Math.Max(tkInScreen.Minimum, tkInScreen.Value / 1.5);
            }
        }

        private void SgManager_DecodingComplete(object? sender, SigrokDecoderManager.DecodingEventArgs e)
        {
            annotationsViewer.BeginUpdate();

            annotationsViewer.ClearAnnotations();

            if (e.Annotations != null && e.Annotations.Any())
            {
                

                foreach(var grp in e.Annotations)
                {
                    annotationsViewer.AddAnnotationsGroup(grp);
                }

                
            }

            annotationsViewer.EndUpdate();
        }

        private async void ChannelViewer_ChannelClick(object? sender, ChannelEventArgs e)
        {

            var txt = sender as TextBlock;

            if (txt == null)
                return;

            var chan = e.Channel;

            if (chan == null)
                return;

            var picker = new ColorPickerDialog();

            if (chan.ChannelColor != null)
                picker.PickerColor = Color.FromUInt32(chan.ChannelColor.Value);
            else
                picker.PickerColor = AnalyzerColors.GetColor(chan.ChannelNumber);

            var color = await picker.ShowDialog<Color?>(this);

            if (color == null)
                return;

            chan.ChannelColor = color.Value.ToUInt32();
            txt.Foreground = GraphicObjectsCache.GetBrush(color.Value);
            samplePreviewer.UpdateSamples(channelViewer.Channels, session.TotalSamples);
            sampleViewer.InvalidateVisual();
        }

        private async void MnuAbout_Click(object? sender, RoutedEventArgs e)
        {
            var aboutDialog = new AboutDialog();
            await aboutDialog.ShowDialog(this);
        }

        private async void MnuDocs_Click(object? sender, RoutedEventArgs e)
        {
            try
            {
                OpenUrl("https://github.com/gusmanb/logicanalyzer/wiki");
            }
            catch 
            { 
                await this.ShowError("Cannot open page.", "Cannot start the default browser. You can access the online documentation in https://github.com/gusmanb/logicanalyzer/wiki");
            }
        }

        private void OpenUrl(string url)
        {
            try
            {
                Process.Start(url);
            }
            catch
            {
                // hack because of this: https://github.com/dotnet/corefx/issues/10361
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    url = url.Replace("&", "^&");
                    Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                }
                else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
                {
                    Process.Start("xdg-open", url);
                }
                else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                {
                    Process.Start("open", url);
                }
                else
                {
                    throw;
                }
            }
        }

        private void MainWindow_KeyDown(object? sender, Avalonia.Input.KeyEventArgs e)
        {
            if (e.KeyModifiers == Avalonia.Input.KeyModifiers.Control)
            {
                switch (e.Key)
                {
                    case Key.Left:
                        {
                            var currentVal = scrSamplePos.Value;
                            var maxVal = sampleViewer.VisibleSamples;
                            int newVal = (int)currentVal - (maxVal / 10);

                            if (newVal < 0)
                                newVal = 0;

                            updateSamplesInDisplay(newVal, (int)tkInScreen.Value);
                        }
                        break;
                    case Key.Right:
                        {
                            var currentVal = scrSamplePos.Value;
                            var maxVal = sampleViewer.VisibleSamples;
                            int newVal = (int)currentVal + (maxVal / 10);

                            if (newVal > scrSamplePos.Maximum)
                                newVal = (int)scrSamplePos.Maximum;

                            updateSamplesInDisplay(newVal, (int)tkInScreen.Value);
                        }
                        break;
                    case Key.Down:
                        {
                            var currentVal = scrSamplePos.Value;
                            var maxVal = sampleViewer.VisibleSamples;
                            int newVal = (int)currentVal - maxVal;

                            if (newVal < 0)
                                newVal = 0;

                            updateSamplesInDisplay(newVal, (int)tkInScreen.Value);
                        }
                        break;
                    case Key.Up:
                        {
                            var currentVal = scrSamplePos.Value;
                            var maxVal = sampleViewer.VisibleSamples;
                            int newVal = (int)currentVal + maxVal;

                            if (newVal > scrSamplePos.Maximum)
                                newVal = (int)scrSamplePos.Maximum;

                            updateSamplesInDisplay(newVal, (int)tkInScreen.Value);
                        }
                        break;
                }
            }
            else if (e.KeyModifiers == KeyModifiers.Shift)
            {
                switch (e.Key)
                {
                    case Key.Left:
                        {
                            var currentVal = scrSamplePos.Value;
                            int newVal = (int)currentVal - 1;

                            if (newVal < 0)
                                newVal = 0;

                            updateSamplesInDisplay(newVal, (int)tkInScreen.Value);
                        }
                        break;
                    case Key.Right:
                        {
                            var currentVal = scrSamplePos.Value;
                            int newVal = (int)currentVal + 1;

                            if (newVal > scrSamplePos.Maximum)
                                newVal = (int)scrSamplePos.Maximum;

                            updateSamplesInDisplay(newVal, (int)tkInScreen.Value);
                        }
                        break;

                }

            }
        }

        private async void SampleMarker_ShiftSamples(object? sender, EventArgs e)
        {
            // The ruler is live before any capture or file is loaded (F113)
            if (session == null)
                return;

            var dlg = new ShiftChannelsDialog();
            dlg.Initialize(channelViewer.Channels, session.TotalSamples - 1);

            if (await dlg.ShowDialog<bool>(this))
            {
                foreach (var channel in dlg.ShiftedChannels)
                {
                    var samples = channel.Samples;

                    if(samples == null)
                        continue;

                    int idx = Array.IndexOf(channelViewer.Channels, channel);

                    List<byte> shiftedSamples = new List<byte>();

                    if (dlg.ShiftDirection == ShiftDirection.Left)
                    {
                        shiftedSamples.AddRange(samples.Skip(dlg.ShiftAmmount));

                        if (dlg.ShiftMode == ShiftMode.Low)
                            shiftedSamples.AddRange(Enumerable.Range(0, dlg.ShiftAmmount).Select(c => (byte)0));
                        else if (dlg.ShiftMode == ShiftMode.High)
                            shiftedSamples.AddRange(Enumerable.Range(0, dlg.ShiftAmmount).Select(c => (byte)1));
                        else
                            shiftedSamples.AddRange(samples.Take(dlg.ShiftAmmount));
                    }
                    else
                    {
                        if (dlg.ShiftMode == ShiftMode.Low)
                            shiftedSamples.AddRange(Enumerable.Range(0, dlg.ShiftAmmount).Select(c => (byte)0));
                        else if (dlg.ShiftMode == ShiftMode.High)
                            shiftedSamples.AddRange(Enumerable.Range(0, dlg.ShiftAmmount).Select(c => (byte)1));
                        else
                            shiftedSamples.AddRange(samples.Skip(samples.Length - dlg.ShiftAmmount));

                        shiftedSamples.AddRange(samples.Take(samples.Length - dlg.ShiftAmmount));
                    }

                    channel.Samples = shiftedSamples.ToArray();
                }

                sampleViewer.BeginUpdate();
                // The hover intervals, the decoders and the info panel follow the shifted samples (F142)
                sampleViewer.SetChannels(session.CaptureChannels, session.Frequency);
                sampleViewer.EndUpdate();
                samplePreviewer.UpdateSamples(channelViewer.Channels, session.TotalSamples);
                samplePreviewer.ViewPosition = sampleViewer.FirstSample;
                sgManager.SetChannels(session.Frequency, session.CaptureChannels);
                LoadInfo();
            }
        }

        private async void MnuNew_Click(object? sender, RoutedEventArgs e)
        {
            var dlg = new CaptureDialog();
            // The emulator's limits, and the connected device is left as it is (F135)
            dlg.Initialize(emulator);

            if(await dlg.ShowDialog<bool>(this))
            {
                var stn = dlg.SelectedSettings;
                var channels = stn.CaptureChannels.Select(c => c.ChannelNumber).ToArray();
                var names = stn.CaptureChannels.Select(c => c.ChannelName).ToArray();
                var limits = emulator.GetLimits(channels);

                var dlgCreate = new CreateSamplesDialog();
                dlgCreate.InsertMode = false;
                dlgCreate.Initialize(
                    channels,
                    names,
                    stn.PreTriggerSamples + stn.PostTriggerSamples,
                    stn.PreTriggerSamples + stn.PostTriggerSamples,
                    limits.MaxTotalSamples);

                var samples = await dlgCreate.ShowDialog<byte[][]?>(this);

                if (samples == null)
                    return;

                SetSession(stn, null);

                for (int chan = 0; chan < stn.CaptureChannels.Length; chan++)
                    stn.CaptureChannels[chan].Samples = samples[chan];

                updateChannels();

                // samples holds one array per channel (F115): the sample count is the session's
                scrSamplePos.Maximum = session.TotalSamples - 1;
                updateSamplesInDisplay(sampleViewer.FirstSample, sampleViewer.VisibleSamples);

                mnuSave.IsEnabled = true;
                mnuExport.IsEnabled = true;

                clearRegions();

                updateSamplesInDisplay(Math.Max(session.PreTriggerSamples - 10, 0), Math.Min(100, session.TotalSamples / 10));

                LoadInfo();
            }
        }

        private async void SampleMarker_SamplesPasted(object? sender, SampleEventArgs e)
        {
            // The ruler is live before any capture or file is loaded (F113)
            if (session == null)
                return;

            // The ruler does not clamp the sample under the pointer, so it can be negative too (F131)
            if (e.Sample < 0 || e.Sample > session.TotalSamples)
            {
                await this.ShowError("Out of range", "Cannot paste samples beyond the end of the sample range.");
                return;
            }

            var copied = copiedSamples;

            if (copied == null || copied.Count == 0)
                return;

            // Matched by channel number, not position (F119)
            if (session.CaptureChannels.Any(c => c.Samples != null && !copied.ContainsKey(c.ChannelNumber)))
            {
                await this.ShowError("Cannot paste", "The copied samples do not include all the channels of this capture.");
                return;
            }

            int copiedCount = copied.Values.First().Length;
            await InsertSamples(e.Sample, session.CaptureChannels.Select(c => copied.TryGetValue(c.ChannelNumber, out var s) ? s : new byte[copiedCount]).ToArray());
        }

        private async void SampleMarker_SamplesInserted(object? sender, SampleEventArgs e)
        {
            // No device is needed: the limits come from SessionLimitsDriver, which falls back to the emulator. Insert needed
            // one, and silently did nothing without it (F163)

            // The ruler is live with a device connected but nothing captured (F113)
            if (session == null)
                return;

            // The ruler does not clamp the sample under the pointer, so it can be negative too (F131)
            if (e.Sample < 0 || e.Sample > session.TotalSamples)
            {
                await this.ShowError("Out of range", "Cannot insert samples beyond the end of the sample range.");
                return;
            }

            var channels = session.CaptureChannels.Select(c => c.ChannelNumber).ToArray();
            var names = session.CaptureChannels.Select(c => c.ChannelName).ToArray();

            int maxSamples = SessionLimitsDriver.GetLimits(channels).MaxTotalSamples;
            int room = maxSamples - session.TotalSamples;

            // With the buffer full the dialog's count stayed at 0, and Accept crashed (F123)
            if (room <= 0)
            {
                await this.ShowError("No room", "The capture already holds the maximum number of samples for this mode.");
                return;
            }

            var dlgCreate = new CreateSamplesDialog();
            dlgCreate.InsertMode = true;
            dlgCreate.Initialize(
                channels,
                names,
                room,
                10,
                maxSamples);

            var samples = await dlgCreate.ShowDialog<byte[][]?>(this);

            if (samples == null)
                return;

            await InsertSamples(e.Sample, samples);
            
        }

        // The driver whose limits apply to the current session: the device that captured it while it is still connected, else
        // the emulator, whose limits New and Open use (F135). There is always one, so Insert and Paste no longer do nothing
        // with no device connected (F163)
        AnalyzerDriverBase SessionLimitsDriver => sessionDevice != null && sessionDevice == driver ? sessionDevice : emulator;

        private async Task InsertSamples(int sample, IEnumerable<byte[]> newSamples)
        {
            var chans = session.CaptureChannels.Select(c => c.ChannelNumber).ToArray();
            var maxSamples = SessionLimitsDriver.GetLimits(chans).MaxTotalSamples;

            int nCount = newSamples.First().Count();

            int total = session.TotalSamples + nCount;

            if (session.TotalSamples + newSamples.First().Length > maxSamples)
            {
                await this.ShowError("Error", $"Total samples exceed the maximum permitted for this mode ({maxSamples}).");
                return;
            }

            for(int chan = 0; chan < session.CaptureChannels.Length; chan++)
            {
                var channel = session.CaptureChannels[chan];
                var cSamples = channel.Samples;

                if (cSamples == null)
                    continue;

                List<byte> nsList = new List<byte>();
                nsList.AddRange(cSamples.Take(sample));
                nsList.AddRange(newSamples.Skip(chan).First());
                nsList.AddRange(cSamples.Skip(sample));
                channel.Samples = nsList.ToArray();
            }

            var regions = sampleViewer.Regions;
            List<SampleRegion> finalRegions = new List<SampleRegion>();

            int preSamples = sample <= session.PreTriggerSamples ? session.PreTriggerSamples + nCount : session.PreTriggerSamples;

            foreach (var region in regions)
            {
                int minRegion = Math.Min(region.FirstSample, region.LastSample);
                int maxRegion = Math.Max(region.FirstSample, region.LastSample);

                // A region's end is exclusive, so samples inserted at its end lie after it and leave it unchanged (it grew by
                // them). Samples inserted inside it grow it, and samples inserted before it move it
                if (minRegion < sample && maxRegion > sample)
                    region.LastSample += nCount;
                else if (maxRegion > sample)
                {
                    region.FirstSample += nCount;
                    region.LastSample += nCount;
                }

                finalRegions.Add(region);
            }

            UpdateSamples(sample, total, preSamples, finalRegions);
        }

        // Whether a selection lies within the samples, at both ends: the ruler does not clamp the sample under the pointer, so
        // a selection can start before the data or run past its end, and Delete checked only the start (F131)
        bool IsInRange(SamplesEventArgs e)
        {
            return e.FirstSample >= 0 && e.SampleCount >= 0 && e.FirstSample + e.SampleCount <= session.TotalSamples;
        }

        // The selection, copied by channel number (F119)
        Dictionary<int, byte[]> CopySamples(SamplesEventArgs e)
        {
            return session.CaptureChannels.Where(c => c.Samples != null).ToDictionary(c => c.ChannelNumber, c => c.Samples!.Skip(e.FirstSample).Take(e.SampleCount).ToArray());
        }

        private async void SampleMarker_SamplesCopied(object? sender, SamplesEventArgs e)
        {
            // The ruler is live before any capture or file is loaded (F113)
            if (session == null)
                return;

            if (!IsInRange(e))
            {
                await this.ShowError("Out of range", "Selected range outside of the sample bounds.");
                return;
            }

            copiedSamples = CopySamples(e);
        }

        private async void SampleMarker_SamplesCutted(object? sender, SamplesEventArgs e)
        {
            // The ruler is live before any capture or file is loaded (F113)
            if (session == null)
                return;

            if (!IsInRange(e))
            {
                await this.ShowError("Out of range", "Selected range outside of the sample bounds.");
                return;
            }

            copiedSamples = CopySamples(e);
            DeleteSamples(e);
        }

        private async void SampleMarker_SamplesDeleted(object? sender, SamplesEventArgs e)
        {
            // The ruler is live before any capture or file is loaded (F113)
            if (session == null)
                return;

            if (!IsInRange(e))
            {
                await this.ShowError("Out of range", "Selected range outside of the sample bounds.");
                return;
            }

            DeleteSamples(e);
        }

        void DeleteSamples(SamplesEventArgs e)
        {
            var lastSample = e.FirstSample + e.SampleCount - 1;

            // The selection [First, First + Count) holds Count samples, as Copy and the regions take it (F130)
            int nCount = session.TotalSamples - e.SampleCount; //+1? No (F130)

            for (int chan = 0; chan < session.CaptureChannels.Length; chan++)
            {
                var channel = session.CaptureChannels[chan];
                var cSamples = channel.Samples;

                if (cSamples == null)
                    continue;

                List<byte> finalSamples = new List<byte>();
                finalSamples.AddRange(cSamples.Take(e.FirstSample));
                finalSamples.AddRange(cSamples.Skip(e.FirstSample + e.SampleCount));
                channel.Samples = finalSamples.ToArray();
            }

            // The pre-trigger samples [0, PreTriggerSamples) lose those deleted from among them. Taken from the session: the
            // viewer's PreSamples, used before, is set to 0 by the first edit, so later deletes left the count unchanged; and a
            // delete straddling the trigger was counted as wholly before it
            int deletedPreSamples = Math.Max(0, Math.Min(e.FirstSample + e.SampleCount, session.PreTriggerSamples) - e.FirstSample);
            var finalPreSamples = session.PreTriggerSamples - deletedPreSamples;

            var regions = sampleViewer.Regions;
            List<SampleRegion> finalRegions = new List<SampleRegion>();

            // Regions are [First, Last), and the deleted samples [First, lastSample + 1): the tests below compare with that
            // exclusive end, as comparing with the last deleted index left regions a sample off, or a 1-sample ghost (F132)
            var endSample = lastSample + 1;

            foreach (var region in regions)
            {
                int minRegion = Math.Min(region.FirstSample, region.LastSample);
                int maxRegion = Math.Max(region.FirstSample, region.LastSample);

                if (minRegion >= e.FirstSample && maxRegion <= endSample) //removed
                    continue;

                if (maxRegion <= e.FirstSample) //Region before delete, do not modify
                {
                    finalRegions.Add(region);
                    continue;
                }
                else if (minRegion >= endSample) //Region after delete, offset n samples
                {
                    region.FirstSample = minRegion - e.SampleCount;
                    region.LastSample = maxRegion - e.SampleCount;
                    finalRegions.Add(region);
                    continue;
                }
                else if (minRegion >= e.FirstSample && maxRegion > endSample) //Begin of region cropped
                {
                    region.FirstSample = endSample;
                    region.LastSample = maxRegion;

                    if (region.LastSample - region.FirstSample < 1) //Regions smaller than 2 samples are removed
                        continue;

                    region.FirstSample -= e.SampleCount;
                    region.LastSample -= e.SampleCount;
                    finalRegions.Add(region);
                    continue;
                }
                else if (minRegion < e.FirstSample && maxRegion <= endSample) //End of region cropped
                {
                    region.FirstSample = minRegion;
                    region.LastSample = e.FirstSample;

                    if (region.LastSample - region.FirstSample < 1) //Regions smaller than 2 samples are removed
                        continue;

                    finalRegions.Add(region);
                    continue;
                }
                else //Deleted samples are inside region (not possible, just left for sanity)
                {
                    // Reachable: a region that starts before the deleted samples and ends after them. It shrinks by the
                    // samples removed (F132)
                    region.FirstSample = minRegion;
                    region.LastSample = maxRegion - e.SampleCount;

                    if (region.LastSample - region.FirstSample < 1) //Regions smaller than 2 samples are removed
                        continue;

                    finalRegions.Add(region);
                    continue;
                }
            }

            UpdateSamples(e.FirstSample, nCount, finalPreSamples, finalRegions);
        }

        private void UpdateSamples(int firstSample, int totalSamples, int finalPreSamples, List<SampleRegion> finalRegions)
        {
            session.PreTriggerSamples = finalPreSamples;
            session.PostTriggerSamples = totalSamples - finalPreSamples;

            // The edited samples are a single run: with the loop count kept, TotalSamples counted the bursts' post-trigger
            // samples again, past the end of the arrays, and the burst positions no longer match the samples (F114)
            session.LoopCount = 0;
            session.Bursts = null;
            // The fill may have been deleted, or moved (U7)
            fillNote = null;

            sampleViewer.BeginUpdate();
            sampleViewer.PreSamples = 0;
            sampleViewer.Bursts = null;
            // The hover intervals follow the edited samples (F142)
            sampleViewer.SetChannels(session.CaptureChannels, session.Frequency);
            sampleViewer.EndUpdate();

            // The ruler's burst markers and the user marker no longer mark the same samples (F141)
            sampleMarker.Bursts = null;
            sampleMarker.ClearUserMarker();
            updateUserMarkers(null);

            samplePreviewer.UpdateSamples(channelViewer.Channels, session.TotalSamples);
            samplePreviewer.ViewPosition = sampleViewer.FirstSample;

            clearRegions();

            if (finalRegions.Count > 0)
                addRegions(finalRegions);



            scrSamplePos.Maximum = totalSamples - 1;
            updateSamplesInDisplay(firstSample - 1, (int)tkInScreen.Value);

            // The decoders and the info panel follow the edited samples (F142)
            sgManager.SetChannels(session.Frequency, session.CaptureChannels);
            LoadInfo();

        }

        private void SampleMarker_UserMarkerSelected(object? sender, UserMarkerEventArgs e)
        {
            // The ruler is live before any capture or file is loaded (F113)
            if (session == null)
                return;

            // The ruler does not clamp the sample under the pointer (F131)
            if (e.Position > session.TotalSamples || e.Position < 0 || e.SecondPosition > session.TotalSamples || e.SecondPosition < 0)
                return;

            updateUserMarkers(e.Position, e.SecondPosition);
        }

        // The time between two markers, for the samples' display (U9). Between bursts the samples are not continuous: the gaps
        // within the span are added where they were measured
        private string GetMarkerSpan(int First, int Second)
        {
            int from = Math.Min(First, Second);
            int to = Math.Max(First, Second);
            double seconds = (to - from) / (double)session.Frequency;

            for (int burst = 1; burst <= session.LoopCount; burst++)
            {
                int start = session.PreTriggerSamples + session.PostTriggerSamples * burst;

                if (start <= from || start > to)
                    continue;

                var info = session.Bursts?.FirstOrDefault(b => b.BurstSampleStart == start);

                if (info == null)
                    return $"{to - from} samples, with gaps between bursts that were not measured";

                seconds += info.BurstTimeGap / 1000000000.0;
            }

            return seconds > 0 ? $"{seconds.ToSmallTime()} ({to - from} samples, {(1 / seconds).ToLargeFrequency()})" : $"{to - from} samples";
        }

        private async void SampleMarker_MeasureSamples(object? sender, SamplesEventArgs e)
        {
            // The ruler is live before any capture or file is loaded (F113)
            if (session == null)
                return;

            if (!IsInRange(e))
            {
                await this.ShowError("Out of range", "Selected range outside of the sample bounds.");
                return;
            }

            var names = channelViewer.Channels.Select(c => c.ChannelName).ToArray();

            // Named by channel number, as the screen shows them, not by position (F163)
            for (int buc = 0; buc < names.Length; buc++)
                if (string.IsNullOrWhiteSpace(names[buc]))
                    names[buc] = (channelViewer.Channels[buc].ChannelNumber + 1).ToString();

            MeasureDialog dlg = new MeasureDialog();
            dlg.SetData(names, session.CaptureChannels.Select(c => c.Samples != null ? c.Samples.Skip(e.FirstSample).Take(e.SampleCount).ToArray() : new byte[0]), session.Frequency);
            await dlg.ShowDialog(this);

        }

        private async void MnuNetSettings_Click(object? sender, RoutedEventArgs e)
        {

            if (driver == null)
                return;

            var dlg = new NetworkSettingsDialog();

            if (await dlg.ShowDialog<bool>(this))
            {
                // The device may have gone while the dialog was open, and a device that stops answering throws (IOException,
                // TimeoutException) out of this async void handler, ending the process (F126)
                if (driver == null)
                    return;

                bool res;

                try
                {
                    res = driver.SendNetworkConfig(dlg.AccessPoint, dlg.Password, dlg.Address, dlg.Port);
                }
                catch (Exception ex)
                {
                    await this.ShowError("Error", $"Error updating network settings ({ex.Message}), restart the device and try again.");
                    return;
                }

                if (!res)
                    await this.ShowError("Error", "Error updating network settings, restart the device and try again.");
                else
                    await this.ShowInfo("Updated", "Network settings updated successfully.");
            }
        }

        private async void MnuExport_Click(object? sender, RoutedEventArgs e)
        {
            try
            {
                var sf = new SaveFileDialog();
                {
                    sf.Filters.Add(new FileDialogFilter { Name = "Comma-separated values file", Extensions = new System.Collections.Generic.List<string> { "csv" } });

                    var file = await sf.ShowAsync(this);

                    if (string.IsNullOrWhiteSpace(file))
                        return;

                    // Disposed on errors too: the writer leaked, holding the file open (F143)
                    using StreamWriter sw = new StreamWriter(File.Create(file));

                    StringBuilder sb = new StringBuilder();

                    for (int buc = 0; buc < channelViewer.Channels.Length; buc++)
                    {
                        // Unnamed columns by channel number, as the screen labels them, not by position; names quoted when they
                        // hold a comma, quote or line break, which otherwise shifted every column after them (F143)
                        sb.Append(string.IsNullOrWhiteSpace(channelViewer.Channels[buc].ChannelName) ? $"Channel {channelViewer.Channels[buc].ChannelNumber + 1}" : QuoteCsv(channelViewer.Channels[buc].ChannelName));

                        if (buc < channelViewer.Channels.Length - 1)
                            sb.Append(",");
                    }

                    sw.WriteLine(sb.ToString());

                    for (int sample = 0; sample < session.TotalSamples; sample++)
                    {
                        sb.Clear();

                        for (int buc = 0; buc < session.CaptureChannels.Length; buc++)
                            sb.Append($"{session.CaptureChannels[buc].Samples[sample]},");

                        sb.Remove(sb.Length - 1, 1);

                        sw.WriteLine(sb.ToString());
                    }

                    sw.Close();
                    sw.Dispose();
                }
            }
            catch (Exception ex)
            {
                await this.ShowError("Unhandled exception", $"{ex.Message} - {ex.StackTrace}");
            }
        }

        // A CSV field: quoted, with its quotes doubled, when it holds a separator, a quote or a line break (F143)
        static string QuoteCsv(string Field)
        {
            if (Field.IndexOfAny(new char[] { ',', '"', '\r', '\n' }) < 0)
                return Field;

            return "\"" + Field.Replace("\"", "\"\"") + "\"";
        }

        private void MnuExit_Click(object? sender, RoutedEventArgs e)
        {
            Close();
        }

        private void Driver_CaptureCompleted(object? sender, CaptureEventArgs e)
        {
            Dispatcher.UIThread.InvokeAsync(async () =>
            {
                // The controls are restored first, so that nothing below can leave the window in its capture state (F134)
                btnCapture.IsEnabled = true;
                btnRepeat.IsEnabled = true;
                btnOpenClose.IsEnabled = true;
                btnAbort.IsEnabled = false;
                mnuNew.IsEnabled = true;
                mnuOpen.IsEnabled = true;

                mnuSettings.IsEnabled = driver?.DriverType == AnalyzerDriverType.Serial && (driver.DeviceVersion?.Contains("WIFI") ?? false);

                if (!e.Success)
                {
                    // With the driver's reason, when it knows it (U7)
                    await this.ShowError("Error", $"Error capturing samples{(e.ErrorMessage != null ? $" ({e.ErrorMessage})" : "")}, try again and if the error persist restart the application and the device.");

                    // The previous capture stays on screen, with its session: the failed one has no samples, and updateChannels
                    // threw on them (F134)
                    return;
                }

                // The session is the captured one only now that it has samples: assigned when the capture started, a capture
                // that failed, or one still running, left the previous samples on screen with a session that had none (F120).
                // e.Session is the session the capture was started with
                bool firstSession = session == null;
                SetSession(e.Session, driver);
                SetCaptureNotes(e.Status);

                clearRegions();

                updateChannels();

                mnuSave.IsEnabled = true;
                mnuExport.IsEnabled = true;

                scrSamplePos.Maximum = session.TotalSamples - 1;
                // Opens 100 samples wide (or a tenth of a short capture) from just before the trigger, as Open and New do: the
                // width given was pre-trigger samples - 10 (F163). Later captures keep the width in use (U9)
                int visibleSamples = firstSession ? Math.Min(100, session.TotalSamples / 10) : Math.Min((int)tkInScreen.Value, session.TotalSamples);
                updateSamplesInDisplay(Math.Max(session.PreTriggerSamples - 10, 0), visibleSamples);

                LoadInfo();
                GetPowerStatus();
            });
        }

        private void ExtractSamples(AnalyzerChannel channel, int ChannelIndex, UInt128[]? samples)
        {
            if (channel == null || samples == null)
                return;

            UInt128 mask = (UInt128)1 << ChannelIndex;
            channel.Samples = samples.Select(s => (s & mask) != 0 ? (byte)1 : (byte)0).ToArray();
        }

        private async void btnOpenClose_Click(object? sender, EventArgs e)
        {
            if (driver == null)
            {
                if (ddPorts.SelectedIndex == -1)
                {
                    await this.ShowError("Error", "Select a serial port to connect.");
                    return;
                }

                try
                {
                    var port = ddPorts.SelectedItem as PortItem;

                    if (port == null)
                        return;

                    switch(port.Port)
                    {
                        case "Autodetect":
                            driver = await BeginAutodetect();
                            break;
                        case "Network":
                            driver = await BeginNetwork();
                            break;
                        case "Multidevice":
                            driver = await BeginMultidevice();
                            break;
                        default:
                            driver = await BeginSerial(port.Port);
                            break;

                    }

                    // The capture-completed handler is subscribed once, below: subscribed here too, every completion was
                    // processed twice (F145)
                    if (driver != null)
                    {
                        lblBootloader.IsVisible = true;
                        lblInfo.IsVisible = true;
                    }
                }
                catch(Exception ex)
                {
                    await this.ShowError("Error", $"Cannot connect to device: ({ex.Message}).");
                    return;
                }

                if (driver != null)
                {
                    // The Breadbox extensions, if the device has them (every device, in a chain): captures then end without the
                    // stock path's waits, and with the device's status (U7)
                    if (driver is LogicAnalyzerDriver single)
                        single.EnableBreadboxExtensions();
                    else if (driver is MultiAnalyzerDriver multi)
                        multi.EnableBreadboxExtensions();

                    lblConnectedDevice.Text = driver.DeviceVersion;
                    ddPorts.IsEnabled = false;
                    btnRefresh.IsEnabled = false;
                    btnOpenClose.Content = "Close device";
                    btnCapture.IsEnabled = true;
                    btnRepeat.IsEnabled = true;
                    mnuSettings.IsEnabled = driver.DriverType == AnalyzerDriverType.Serial && (driver.DeviceVersion?.Contains("WIFI") ?? false);
                    tmrPower.Change(30000, Timeout.Infinite);
                    driver.CaptureCompleted += Driver_CaptureCompleted;
                }

                
            }
            else
            {
                driver.Dispose();
                driver = null;
                lblConnectedDevice.Text = "< None >";
                ddPorts.IsEnabled = true;
                btnRefresh.IsEnabled = true;
                btnOpenClose.Content = "Open device";
                RefreshPorts();
                btnCapture.IsEnabled = false;
                btnRepeat.IsEnabled = false;
                mnuSettings.IsEnabled = false;
                tmrPower.Change(Timeout.Infinite, Timeout.Infinite);
                // Hidden with the device, as is Forget, whose stale icon would close a later connection (F163)
                lblBootloader.IsVisible = false;
                lblInfo.IsVisible = false;
                lblForget.IsVisible = false;
                currentKnownDevice = null;
            }

            GetPowerStatus();
        }

        private async Task<AnalyzerDriverBase?> BeginSerial(string port)
        {
            try
            {
                return new LogicAnalyzerDriver(port);
            }
            catch (Exception ex)
            {
                await this.ShowError("Error", $"Cannot connect to device: ({ex.Message}).");
                return null;
            }
        }

        private async Task<AnalyzerDriverBase?> BeginMultidevice()
        {
            try
            {
                MultiConnectDialog dlg = new MultiConnectDialog();

                if (!await dlg.ShowDialog<bool>(this) || dlg.ConnectionStrings == null)
                    return null;

                return new MultiAnalyzerDriver(dlg.ConnectionStrings);
            }
            catch (Exception ex)
            {
                await this.ShowError("Error", $"Cannot connect to device: ({ex.Message}).");
                return null;
            }
        }

        private async Task<AnalyzerDriverBase?> BeginNetwork()
        {
            try
            {
                NetworkDialog dlg = new NetworkDialog();
                if (!await dlg.ShowDialog<bool>(this))
                    return null;

                return new LogicAnalyzerDriver(dlg.Address + ":" + dlg.Port);
            }
            catch (Exception ex)
            {
                await this.ShowError("Error", $"Cannot connect to device: ({ex.Message}).");
                return null;
            }
        }

        private async Task<AnalyzerDriverBase?> BeginAutodetect()
        {
            var detected = DeviceDetector.Detect();

            if (detected.Length == 0)
            {
                await this.ShowError("Error", "No devices detected.");
                return null;
            }

            if (detected.Length > 0)
            {
                if (detected.Length == 1)
                {
                    return new LogicAnalyzerDriver(detected[0].PortName);
                }
                else
                {
                    KnownDevice? knownDevice = GetKnownDevice(detected);

                    if (knownDevice != null)
                    {
                        var knownDriver = new MultiAnalyzerDriver(detected
                            .OrderBy(d => knownDevice.Entries.First(e => e.SerialNumber == d.SerialNumber).Order)
                            .Select(d => d.PortName)
                            .ToArray());

                        // Set once connected: set before, a failed connection left them, and a later Forget deleted this
                        // registration and closed whichever device was connected (F159)
                        currentKnownDevice = knownDevice;
                        lblForget.IsVisible = true;
                        return knownDriver;
                    }
                    else
                    {

                        if (await this.ShowConfirm("Multiple devices", "A new set of analyzers has been detected, do you want to register them as a multianalizer?"))
                        {
                            var dlg = new MultiComposeDialog();
                            dlg.Devices = detected;
                            var result = await dlg.ShowDialog<bool?>(this);

                            if (result == true && dlg.ComposedDevice != null)
                            {
                                var cdev = dlg.ComposedDevice;
                                StoreKnownDevice(cdev);
                                var composedDriver = new MultiAnalyzerDriver(detected
                                    .OrderBy(d => dlg.ComposedDevice.Entries.First(e => e.SerialNumber == d.SerialNumber).Order)
                                    .Select(d => d.PortName)
                                    .ToArray());

                                // Set once connected (F159)
                                currentKnownDevice = cdev;
                                lblForget.IsVisible = true;
                                return composedDriver;

                            }
                            else
                                return null;
                        }
                        else
                            return null;
                    }
                }
            }
            else
            {
                await this.ShowInfo("No device", "No devices detected, try to select the device manually.");
                return null;
            }
        }

        private void StoreKnownDevice(KnownDevice cdev)
        {
            knownDevices.Add(cdev);
            AppSettingsManager.PersistSettings("knownDevices.json", knownDevices);
        }

        private KnownDevice? GetKnownDevice(DetectedDevice[] detected)
        {
            var device = knownDevices.FirstOrDefault(d => d.Entries.Length == detected.Length && 
            d.Entries.All(e => 
            detected.Any(dd => dd.SerialNumber == e.SerialNumber)));

            return device;
        }

        void GetPowerStatus()
        {
            if (driver == null || !driver.IsNetwork)
            {
                pnlPower.IsVisible = false;
                return;
            }

            if(driver.IsCapturing)
                return;

            var powerStatus = driver.GetVoltageStatus();

            if (string.IsNullOrWhiteSpace(powerStatus) || powerStatus == "UNSUPPORTED")
            {
                pnlPower.IsVisible = false;
                return;
            }

            string[] parts = powerStatus.Split("_");

            if(parts.Length == 2 ) 
            {
                lblVoltage.Text = parts[0];

                using var str = AssetLoader.Open(new Uri(parts[1] == "1" ? "avares://LogicAnalyzer/Assets/plug.png" : "avares://LogicAnalyzer/Assets/battery.png"));
                Bitmap bmp = new Bitmap(str);
                var oldSrc = imgPowerSource.Source;
                imgPowerSource.Source = bmp;
                pnlPower.IsVisible = true;
                if (oldSrc is IDisposable)
                    ((IDisposable)oldSrc).Dispose();
            }
                    
        }
        
        private void btnRefresh_Click(object? sender, RoutedEventArgs e)
        {
            RefreshPorts();
        }

        void RefreshPorts()
        {

            var devices = DeviceDetector.Detect();
            var ports = SerialPort.GetPortNames().ToList();

            List<PortItem> portItems = new List<PortItem>();

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
                portItems.Add(new PortItem { Port = "Autodetect", Icon = "" });

            foreach (var port in ports)
            {
                var device = devices.FirstOrDefault(d => d.PortName.ToLower() == port.ToLower());

                if (device != null)
                    portItems.Add(new PortItem { Port = port, SerialNumber = device.SerialNumber, Icon = "" });
                else
                    portItems.Add(new PortItem { Port = port, Icon = "" });
            }

            portItems.Add(new PortItem { Port = "Network", Icon = "" });
            portItems.Add(new PortItem { Port = "Multidevice", Icon = "" });

            ddPorts.ItemsSource = null;
            ddPorts.ItemsSource = portItems.ToArray();

            
        }

        private async void btnRepeat_Click(object? sender, RoutedEventArgs e)
        {
            if (session == null)
            {
                await this.ShowError("Error", "No capture to repeat");
                return;
            }
            //preserveSamples = true;

            await BeginCapture(GetSessionSettings());
        }

        // The current session's settings, for Repeat and profiles
        private CaptureSession GetSessionSettings()
        {
            // A new session from the current one (keeping its channel names, colours and hidden channels), with the counts it
            // was captured with: edits rewrite those on the session, and Repeat captured with the edited ones (F140)
            var repeat = session.CloneSettings();

            if (repeatSettings != null)
            {
                repeat.PreTriggerSamples = repeatSettings.PreTriggerSamples;
                repeat.PostTriggerSamples = repeatSettings.PostTriggerSamples;
                repeat.LoopCount = repeatSettings.LoopCount;
            }

            return repeat;
        }

        // Makes a captured, opened or new session the current one. The copied samples belong to the previous one (F119), and
        // its settings are kept for Repeat (F140). Device is the device that captured it, null for New and Open (F135), and
        // FileName the file it was opened from
        private void SetSession(CaptureSession NewSession, AnalyzerDriverBase? Device, string? FileName = null)
        {
            session = NewSession;
            sessionDevice = Device;
            repeatSettings = NewSession.CloneSettings();
            copiedSamples = null;
            fillNote = null;
            lossNote = null;
            UpdateTitle(FileName);
        }

        // The title names the file the session was opened from or saved to (U9)
        private void UpdateTitle(string? FileName)
        {
            Title = string.IsNullOrEmpty(FileName) ? baseTitle : $"{Path.GetFileName(FileName)} - {baseTitle}";
        }

        // What a capture's status block says that its samples do not show (U7); null for a capture without one
        private void SetCaptureNotes(CaptureStatus? Status)
        {
            if (Status == null)
                return;

            // The trigger came before the pre-trigger samples were all taken: the first ones are not samples of the signal
            long fill = Math.Min((long)Status.TriggerIndex - Status.ValidPreSamples, session.PreTriggerSamples);

            if (fill > 0)
                fillNote = $"The first {fill:n0} pre-trigger samples are fill, not real samples: the trigger came before they were taken.";

            if (Status.Overrun == OverrunState.Detected)
                lossNote = "Samples were lost: the device could not keep up.";
        }

        private async void btnCapture_Click(object? sender, RoutedEventArgs e)
        {
            if (driver == null)
                return;

            var dialog = new CaptureDialog();
            
            dialog.Initialize(driver);

            if (!await dialog.ShowDialog<bool>(this))
                return;

            // Not made the current session here: it becomes so when the capture completes (F120)
            var captureSession = dialog.SelectedSettings;
            //preserveSamples = false;

            tmrPower.Change(Timeout.Infinite, Timeout.Infinite);

            try
            {
                if(!await BeginCapture(captureSession))
                    return;

                var settingsFile = $"cpSettings{driver.DriverType}.json";
                var settings = captureSession.Clone();
                
                foreach(var channel in settings.CaptureChannels)
                    channel.Samples = null;

                AppSettingsManager.PersistSettings(settingsFile, settings);

            }
            finally 
            { 
                tmrPower.Change(30000, Timeout.Infinite); 
            }

        }

        private void btnAbort_Click(object? sender, RoutedEventArgs e)
        {
            driver?.StopCapture();
            btnCapture.IsEnabled = true;
            btnRepeat.IsEnabled = true;
            btnOpenClose.IsEnabled = true;
            btnAbort.IsEnabled = false;
            // Re-enabled as the capture's completion does: Network settings stayed disabled after an Abort (F163), and Open and
            // New are disabled during a capture (F133)
            mnuSettings.IsEnabled = driver?.DriverType == AnalyzerDriverType.Serial && (driver.DeviceVersion?.Contains("WIFI") ?? false);
            mnuNew.IsEnabled = true;
            mnuOpen.IsEnabled = true;
        }

        private async Task<bool> BeginCapture(CaptureSession CaptureSession)
        {
            if (driver == null)
                return false;

            var error = driver.StartCapture(CaptureSession);

            if (error != CaptureError.None)
            {
                await ShowError(error);
                return false;
            }

            btnCapture.IsEnabled = false;
            btnRepeat.IsEnabled = false;
            btnOpenClose.IsEnabled = false;
            btnAbort.IsEnabled = true;
            mnuSettings.IsEnabled = false;
            // Opening a file or a new document during a capture replaced the driver and session, so the device's result was
            // discarded and Abort stopped the emulator instead of the device (F133). Since F135 they leave the driver alone,
            // but they still replace the session, which the capture's completion would then overwrite
            mnuNew.IsEnabled = false;
            mnuOpen.IsEnabled = false;
            return true;
        }

        private async Task ShowError(CaptureError error)
        {
            switch (error)
            {
                case CaptureError.Busy:
                    await this.ShowError("Error", "Device is busy, stop the capture before starting a new one.");
                    return;
                case CaptureError.BadParams:
                    await this.ShowError("Error", "Specified parameters are incorrect. Check the documentation in the repository to validate them.");
                    return;
                case CaptureError.HardwareError:
                    await this.ShowError("Error", "Device reported error starting capture. Restart the device and try again.");
                    return;
                case CaptureError.UnexpectedError:
                    await this.ShowError("Error", "Unexpected error, restart the application and the device and try again.");
                    return;
            }
        }
        private void ScrSamplePos_PointerLeave(object? sender, Avalonia.Input.PointerEventArgs e)
        {
            tmrHideSamples.Change(2000, Timeout.Infinite);
        }
        private void ScrSamplePos_PointerEnter(object? sender, Avalonia.Input.PointerEventArgs e)
        {
            tmrHideSamples.Change(Timeout.Infinite, Timeout.Infinite);
            samplePreviewer.IsVisible = true;
        }
        private void scrSamplePos_ValueChanged(object? sender, ScrollEventArgs e)
        {
            updateSampleDisplays();
        }

        private void tkInScreen_ValueChanged(object? sender, Avalonia.AvaloniaPropertyChangedEventArgs e)
        {
            updateSampleDisplays();

        }

        private void btnJmpTrigger_Click(object? sender, RoutedEventArgs e)
        {
            if (session?.CaptureChannels != null && session != null)
                updateSamplesInDisplay((int)Math.Max(session.PreTriggerSamples - (tkInScreen.Value / 10), 0), (int)tkInScreen.Value);
        }

        private async void mnuSave_Click(object? sender, RoutedEventArgs e)
        {
            try
            {
                var sf = new SaveFileDialog();
                {
                    sf.Filters.Add(new FileDialogFilter { Name = "Logic analyzer captures", Extensions = new System.Collections.Generic.List<string> { "lac" } });
                    var file = await sf.ShowAsync(this);

                    if (string.IsNullOrWhiteSpace(file))
                        return;

                    // The clone carries the session's own pre-trigger count and loop count. They were taken from the viewer,
                    // whose PreSamples every edit sets to 0, which truncated the file (F129), and from the burst markers, whose
                    // count is LoopCount + 1 for measured bursts and 0 otherwise, which made the file unopenable (F128)
                    var sets = session.Clone();

                    ExportedCapture ex = new ExportedCapture { Settings = sets, SelectedRegions = sampleViewer.Regions };

                    File.WriteAllText(file, JsonConvert.SerializeObject(ex, new JsonConverter[] { new SampleRegion.SampleRegionConverter() }));
                    UpdateTitle(file);
                }
            }
            catch (Exception ex)
            {
                await this.ShowError("Unhandled exception", $"{ex.Message} - {ex.StackTrace}");
            }
        }

        private async void mnuOpen_Click(object? sender, RoutedEventArgs e)
        {
            try
            {
                var sf = new OpenFileDialog();
                {
                    sf.Filters.Add(new FileDialogFilter { Name = "Logic analyzer captures", Extensions = new System.Collections.Generic.List<string> { "lac" } });

                    var file = (await sf.ShowAsync(this))?.FirstOrDefault();

                    if (string.IsNullOrWhiteSpace(file))
                        return;

                    ExportedCapture? ex = null;
                    string content = File.ReadAllText(file);
                    try
                    {
                        ex = JsonConvert.DeserializeObject<ExportedCapture>(content, new JsonConverter[] { new SampleRegion.SampleRegionConverter() });
                    }
                    catch (Exception loadError)
                    {
                        // A V3.x capture stores its channels as numbers, with the names apart, which this format cannot read:
                        // V4 to V5.1 read it through this fallback, which V6 dropped (F138)
                        ex = LoadOldCapture(content);

                        // Load errors are reported: the empty catch hid them, and the file silently did not open (F137)
                        if (ex == null)
                        {
                            await this.ShowError("Cannot open file", $"The file is not a valid capture: {loadError.Message}");
                            return;
                        }
                    }

                    // A file with no settings made the session null, leaving the previous capture on screen with no session,
                    // and a click on the ruler then crashed the app (F137)
                    if (ex == null || ex.Settings == null || ex.Settings.CaptureChannels == null)
                    {
                        await this.ShowError("Cannot open file", "The file is not a valid capture: it has no capture settings.");
                        return;
                    }

                    SetSession(ex.Settings, null, file);

                    if (ex.Samples != null)
                    {
                        for(int buc = 0; buc < session.CaptureChannels.Length; buc++)
                            ExtractSamples(session.CaptureChannels[buc], buc, ex.Samples);
                    }

                    updateChannels();

                    mnuSave.IsEnabled = true;
                    mnuExport.IsEnabled = true;

                    // The connected device is kept: the file's limits come from the emulator (SessionLimitsDriver), and
                    // replacing the device's driver with it left the device connected but unusable (F135)

                    clearRegions();

                    if (ex.SelectedRegions != null)
                        addRegions(ex.SelectedRegions);

                    scrSamplePos.Maximum = session.TotalSamples - 1;

                    updateSamplesInDisplay(Math.Max(session.PreTriggerSamples - 10, 0), Math.Min(100, session.TotalSamples / 10));

                    LoadInfo();
                }
            }
            catch(Exception ex) 
            {
                await this.ShowError("Unhandled exception", $"{ex.Message} - {ex.StackTrace}");
            }
        }

        // A capture saved by V3.x, converted as V4 to V5.1 converted it; null if the content is not one (F138)
        private static ExportedCapture? LoadOldCapture(string Content)
        {
            OldExportedCapture? old;

            try
            {
                old = JsonConvert.DeserializeObject<OldExportedCapture>(Content, new JsonConverter[] { new SampleRegion.SampleRegionConverter() });
            }
            catch
            {
                return null;
            }

            if (old?.Settings == null)
                return null;

            var oldset = old.Settings;

            AnalyzerChannel[] channels = new AnalyzerChannel[oldset.CaptureChannels.Length];
            for (int buc = 0; buc < channels.Length; buc++)
                channels[buc] = new AnalyzerChannel
                {
                    ChannelName = (oldset.ChannelTexts?.Length ?? 0) > buc ? oldset.ChannelTexts![buc] : "",
                    ChannelNumber = (int)oldset.CaptureChannels[buc]
                };

            var newSettings = new CaptureSession
            {
                CaptureChannels = channels,
                Frequency = oldset.Frequency,
                PostTriggerSamples = oldset.PostTriggerSamples,
                PreTriggerSamples = oldset.PreTriggerSamples,
                LoopCount = 0,
                TriggerBitCount = oldset.TriggerBitCount,
                TriggerChannel = oldset.TriggerChannel,
                TriggerInverted = oldset.TriggerInverted,
                TriggerPattern = oldset.TriggerPattern,
                TriggerType = (TriggerType)oldset.TriggerType
            };

            return new ExportedCapture
            {
                Samples = old.Samples,
                Settings = newSettings,
                SelectedRegions = old.SelectedRegions
            };
        }

        void LoadInfo()
        {

            string triggerType = session.TriggerType.ToString();

            lblFreq.Text = String.Format("{0:n0}", session.Frequency) + " Hz";
            lblPreSamples.Text = String.Format("{0:n0}", session.PreTriggerSamples);
            lblPostSamples.Text = String.Format("{0:n0}", session.PostTriggerSamples);
            lblSamples.Text = String.Format("{0:n0}", session.TotalSamples);
            lblChannels.Text = session.CaptureChannels.Length.ToString();
            lblTrigger.Text = $"{triggerType}, channel {session.TriggerChannel + 1}";
            // A Blast capture is edge-triggered too: its value showed blank, as a zero-bit pattern (F163)
            lblValue.Text = session.TriggerType == TriggerType.Edge || session.TriggerType == TriggerType.Blast ? (session.TriggerInverted ? "Negative" : "Positive") : GenerateStringTrigger(session.TriggerPattern, session.TriggerBitCount);

            string notes = string.Join(Environment.NewLine, new[] { fillNote, lossNote }.Where(n => n != null));
            lblCaptureNotes.Text = notes;
            lblCaptureNotes.IsVisible = notes.Length > 0;
        }

        private string GenerateStringTrigger(ushort triggerPattern, int bitCount)
        {
            string value = "";
            for(int buc = 0; buc < bitCount; buc++)
                value += (triggerPattern & (1 << buc)) == 0 ? "0" : "1";
            return value;
        }

        private void sampleMarker_RegionCreated(object? sender, RegionEventArgs e)
        {
            if (e.Region == null)
                return;

            addRegion(e.Region);
        }

        private void sampleMarker_RegionDeleted(object? sender, RegionEventArgs e)
        {
            if (e.Region == null)
                return;

            removeRegion(e.Region);
        }

        private void updateUserMarkers(int? Position, int? SecondPosition = null)
        {
            string? span = Position != null && SecondPosition != null ? GetMarkerSpan(Position.Value, SecondPosition.Value) : null;

            foreach (var display in markerDisplays)
                display.SetUserMarkers(Position, SecondPosition, span);
        }

        private void addRegions(IEnumerable<SampleRegion> regions)
        {
            foreach (var display in regionDisplays)
                display.AddRegions(regions);
        }

        private void clearRegions()
        {
            foreach (var display in regionDisplays)
                display.ClearRegions();
        }

        private void addRegion(SampleRegion region)
        {
            foreach (var display in regionDisplays)
                display.AddRegion(region);
        }

        private void removeRegion(SampleRegion region)
        {
            foreach (var display in regionDisplays)
                display.RemoveRegion(region);
        }

        private void updateSamplesInDisplay(int FirstSample, int VisibleSamples)
        {
            scrSamplePos.Value = FirstSample;
            tkInScreen.Value = VisibleSamples;
            updateSampleDisplays();
        }
        private void updateSampleDisplays()
        {
            foreach (var display in sampleDisplays)
                display.UpdateVisibleSamples((int)scrSamplePos.Value, (int)tkInScreen.Value);
        }

        private void updateChannels()
        {
            sampleViewer.BeginUpdate();
            sampleViewer.PreSamples = session.PreTriggerSamples;
            sampleViewer.SetChannels(session.CaptureChannels, session.Frequency);
            // The burst markers are the session's, for a capture and for Open and New alike: set only after a capture, the
            // previous capture's stayed on an opened or new file (F136)
            sampleViewer.Bursts = session.Bursts?.Select(b => b.BurstSampleStart).ToArray();
            sampleViewer.EndUpdate();

            sampleMarker.Bursts = session.Bursts;

            // The user marker belonged to the previous session's samples (F141)
            sampleMarker.ClearUserMarker();
            updateUserMarkers(null);

            samplePreviewer.UpdateSamples(session.CaptureChannels, session.TotalSamples);
            samplePreviewer.ViewPosition = sampleViewer.FirstSample;

            channelViewer.Channels = session.CaptureChannels;

            sgManager.SetChannels(session.Frequency, session.CaptureChannels);
        }

        class PortItem
        {
            public string? Icon { get; set; }
            public required string Port { get; set; }
            public string? SerialNumber { get; set; }
        }
    }
}
