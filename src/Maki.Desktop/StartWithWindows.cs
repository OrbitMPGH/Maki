using System.Security;
using Microsoft.Win32;

namespace Maki.Desktop;

internal static class StartWithWindows
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Maki";

    public static bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(ValueName) is string;
    }

    public static void Set(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled) key.SetValue(ValueName, $"\"{LauncherPath()}\"");
        else key.DeleteValue(ValueName, throwOnMissingValue: false);
    }

    public static void RemoveForThisInstall()
    {
        var root = Path.GetDirectoryName(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar))! + Path.DirectorySeparatorChar;
        RemoveIfOurs(() => Registry.CurrentUser.OpenSubKey(RunKey, writable: true), root);
        foreach (var sid in Registry.Users.GetSubKeyNames())
            RemoveIfOurs(() => Registry.Users.OpenSubKey($@"{sid}\{RunKey}", writable: true), root);
    }

    private static void RemoveIfOurs(Func<RegistryKey?> open, string root)
    {
        try
        {
            using var key = open();
            if (key?.GetValue(ValueName) is string value && value.Trim('"').StartsWith(root, StringComparison.OrdinalIgnoreCase))
                key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException) { }
    }

    // Point Run key at Velopack's parent stub so it stays valid across current\ updates.
    private static string LauncherPath()
    {
        var exe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "Maki.exe");
        var folder = Path.GetDirectoryName(exe)!;
        if (Path.GetFileName(folder).Equals("current", StringComparison.OrdinalIgnoreCase)
            && Path.GetDirectoryName(folder) is { } root
            && File.Exists(Path.Combine(root, Path.GetFileName(exe))))
            return Path.Combine(root, Path.GetFileName(exe));

        return exe;
    }
}
