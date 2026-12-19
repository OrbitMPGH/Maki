using System.ComponentModel;
using System.Diagnostics;
using Velopack;

namespace Maki.Desktop;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        var firstRun = false;
        // Must run first: Velopack exits inside Run() for install/update/uninstall hooks.
        VelopackApp.Build()
            .OnAfterInstallFastCallback(_ => StartWithWindows.Set(true))
            .OnFirstRun(_ => firstRun = true)
            .OnBeforeUninstallFastCallback(_ => { StartWithWindows.RemoveForThisInstall(); StopRunningCopies(); })
            .Run();

        using var single = new Mutex(initiallyOwned: true, @"Local\Maki.Desktop", out var first);
        if (!first)
        {
            OpenWhenReady(DesktopPaths.BaseUrl());
            return;
        }

        ApplicationConfiguration.Initialize();
        Application.Run(new TrayApp(firstRun));
    }

    private static void OpenWhenReady(string baseUrl)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var response = http.GetAsync($"{baseUrl}/initialize.json").GetAwaiter().GetResult();
                if (response.IsSuccessStatusCode) break;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { }
            Thread.Sleep(500);
        }

        Process.Start(new ProcessStartInfo($"{baseUrl}/") { UseShellExecute = true });
    }

    private static void StopRunningCopies()
    {
        var folder = Path.GetDirectoryName(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar))!;
        if (!folder.EndsWith(Path.DirectorySeparatorChar)) folder += Path.DirectorySeparatorChar;

        static bool Inside(Process p, string dir)
        {
            try { return p.MainModule?.FileName.StartsWith(dir, StringComparison.OrdinalIgnoreCase) == true; }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { return false; }
        }

        foreach (var tray in Process.GetProcessesByName("Maki").Where(p => p.Id != Environment.ProcessId && Inside(p, folder)))
            tray.Kill();

        var deadline = DateTime.UtcNow.AddSeconds(20);
        foreach (var server in Process.GetProcessesByName("Maki.Api").Where(p => Inside(p, folder)))
        {
            var left = deadline - DateTime.UtcNow;
            if (left <= TimeSpan.Zero || !server.WaitForExit(left)) server.Kill();
        }
    }
}
