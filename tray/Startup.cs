using System;
using System.Windows.Forms;
using Microsoft.Win32;

namespace PerformanceMonitorTray;

/// <summary>The per user login entry for the tray.</summary>
internal static class Startup
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "PerformanceMonitorTray";

    public static bool Enabled
    {
        get
        {
            using RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKey, false);
            string value = key?.GetValue(ValueName) as string;
            return !string.IsNullOrWhiteSpace(value);
        }
    }

    public static void Set(bool enabled)
    {
        using RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKey, true)
            ?? throw new InvalidOperationException("the login Run key is not writable");

        if (!enabled)
        {
            key.DeleteValue(ValueName, false);
            return;
        }

        key.SetValue(ValueName, "\"" + Application.ExecutablePath + "\"");
    }
}
