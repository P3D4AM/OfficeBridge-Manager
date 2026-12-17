using System.Runtime.InteropServices;
using System.Security.Principal;
using OfficeBridgeManager.Core.Abstractions;

namespace OfficeBridgeManager.Infrastructure.Windows;

/// <summary>Gathers Windows OS and elevation info (displayed in the wizard).</summary>
public sealed class SystemProbe : ISystemProbe
{
    public WindowsSystemInfo GetWindowsInfo()
    {
        var version = Environment.OSVersion.Version;
        var caption = version.Build >= 22000
            ? "Windows 11"
            : version.Build >= 10240
                ? "Windows 10 / Windows Server"
                : "Windows (نسخه نامشخص)";

        var elevated = OperatingSystem.IsWindows() && IsElevated();

        return new WindowsSystemInfo(
            caption,
            version.ToString(),
            version.Build.ToString(System.Globalization.CultureInfo.InvariantCulture),
            RuntimeInformation.OSArchitecture.ToString(),
            Environment.Is64BitOperatingSystem,
            elevated);
    }

    private static bool IsElevated()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }
}
