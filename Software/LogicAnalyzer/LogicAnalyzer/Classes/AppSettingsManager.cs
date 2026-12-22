using Avalonia;
using LogicAnalyzer.Dialogs;
using LogicAnalyzer.Extensions;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using SharedDriver;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using static System.Environment;

namespace LogicAnalyzer.Classes
{
    public static class AppSettingsManager
    {
        static JsonSerializerSettings jSettings = new JsonSerializerSettings { TypeNameHandling = TypeNameHandling.All, Formatting = Formatting.Indented, SerializationBinder = new SettingsBinder() };

        // With TypeNameHandling.All a $type in a settings file names the type that is built, so whoever could write the file
        // could have any type constructed. Only the types the settings are made of are allowed (F162). PixelPoint is found by
        // its name alone: its assembly changed across Avalonia versions (Avalonia.Visuals, now Avalonia.Base), and the old
        // name failed to load, resetting the window settings
        class SettingsBinder : DefaultSerializationBinder
        {
            static readonly Type[] allowedTypes = new Type[]
            {
                typeof(CaptureSession), typeof(AnalyzerChannel), typeof(BurstInfo), typeof(KnownDevice), typeof(KnownDeviceEntry),
                typeof(NetworkConnectionSettings), typeof(WindowExtensions.AppConfig), typeof(PixelPoint), typeof(ProfilesSet), typeof(Profile),
                typeof(ProfileDecoder), typeof(ProfileDecoderOption), typeof(ProfileDecoderChannel)
            };

            public override Type BindToType(string? assemblyName, string typeName)
            {
                if (typeName == typeof(PixelPoint).FullName)
                    return typeof(PixelPoint);

                var type = base.BindToType(assemblyName, typeName);

                if (!IsAllowed(type))
                    throw new JsonSerializationException($"Type '{typeName}' is not allowed in a settings file.");

                return type;
            }

            static bool IsAllowed(Type type)
            {
                if (type.IsArray)
                    return IsAllowed(type.GetElementType()!);

                if (type.IsGenericType)
                {
                    var definition = type.GetGenericTypeDefinition();

                    return (definition == typeof(List<>) || definition == typeof(Dictionary<,>) || definition == typeof(Nullable<>)) &&
                        type.GetGenericArguments().All(IsAllowed);
                }

                return type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(object) || allowedTypes.Contains(type);
            }
        }

        public static T? GetSettings<T>(string FileName) where T : class
        {
            try
            {
                string path = GetFilePath(FileName);

                if(!File.Exists(path))
                    return null;

                string content = File.ReadAllText(path);
                var settings = JsonConvert.DeserializeObject<T>(content, jSettings);
                return settings;
            }
            catch { return null; }
        }
        public static bool PersistSettings(string FileName, object Settings)
        {
            try
            {
                string path = GetFilePath(FileName);
                var data = JsonConvert.SerializeObject(Settings, jSettings);
                File.WriteAllText(path, data);
                return true;
            }
            catch { return false; }
        }

        private static string GetFilePath(string FileName)
        {
            string appData = Path.Combine(Environment.GetFolderPath(SpecialFolder.ApplicationData, SpecialFolderOption.DoNotVerify), "LogicAnalyzer");
            Directory.CreateDirectory(appData);
            return Path.Combine(appData, FileName);
        }
    }
}
