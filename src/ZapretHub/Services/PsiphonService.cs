using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace ZapretHub.Services;

public static class PsiphonService
{
    private static readonly object Sync = new();
    private static Process? _proc;

    public static bool IsRunning
    {
        get
        {
            lock (Sync) return _proc is { HasExited: false };
        }
    }

    public static string FindPsiphonExe(string customPath)
    {
        if (!string.IsNullOrWhiteSpace(customPath) && File.Exists(customPath)) return customPath;

        var coreDir = Path.Combine(ConfigService.AppBaseDir, "core");
        if (Directory.Exists(coreDir))
        {
            var found = Directory.GetFiles(coreDir, "psiphon*.exe").FirstOrDefault();
            if (found != null) return found;
        }

        var pf = new[]
        {
            @"C:\Program Files\Psiphon3\psiphon3.exe",
            @"C:\Program Files (x86)\Psiphon3\psiphon3.exe",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Psiphon", "psiphon3.exe")
        };
        return pf.FirstOrDefault(File.Exists) ?? "";
    }

    public static string Launch(string customPath)
    {
        var exe = FindPsiphonExe(customPath);
        if (string.IsNullOrEmpty(exe))
            throw new FileNotFoundException("Psiphon не найден. Положите официальный psiphon3.exe в папку core\\ или укажите путь вручную.");

        // Ensure Kick-only split-PAC instance and any previous manual Psiphon instance are stopped cleanly.
        KickGeoBypassService.Stop();
        Stop();
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(@"Software\Psiphon3");
            key.SetValue("SkipProxySettings", 0, RegistryValueKind.DWord);
            key.SetValue("SkipAutoConnect", 0, RegistryValueKind.DWord);
        }
        catch { }

        var proc = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe)! });
        lock (Sync) _proc = proc;
        return $"Psiphon запущен: {exe}";
    }

    public static void Stop()
    {
        Process? procToKill;
        lock (Sync)
        {
            procToKill = _proc;
            _proc = null;
        }
        if (procToKill == null) return;
        try
        {
            if (!procToKill.HasExited)
            {
                procToKill.Kill(true);
                procToKill.WaitForExit(1500);
            }
        }
        catch { }
        finally
        {
            procToKill.Dispose();
        }
    }
}
