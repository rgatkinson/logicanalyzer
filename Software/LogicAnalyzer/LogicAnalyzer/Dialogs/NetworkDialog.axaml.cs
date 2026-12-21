using Avalonia.Controls;
using LogicAnalyzer.Classes;
using LogicAnalyzer.Extensions;
using System;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace LogicAnalyzer.Dialogs
{
    public partial class NetworkDialog : Window
    {
        public string Address { get; private set; }
        public ushort Port { get; private set; }
        public NetworkDialog()
        {
            InitializeComponent();
            btnAccept.Click += BtnAccept_Click;
            btnCancel.Click += BtnCancel_Click;

            var settings = AppSettingsManager.GetSettings<NetworkConnectionSettings>("NetConnection.json");

            if (settings != null)
            {
                txtAddress.Text = settings.Address;
                nudPort.Value = settings.Port;
            }
        }
        protected override void OnOpened(EventArgs e)
        {
            base.OnOpened(e);
            this.FixStartupPosition();
        }
        private void BtnCancel_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        {
            this.Close(false);
        }

        private async void BtnAccept_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        {
            // An untouched box's text is null (F121)
            if (!IsValidAddress(txtAddress.Text))
            {
                await this.ShowError("Invalid address", "The specified address is not in the correct format.");
                return;
            }

            // A cleared box has no value (F122)
            if (!IsValidPort(nudPort.Value))
            {
                await this.ShowError("Invalid port", "The port must be a number from 1 to 65535.");
                return;
            }

            NetworkConnectionSettings settings = new NetworkConnectionSettings
            {
                Address = txtAddress.Text!.Trim(),
                Port = (ushort)nudPort.Value!
            };

            AppSettingsManager.PersistSettings("NetConnection.json", settings);

            this.Address = txtAddress.Text!.Trim();
            this.Port = (ushort)nudPort.Value!;
            this.Close(true);
        }

        // A dotted IPv4 address of exactly four octets and nothing else. The regular expression was unanchored and did not
        // range-check the octets, so '1.2.3.4:5000' passed, and the connection used its embedded port instead of the Port box;
        // IPAddress.TryParse alone would also take '1.2' or '7' as shorthand for an address (F68)
        internal static bool IsValidAddress(string? Address)
        {
            if (string.IsNullOrWhiteSpace(Address))
                return false;

            string text = Address.Trim();

            return text.All(c => char.IsAsciiDigit(c) || c == '.') && text.Split('.').Length == 4 &&
                IPAddress.TryParse(text, out var address) && address.AddressFamily == AddressFamily.InterNetwork;
        }

        // A port from 1 to 65535; a cleared box has no value (F68, F122)
        internal static bool IsValidPort(decimal? Port)
        {
            return Port != null && Port >= 1 && Port <= 65535 && Port == decimal.Truncate(Port.Value);
        }

    }

    public class NetworkConnectionSettings
    {
        public string? Address { get; set; }
        public ushort Port { get; set; }
    }
}
