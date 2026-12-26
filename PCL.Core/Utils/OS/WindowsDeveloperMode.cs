using System;
using System.Diagnostics;
using System.IO;
using System.Security;
using Microsoft.Win32;

namespace PCL.Core.Utils.OS;

public enum DeveloperModeStatus { Enabled, Disabled, SideloadOnly, Managed, Unknown }

public static class WindowsDeveloperMode
{
    private const string Policy = @"SOFTWARE\Policies\Microsoft\Windows\Appx";
    private const string Local = @"SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock";

    public static DeveloperModeStatus Read() => Read((path, name) =>
    {
        using var key = Registry.LocalMachine.OpenSubKey(path);
        return key?.GetValue(name);
    });

    internal static DeveloperModeStatus Read(Func<string, string, object?> readValue)
    {
        try
        {
            // 组策略优先；允许旁加载签名包不等于允许以开发模式注册解包目录。
            const string developer = "AllowDevelopmentWithoutDevLicense";
            const string sideload = "AllowAllTrustedApps";
            if (readValue(Policy, developer) is { } policy)
                return policy switch { 1 => DeveloperModeStatus.Enabled, 0 => DeveloperModeStatus.Managed, _ => DeveloperModeStatus.Unknown };
            return readValue(Local, developer) switch
            {
                1 => DeveloperModeStatus.Enabled,
                0 or null when (readValue(Policy, sideload) ?? readValue(Local, sideload)) is 1 => DeveloperModeStatus.SideloadOnly,
                0 or null => DeveloperModeStatus.Disabled,
                _ => DeveloperModeStatus.Unknown
            };
        }
        catch (Exception ex) when (ex is IOException or SecurityException or UnauthorizedAccessException)
        {
            return DeveloperModeStatus.Unknown;
        }
    }

    public static void OpenSettings()
    {
        using var settings = Process.Start(new ProcessStartInfo("ms-settings:developers") { UseShellExecute = true });
    }
}
