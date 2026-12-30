using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace ZapretHub.Services;

public static class PsiphonService
{
    private const string PsiphonRegPath = @"Software\Psiphon3";
    private static readonly object Sync = new();
    private static Process? _proc;
    private static CancellationTokenSource? _hideCts;
    private static bool _hasRegBackup;
    private static object? _origSkipProxy;
    private static object? _origSkipAuto;
    private static object? _origSkipBrowser;
    private static object? _origUiPlacement;

    public static bool IsRunning
    {
        get
        {
            lock (Sync)
            {
                try { return _proc is { HasExited: false }; }
                catch { return false; }
            }
        }
    }

    public static string FindPsiphonExe(string customPath)
    {
        if (!string.IsNullOrWhiteSpace(customPath) &&
            customPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
            File.Exists(customPath))
        {
            var customName = Path.GetFileName(customPath);
            if (!customName.StartsWith("psiphon-tunnel-core", StringComparison.OrdinalIgnoreCase))
                return customPath;
        }

        // Prefer exact embedded psiphon3.exe — never match psiphon-tunnel-core*.exe alphabetically!
        var embedded = ConfigService.EmbeddedPsiphonPath;
        if (File.Exists(embedded)) return embedded;

        var coreDir = Path.Combine(ConfigService.AppBaseDir, "core");
        if (Directory.Exists(coreDir))
        {
            var found = Directory.GetFiles(coreDir, "psiphon*.exe")
                .FirstOrDefault(f => !Path.GetFileName(f).StartsWith("psiphon-tunnel-core", StringComparison.OrdinalIgnoreCase));
            if (found != null) return found;
        }

        var pf = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Psiphon3", "psiphon3.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Psiphon3", "psiphon3.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Psiphon", "psiphon3.exe")
        };
        return pf.FirstOrDefault(File.Exists) ?? "";
    }

    public static string Launch(string customPath, bool hideWindow = true)
    {
        var exe = FindPsiphonExe(customPath);
        if (string.IsNullOrEmpty(exe))
            throw new FileNotFoundException("Psiphon не найден. Положите официальный psiphon3.exe в папку core\\ или укажите путь вручную.");

        KickGeoBypassService.Stop();
        Stop();

        try
        {
            lock (Sync)
            {
                if (!_hasRegBackup)
                {
                    using var readKey = Registry.CurrentUser.OpenSubKey(PsiphonRegPath, false);
                    _origSkipProxy = readKey?.GetValue("SkipProxySettings");
                    _origSkipAuto = readKey?.GetValue("SkipAutoConnect");
                    _origSkipBrowser = readKey?.GetValue("SkipBrowser");
                    _origUiPlacement = readKey?.GetValue("UIWindowPlacement");
                    _hasRegBackup = true;
                }
            }
            using var key = Registry.CurrentUser.CreateSubKey(PsiphonRegPath);
            key.SetValue("SkipProxySettings", 0, RegistryValueKind.DWord);
            key.SetValue("SkipAutoConnect", 0, RegistryValueKind.DWord);
            key.SetValue("SkipBrowser", 1, RegistryValueKind.DWord);
            if (hideWindow)
                key.SetValue("UIWindowPlacement", "{\"rcNormalPosition.bottom\":600,\"rcNormalPosition.left\":100,\"rcNormalPosition.right\":600,\"rcNormalPosition.top\":100,\"showCmd\":2}", RegistryValueKind.String);
        }
        catch { }

        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = true,
            WorkingDirectory = Path.GetDirectoryName(exe)!,
            WindowStyle = hideWindow ? ProcessWindowStyle.Minimized : ProcessWindowStyle.Normal
        };
        var proc = Process.Start(psi) ?? throw new InvalidOperationException("Не удалось запустить psiphon3.exe.");

        proc.Exited += (_, _) =>
        {
            bool owned;
            lock (Sync)
            {
                owned = ReferenceEquals(_proc, proc);
                if (owned) _proc = null;
            }
            try { proc.Dispose(); } catch { }
            if (owned) RestoreRegistry();
        };
        proc.EnableRaisingEvents = true;

        CancellationTokenSource? hideCts = hideWindow && !proc.HasExited
            ? KickGeoBypassService.StartHideWindowLoop((uint)proc.Id)
            : null;

        lock (Sync)
        {
            _proc = proc;
            _hideCts = hideCts;
        }
        return hideWindow ? $"Psiphon запущен (скрытый режим): {exe}" : $"Psiphon запущен: {exe}";
    }

    public static void Stop()
    {
        Process? procToKill;
        CancellationTokenSource? hideCts;
        lock (Sync)
        {
            procToKill = _proc;
            _proc = null;
            hideCts = _hideCts;
            _hideCts = null;
        }
        try { hideCts?.Cancel(); } catch { }
        FileIo.KillAndDispose(ref procToKill, 1500);
        RestoreRegistry();
    }

    private static void RestoreRegistry()
    {
        bool hadBackup;
        object? sp, sa, sb, wp;
        lock (Sync)
        {
            hadBackup = _hasRegBackup;
            sp = _origSkipProxy;
            sa = _origSkipAuto;
            sb = _origSkipBrowser;
            wp = _origUiPlacement;
            _hasRegBackup = false;
        }
        if (!hadBackup) return;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PsiphonRegPath, true);
            if (key == null) return;
            if (sp == null) key.DeleteValue("SkipProxySettings", false); else key.SetValue("SkipProxySettings", sp, RegistryValueKind.DWord);
            if (sa == null) key.DeleteValue("SkipAutoConnect", false); else key.SetValue("SkipAutoConnect", sa, RegistryValueKind.DWord);
            if (sb == null) key.DeleteValue("SkipBrowser", false); else key.SetValue("SkipBrowser", sb, RegistryValueKind.DWord);
            if (wp == null) key.DeleteValue("UIWindowPlacement", false); else key.SetValue("UIWindowPlacement", wp, RegistryValueKind.String);
        }
        catch { }
    }
}
