using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace SharedDriver
{
    internal static class VersionValidator
    {
        public const int MAJOR_VERSION = 6;
        public const int MINOR_VERSION = 0;

        // Upstream's 6.5 and later: its capture request has 32 channels and a 16-bit loop count, so this driver's request
        // would be read wrongly, and its captures refused or taken with other settings (U2)
        public const int UNSUPPORTED_MAJOR_VERSION = 6;
        public const int UNSUPPORTED_MINOR_VERSION = 5;

        static Regex regVersion = new Regex(".*?(V([0-9]+)_([0-9]+))$");

        public static DeviceVersion GetVersion(string? DeviceVersion)
        {
            var verMatch = regVersion.Match(DeviceVersion ?? "");

            if (verMatch == null || !verMatch.Success || !verMatch.Groups[2].Success)
                return new DeviceVersion { IsValid = false };

            int majorVer = int.Parse(verMatch.Groups[2].Value);
            int minorVer = int.Parse(verMatch.Groups[3].Value);

            bool tooNew = AtLeast(majorVer, minorVer, UNSUPPORTED_MAJOR_VERSION, UNSUPPORTED_MINOR_VERSION);

            return new DeviceVersion
            {
                Major = majorVer,
                Minor = minorVer,
                IsTooNew = tooNew,
                IsValid = AtLeast(majorVer, minorVer, MAJOR_VERSION, MINOR_VERSION) && !tooNew
            };
        }

        // Why a version whose IsValid is false is refused, for the user
        public static string GetProblem(DeviceVersion version, string? reported)
        {
            return version.IsTooNew ?
                $"Unsupported device version {reported}: firmware V{UNSUPPORTED_MAJOR_VERSION}_{UNSUPPORTED_MINOR_VERSION} and later uses a different capture request. Flash the firmware that comes with this software (V{MAJOR_VERSION}_{MINOR_VERSION})." :
                $"Invalid device version {reported}, minimum supported version: V{MAJOR_VERSION}_{MINOR_VERSION}";
        }

        static bool AtLeast(int major, int minor, int otherMajor, int otherMinor)
        {
            return major > otherMajor || (major == otherMajor && minor >= otherMinor);
        }
    }

    internal class DeviceVersion
    {
        public int Major { get; set; }
        public int Minor { get; set; }
        public bool IsValid { get; set; }
        public bool IsTooNew { get; set; }
    }
}
