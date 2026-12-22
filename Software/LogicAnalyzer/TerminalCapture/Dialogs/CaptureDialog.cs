using SharedDriver;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Terminal.Gui;

namespace TerminalCapture.Dialogs
{
    public class CaptureDialog : Dialog
    {
        LogicAnalyzerDriver? _driver;
        CaptureSession _session;
        string _port;

        public bool Success { get; private set; }

        // The capture finished, successfully or not, rather than being cancelled (F95)
        public bool Completed { get; private set; }

        // Why a completed capture failed, when the driver says (F95)
        public string? ErrorMessage { get; private set; }

        // Why the driver refused to start the capture; anything but None means the dialog must not be run (F94)
        public CaptureError StartError { get; private set; }

        public CaptureDialog(string COMPort, CaptureSession Session)
        {
            _session = Session;
            _port = COMPort;

            Width = 65;
            Height = 8;
            Title = "Capture";

            var lbl = new Label() { Text = "Capture in progress... Press Cancel to abort.", Y = 1, Width = Dim.Percent(100), TextAlignment = Alignment.Center, ColorScheme = Colors.ColorSchemes["TitleLabel"] };

            var cancelButton = new Button() { Text = "Cancel" };
            cancelButton.Accepting += (o, e) =>
            {
                // The capture is stopped by the Closed handler below, which also covers Esc (F93)
                Application.RequestStop(this);
            };

            cancelButton.X = Pos.Percent(50) - 3;
            cancelButton.Y = Pos.Percent(100) - 2;

            Add(lbl, cancelButton);

            // However the dialog closes (Cancel, Esc), a capture still running is stopped and its completion
            // unsubscribed: otherwise it later stops whichever window is then on top, MainWindow, ending the app (F93)
            Closed += (o, e) =>
            {
                var driver = TakeDriver();

                if (driver != null)
                {
                    driver.CaptureCompleted -= Driver_CaptureCompleted;
                    driver.StopCapture();
                    driver.Dispose();
                }
            };

            _driver = new LogicAnalyzerDriver(_port);
            // The Breadbox extensions, if the device has them: the capture then ends without the stock path's waits (U7)
            _driver.EnableBreadboxExtensions();
            _driver.CaptureCompleted += Driver_CaptureCompleted;
            StartError = _driver.StartCapture(_session);

            // Refused (bad parameters, busy, no reply): no capture will complete, so the dialog would wait forever (F94)
            if (StartError != CaptureError.None)
            {
                var driver = TakeDriver();
                driver!.CaptureCompleted -= Driver_CaptureCompleted;
                driver.Dispose();
            }
        }

        // Whichever of the completion and the dialog's closing comes first takes the driver, and cleans it up (F93)
        private LogicAnalyzerDriver? TakeDriver()
        {
            return Interlocked.Exchange(ref _driver, null);
        }

        private void Driver_CaptureCompleted(object? sender, CaptureEventArgs e)
        {
            var driver = TakeDriver();

            // The dialog has already closed, and stopped the capture (F93)
            if (driver == null)
                return;

            driver.CaptureCompleted -= Driver_CaptureCompleted;
            driver.Dispose();

            // On the UI thread: called from the driver's pool thread, RequestStop did not wake the main loop, so the dialog
            // stayed up until input arrived. RequestStop(this) rather than RequestStop(), which stops whichever window is on
            // top (F103). The result is that of the capture, not always success (F95)
            Application.Invoke(() =>
            {
                Completed = true;
                Success = e.Success;
                ErrorMessage = e.ErrorMessage;
                Application.RequestStop(this);
            });
        }
    }
}
