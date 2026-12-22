using Newtonsoft.Json;
using SharedDriver;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Terminal.Gui;
using TerminalCapture.Classes;
using TerminalCapture.SettingsWizard;
using static System.Collections.Specialized.BitVector32;

namespace TerminalCapture
{
    public partial class MainWindow : Window
    {
        bool _isCapturing;
        AnalyzerDeviceInfo? _deviceInfo;
        CaptureSession? _currentSession;
        bool _captured = false;

        // A capture not yet saved to a file, which closing would lose (F109)
        bool _unsaved = false;

        public MainWindow()
        {
            Colors.ColorSchemes["EditableControl"] = new ColorScheme
            {
                Normal = new Terminal.Gui.Attribute(Color.Black, Color.BrightGreen),
                Focus = new Terminal.Gui.Attribute(Color.White, Color.Black),
                HotNormal = new Terminal.Gui.Attribute(Color.Black, Color.BrightBlue),
                HotFocus = new Terminal.Gui.Attribute(Color.Black, Color.BrightRed),
            };

            Colors.ColorSchemes["TitleLabel"] = new ColorScheme
            {
                Normal = new Terminal.Gui.Attribute(Color.White, Color.BrightBlue),
                Focus = new Terminal.Gui.Attribute(Color.White, Color.BrightBlue),
                HotNormal = new Terminal.Gui.Attribute(Color.White, Color.BrightBlue),
                HotFocus = new Terminal.Gui.Attribute(Color.White, Color.BrightBlue),
            };

            Title = "Terminal Capture - LogicAnalyzer";

            MenuBar bar = new MenuBar();
            bar.Menus = new MenuBarItem[] {
                new MenuBarItem ("_File", new MenuItem [] {

                    new MenuItem ("_New", "", NewSession),
                    new MenuItem ("_Open", "", OpenSession),
                    new MenuBarItem("_Save...", new[]
                    {
                        new MenuItem("Save se_ttings", "", SaveSettings),
                        new MenuItem("Save capture as LogicAnalyzer capture", "", SaveLAC),
                        new MenuItem("Save capture as CSV", "", SaveCSV)
                    }),
                    null,
                    new MenuItem ("_Quit", "", () => Application.RequestStop())
                }),
                new MenuBarItem ("_Capture", new MenuItem [] {
                    new MenuItem ("C_onfigure", "", Configure),
                    new MenuItem ("Start Ca_pture", "", StartCapture, () => { return !this._isCapturing && _currentSession != null; })
                }),
                new MenuBarItem("_Device", new MenuItem[] {
                    new MenuItem ("_Read device info", "", ReadDeviceInfo),
                    new MenuItem ("_View device info", "", ViewDeviceInfo),
                    new MenuItem("Se_t network address", "", SetNetworkAddress)
                }),
                new MenuBarItem ("_Help", new MenuItem [] {
                    new MenuItem("H_ow to use", "", ShowHelp),
                    new MenuItem ("_About", "", () => MessageBox.Query(50, 14, "About", "Terminal Capture - LogicAnalyzer\n\nA terminal based frontend for the LogicAnalyzer project.\n\n(c) 2025\n\nAuthor: Agustín Giménez Bernad", "Ok"))
                })
            };

            Add(bar);

            // Esc and Quit both close the window: confirm first when a capture has not been saved (F109)
            Closing += (s, e) =>
            {
                if (!ConfirmDiscard("Quit"))
                    e.Cancel = true;
            };
        }

        // New, Open, Configure and Start Capture replace a capture not yet saved: ask first, as quitting does
        // (F109). False when the user keeps the capture (Cancel or Esc)
        private bool ConfirmDiscard(string action)
        {
            // Cancel is the default button (the 1): Terminal.Gui 2.0.0 returns -1 for the default one, whichever it is, so with
            // the first as the default its answer looked like Cancel
            return !_unsaved || MessageBox.Query(50, 10, "Unsaved capture", $"\nThe capture has not been saved. {action} anyway?", 1, true, action, "Cancel") == 0;
        }

        private void SaveSettings()
        {
            if (_currentSession == null)
            {
                MessageBox.ErrorQuery(50, 10, "Error", "\nNo capture settings are available.", "Ok");
                return;
            }

            using var dialog = new SaveDialog();
            dialog.Title = "Save capture settings";
            dialog.AllowedTypes = new() { new AllowedType("Capture settings", ".tcs") };
            Application.Run(dialog);

            if (!dialog.Canceled && !string.IsNullOrWhiteSpace(dialog.Path))
            {
                try
                {
                    string json = JsonConvert.SerializeObject(_currentSession.CloneSettings());
                    File.WriteAllText(dialog.Path, json);
                    MessageBox.Query("Success", "Settings saved successfully", "Ok");
                }
                catch
                {
                    MessageBox.ErrorQuery(50, 10, "Error", "\nCould not save the settings.", "Ok");
                }
            }
            
        }

        private void SaveLAC()
        {
            if (_currentSession == null || _currentSession.CaptureChannels == null || !_currentSession.CaptureChannels.Any(c => c.Samples != null && c.Samples.Length > 0))
            {
                MessageBox.ErrorQuery(50, 10, "Error", "\nNo capture is available.", "Ok");
                return;
            }
            using var dialog = new SaveDialog();
            dialog.Title = "Save capture as LogicAnalyzer capture";
            dialog.AllowedTypes.Add(new AllowedType("LogicAnalyzer capture.", ".lac"));

            Application.Run(dialog);

            if (!dialog.Canceled && !string.IsNullOrWhiteSpace(dialog.Path))
            {

                // FileName is the whole path the user chose (it is Path); combining it with Path doubled a relative
                // name, cap.lac\cap.lac (F106)
                if(!FileOperations.SaveLAC(_currentSession, dialog.FileName))
                    MessageBox.ErrorQuery(50, 10, "Error", "\nCould not save the capture.", "Ok");
                else
                {
                    _unsaved = false;
                    MessageBox.Query("Success", "Capture saved successfully", "Ok");
                }
            }
        }

        private void SaveCSV()
        {
            if (_currentSession == null || _currentSession.CaptureChannels == null || !_currentSession.CaptureChannels.Any(c => c.Samples != null && c.Samples.Length > 0))
            {
                MessageBox.ErrorQuery(50, 10, "Error", "\nNo capture is available.", "Ok");
                return;
            }
            using var dialog = new SaveDialog();
            dialog.Title = "Save capture as CSV";
            dialog.AllowedTypes.Add(new AllowedType("CSV file", ".csv"));

            Application.Run(dialog);

            if (!dialog.Canceled && !string.IsNullOrWhiteSpace(dialog.Path))
            {
                if(!FileOperations.SaveCSV(_currentSession, dialog.Path))
                    MessageBox.ErrorQuery(50, 10, "Error", "\nCould not save the capture.", "Ok");
                else
                {
                    _unsaved = false;
                    MessageBox.Query("Success", "Capture saved successfully", "Ok");
                }
            }
        }

        private void OpenSession()
        {
            if (_isCapturing)
            {
                MessageBox.ErrorQuery(50, 10, "Error", "\nCannot open a new session while capturing", "Ok");
                return;
            }

            if (!ConfirmDiscard("Open"))
                return;

            using var dialog = new OpenDialog();
            dialog.Title = "Open capture settings";
            dialog.AllowedTypes.Add(new AllowedType("Capture settings", ".tcs"));
            dialog.AllowedTypes.Add(new AllowedType("LogicAnalyzer capture", ".lac"));
            dialog.AllowsMultipleSelection = false;

            Application.Run(dialog);

            if (dialog.FilePaths != null && dialog.FilePaths.Count > 0)
            {
                // Loaded into a local first: a file that fails to load must not discard the current session (F104)
                var session = FileOperations.LoadSession(dialog.FilePaths[0]);

                if(session == null)
                    MessageBox.ErrorQuery(50, 10, "Error", "\nCould not load the capture settings.", "Ok");
                else
                {
                    _captured = false;
                    _unsaved = false;
                    _currentSession = session;
                    MessageBox.Query("Success", "Settings loaded successfully", "Ok");
                }
            }
        }

        private void NewSession()
        {
            if (_isCapturing)
            {
                MessageBox.ErrorQuery(50, 10, "Error", "\nCannot create a new session while capturing", "Ok");
                return;
            }

            if (!ConfirmDiscard("Discard"))
                return;

            _currentSession = null;
            _captured = false;
            _unsaved = false;
        }

        private void ReadDeviceInfo()
        {
            using var dialog = new Dialogs.DeviceSelectorDialog();
            Application.Run(dialog);
            if (dialog.SelectedDevice != null)
                ReadLimits(dialog.SelectedDevice);
        }

        private void ViewDeviceInfo()
        {
            if (_deviceInfo == null)
            {
                MessageBox.Query(50, 10, "Warning", "\nDevice info has not been read.", "Ok");
                return;
            }

            using var dialog = new Dialogs.DeviceInfoDialog(_deviceInfo);
            Application.Run(dialog);
        }

        private void Configure()
        {
            if (!ConfirmDiscard("Configure"))
                return;

            if (_deviceInfo == null)
            {
                MessageBox.Query(50, 10, "Warning", "\nLimits have not been read, no restriction will be enforced and the resulting configuration may not work on your device.", "Ok");
            }
            using var wizard = new ConfigurationWizard(_deviceInfo, _currentSession);

            Application.Run(wizard);

            if (wizard.Success)
            {
                // The new configuration has no samples: the capture it replaces is gone (F109)
                _currentSession = wizard.Configuration;
                _unsaved = false;
            }
        }

        private void StartCapture()
        {
            if (_currentSession == null)
            {
                MessageBox.ErrorQuery(50, 10, "Error", "\nNo capture settings are available.", "Ok");
                return;
            }

            if (!ConfirmDiscard("Capture"))
                return;

            using var dialog = new Dialogs.DeviceSelectorDialog();
            Application.Run(dialog);

            if (dialog.SelectedDevice != null)
            {
                // Set from before the driver starts the capture until the dialog has closed, which stops any capture still
                // running (F93); the finally clears it on every way out: refused, failed, cancelled, closed or thrown
                _isCapturing = true;

                try
                {
                    using var captureDialog = new Dialogs.CaptureDialog(dialog.SelectedDevice, _currentSession);

                    // A capture the driver refused never completes: report it rather than wait for it (F94)
                    if (captureDialog.StartError != CaptureError.None)
                    {
                        MessageBox.ErrorQuery(50, 10, "Error", $"\nCould not start the capture ({captureDialog.StartError}).", "Ok");
                        return;
                    }

                    Application.Run(captureDialog);
                    if (captureDialog.Success)
                    {
                        _captured = true;
                        _unsaved = true;
                        MessageBox.Query(50, 10, "Capture Complete", "Capture has completed successfully.", "Ok");
                    }
                    else if (captureDialog.Completed)
                    {
                        // A capture that completed with a failure is reported as one (F95)
                        MessageBox.ErrorQuery(50, 10, "Error", $"\nThe capture failed: {captureDialog.ErrorMessage ?? "unknown error"}.", "Ok");
                    }
                }
                catch (Exception ex) { MessageBox.ErrorQuery("Error", $"Error starting capture: {ex.Message}", "Ok"); } // with the reason (F111)
                finally
                {
                    _isCapturing = false;
                }
            }
        }

        private void SetNetworkAddress()
        {
            using var dlgDevice = new Dialogs.DeviceSelectorDialog(false);
            Application.Run(dlgDevice);
            if (dlgDevice.SelectedDevice == null)
                return;

            // A connection or protocol error is shown, rather than escaping the menu action and ending the app (F92)
            try
            {
                using var drv = new LogicAnalyzerDriver(dlgDevice.SelectedDevice);

                if (drv.DeviceVersion == null || !drv.DeviceVersion.Contains("WIFI"))
                {
                    // In a message box: Console output is hidden behind the TUI (F92)
                    MessageBox.ErrorQuery(50, 10, "Error", "\nDevice does not support WiFi. Aborting operation.", "Ok");
                    return;
                }

                using var dlgIp = new Dialogs.InputBox("Network Address", "Enter network address (IP:Port):", 40, 9);
                Application.Run(dlgIp);

                if (dlgIp.Value == null)
                    return;

                string[] ipParts = dlgIp.Value.Split(':');
                if (ipParts.Length != 2)
                {
                    MessageBox.ErrorQuery(50, 10, "Error", "\nInvalid address format.", "Ok");
                    return;
                }

                // A dotted IPv4 address of exactly four octets: TryParse alone also takes "1.2.3", "1" and IPv6, and the
                // device stores whatever it is sent, coming up unreachable at 0.0.0.0 (F68)
                if (!System.Net.IPAddress.TryParse(ipParts[0], out var address) || address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork ||
                    ipParts[0].Split('.').Length != 4)
                {
                    MessageBox.ErrorQuery(50, 10, "Error", "\nInvalid IP address.", "Ok");
                    return;
                }

                // Port 0 is not a port a client can connect to (F92, F68)
                if (!ushort.TryParse(ipParts[1], out ushort port) || port == 0)
                {
                    MessageBox.ErrorQuery(50, 10, "Error", "\nInvalid port number (1-65535).", "Ok");
                    return;
                }

                using var dlgAP = new Dialogs.InputBox("Access Point", "Enter connection string (AP:Pwd):", 40, 9);
                Application.Run(dlgAP);

                if (dlgAP.Value == null)
                    return;

                // Split at the first ':' only, so that the password may contain ':' (F92)
                var apParts = dlgAP.Value.Split(':', 2);
                if (apParts.Length != 2)
                {
                    MessageBox.ErrorQuery(50, 10, "Error", "\nInvalid access point format.", "Ok");
                    return;
                }

                if(!drv.SendNetworkConfig(apParts[0], apParts[1], ipParts[0], port))
                    MessageBox.ErrorQuery(50, 10, "Error", "\nCould not set network address.", "Ok");
                else
                    MessageBox.Query("Success", "Network address set successfully", "Ok");
            }
            catch (Exception ex)
            {
                MessageBox.ErrorQuery(50, 10, "Error", $"\nCould not set network address: {ex.Message}", "Ok");
            }
        }

        private void ShowHelp()
        {
            using var dlg = new Dialogs.HelpDialog();
            Application.Run(dlg);
        }

        private void ReadLimits(string SerialPort)
        {
            try
            {
                // Disposed however GetDeviceInfo ends: when it threw, the driver and its port were left open. Before the
                // message box, so the port is not held while it waits
                using (var driver = new LogicAnalyzerDriver(SerialPort))
                    _deviceInfo = driver.GetDeviceInfo();

                MessageBox.Query("Success", "Device info read successfully.", "Ok");
            }
            catch (Exception ex)
            {
                // With the reason (F111)
                MessageBox.ErrorQuery(50, 10, "Error", $"\nCould not read device limits: {ex.Message}", "Ok");
            }
        }
    }
}
