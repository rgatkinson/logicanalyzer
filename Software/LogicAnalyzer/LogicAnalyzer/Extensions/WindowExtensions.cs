using Avalonia;
using Avalonia.Controls;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using System.IO;
using Newtonsoft.Json;
using System.Text.Json;
using static System.Environment;
using LogicAnalyzer.Classes;
using MsBox.Avalonia;
using MsBox.Avalonia.Enums;

namespace LogicAnalyzer.Extensions
{
    public static class WindowExtensions
    {
        static AppConfig config;
        static WindowExtensions()
        {
            var cfg = AppSettingsManager.GetSettings<AppConfig>("AppConfig.json");
            config = cfg ?? new AppConfig();
        }
        public static void FixStartupPosition(this Window windowToFix)
        {
            /*
            if (OperatingSystem.IsWindows())
            {
                // Not needed for Windows
                return;
            }

            var scale = windowToFix.PlatformImpl?.DesktopScaling ?? 1.0;
            var pOwner = windowToFix.Owner?.PlatformImpl;
            if (pOwner != null)
            {
                scale = pOwner.DesktopScaling;
            }
            var rect = new PixelRect(PixelPoint.Origin,
                PixelSize.FromSize(windowToFix.ClientSize, scale));
            if (windowToFix.WindowStartupLocation == WindowStartupLocation.CenterScreen)
            {
                var screen = windowToFix.Screens.ScreenFromPoint(pOwner?.Position ?? windowToFix.Position);
                if (screen == null)
                {
                    return;
                }
                windowToFix.Position = screen.WorkingArea.CenterRect(rect).Position;
            }
            else
            {
                if (pOwner == null ||
                    windowToFix.WindowStartupLocation != WindowStartupLocation.CenterOwner)
                {
                    return;
                }
                windowToFix.Position = new PixelRect(pOwner.Position,
                    PixelSize.FromSize(pOwner.ClientSize, scale)).CenterRect(rect).Position;
            }
            */
        }
        public static async Task ShowError(this Window Window, string Title, string Text)
        {
            var box = MessageBoxManager.GetMessageBoxStandard(Title, Text, icon: MsBox.Avalonia.Enums.Icon.Error);

            await ShowBox(box, Window);
        }
        public static async Task ShowInfo(this Window Window, string Title, string Text)
        {
            var box = MessageBoxManager.GetMessageBoxStandard(Title, Text, icon: MsBox.Avalonia.Enums.Icon.Info);

            await ShowBox(box, Window);
        }
        public static async Task<bool> ShowConfirm(this Window Window, string Title, string Text)
        {
            var box = MessageBoxManager.GetMessageBoxStandard(Title, Text, @enum: MsBox.Avalonia.Enums.ButtonEnum.YesNo, icon: MsBox.Avalonia.Enums.Icon.Warning);

            var result = await ShowBox(box, Window);

            // Only Yes confirms: closing the box with X or Alt+F4 returns None, which went ahead as a Yes (F150)
            return result == ButtonResult.Yes;
        }

        // The box is modal to the window, so that the window cannot be used while it is open: with an ownerless box the user
        // could, say, close the device and then confirm an action on it (F116). A window not shown yet (the main window's
        // constructor reports decoder errors) cannot own a dialog, so its box is shown on its own
        static Task<ButtonResult> ShowBox(MsBox.Avalonia.Base.IMsBox<ButtonResult> Box, Window Owner)
        {
            if (Owner != null && Owner.IsVisible)
                return Box.ShowWindowDialogAsync(Owner);

            return Box.ShowAsync();
        }

        public static void SaveSettings(this Window Window, IEnumerable<string> Properties)
        {
            Dictionary<string, object> settings = new Dictionary<string, object>();

            foreach (var prop in Properties)
                settings.Add(prop, GetPropertyValue(Window, prop));

            config.WindowSettings[Window.GetType().FullName] = settings;

            AppSettingsManager.PersistSettings("AppConfig.json", config);
        }
        public static bool RestoreSettings(this Window Window, IEnumerable<string> Properties) 
        {
            string type = Window.GetType().FullName;

            if (!config.WindowSettings.ContainsKey(type))
                return false;

            var settings = config.WindowSettings[type];

            // Only the properties asked for are restored (F155)
            var properties = Properties.ToHashSet();
            var startupPosition = Window.Position;

            foreach (var typePair in settings)
            {
                if (!properties.Contains(typePair.Key))
                    continue;

                // A window closed while minimized would reopen minimized (F155)
                if (typePair.Key == nameof(Window.WindowState) && typePair.Value is long state && state == (long)WindowState.Minimized)
                    continue;

                try
                {
                    SetPropertyValue(Window, typePair.Key, typePair.Value);
                }
                catch { }
            }

            // A position on no screen (a monitor since removed, or Windows' -32000 of a minimized window) would reopen the
            // window out of sight: it keeps its startup position instead (F155). The point tested is inside the title bar,
            // as the window's corner lies a few pixels off the screen when it is snapped to an edge; a maximized window is
            // placed by the system
            var titlePoint = new PixelPoint(Window.Position.X + 50, Window.Position.Y + 10);

            if (Window.WindowState == WindowState.Normal && !Window.Screens.All.Any(s => s.WorkingArea.Contains(titlePoint)))
                Window.Position = startupPosition;

            return true;
        }
        private static object GetPropertyValue(object Source, string PropertyName)
        {
            object obj = Source;

            var _propertyNames = PropertyName.Split('.');

            for (var i = 0; i < _propertyNames.Length; i++)
            {
                if (obj != null)
                {
                    var _propertyInfo = obj.GetType().GetProperty(_propertyNames[i]);
                    if (_propertyInfo != null)
                        obj = _propertyInfo.GetValue(obj);
                    else
                        obj = null;
                }
            }

            return obj;
        }

        private static void SetPropertyValue(object Source, string PropertyName, object Value)
        {
            object obj = Source;

            var _propertyNames = PropertyName.Split('.');

            PropertyInfo prop = null;

            for (var i = 0; i < _propertyNames.Length - 1; i++)
            {
                prop = obj.GetType().GetProperty(_propertyNames[i]);
                obj = prop.GetValue(obj);
            }
            prop = obj.GetType().GetProperty(_propertyNames.Last());

            if (prop.PropertyType.IsEnum)
            {
                var val = (int)(long)Value;
                prop.SetValue(obj, val, null);
            }
            else
                prop.SetValue(obj, Value, null);
        }

        // Internal so that AppSettingsManager's binder can allow it (F162)
        internal class AppConfig
        {
            public string AppName { get; set; } = Assembly.GetEntryAssembly().FullName;
            public Dictionary<string, Dictionary<string, object>> WindowSettings { get; set; } = new Dictionary<string, Dictionary<string, object>>();
        }
    }
}
