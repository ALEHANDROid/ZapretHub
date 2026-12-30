using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace ZapretHub.Services;

public static class InstallService
{
    public const string InstalledMarkerFile = ".installed";
    public const string UninstallRegKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\ZapretHub";
    public const string RunRegKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    public const string RunValueName = "ZapretHub";

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    public static string DefaultInstallDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "ZapretHub");

    public static string InstalledExePath => Path.Combine(DefaultInstallDir, "ZapretHub.exe");

    public static string StartMenuShortcutPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), "ZapretHub.lnk");

    public static string DesktopShortcutPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "ZapretHub.lnk");

    public static bool IsInstalled
    {
        get
        {
            var baseDir = Path.GetFullPath(ConfigService.AppBaseDir);
            if (File.Exists(Path.Combine(baseDir, InstalledMarkerFile)))
                return true;
            var pf = Path.GetFullPath(DefaultInstallDir);
            return baseDir.TrimEnd(Path.DirectorySeparatorChar)
                .Equals(pf.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
        }
    }

    public static bool IsAlreadyInstalledOnPc => File.Exists(InstalledExePath);

    public static bool IsAutostartEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegKeyPath, writable: false);
            var val = key?.GetValue(RunValueName) as string;
            return !string.IsNullOrWhiteSpace(val);
        }
        catch { return false; }
    }

    public static void SetAutostart(bool enabled, string? targetExePath = null)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunRegKeyPath);
        if (!enabled)
        {
            key.DeleteValue(RunValueName, throwOnMissingValue: false);
            return;
        }
        var exe = string.IsNullOrWhiteSpace(targetExePath)
            ? (IsInstalled ? InstalledExePath : (Environment.ProcessPath ?? Path.Combine(ConfigService.AppBaseDir, "ZapretHub.exe")))
            : targetExePath;
        key.SetValue(RunValueName, $"\"{exe}\" --minimized", RegistryValueKind.String);
    }

    public static void LaunchElevatedInstall(bool createDesktopShortcut, bool enableAutostart)
    {
        var exe = Environment.ProcessPath ?? Path.Combine(ConfigService.AppBaseDir, "ZapretHub.exe");
        var args = new StringBuilder("--install");
        args.Append($" --wait-pid {Environment.ProcessId}");
        if (createDesktopShortcut) args.Append(" --desktop");
        if (enableAutostart) args.Append(" --autostart");
        var psi = new ProcessStartInfo(exe)
        {
            Arguments = args.ToString(),
            UseShellExecute = true,
            Verb = "runas"
        };
        using var p = Process.Start(psi);
    }

    public static void LaunchElevatedUninstall(bool quiet = false)
    {
        var exe = Environment.ProcessPath ?? InstalledExePath;
        var args = quiet ? "--uninstall --quiet" : "--uninstall";
        var psi = new ProcessStartInfo(exe)
        {
            Arguments = args,
            UseShellExecute = true,
            Verb = "runas"
        };
        using var p = Process.Start(psi);
    }

    public static async Task<(bool Ok, string Message)> InstallFromCurrentAsync(
        bool createDesktopShortcut,
        bool enableAutostart,
        IProgress<string>? progress = null)
    {
        if (!ZapretServiceManager.IsAdministrator())
            return (false, "Для установки в Program Files нужны права администратора.");

        var srcDir = Path.GetFullPath(ConfigService.AppBaseDir).TrimEnd(Path.DirectorySeparatorChar);
        var dstDir = Path.GetFullPath(DefaultInstallDir).TrimEnd(Path.DirectorySeparatorChar);
        var srcExe = Path.Combine(srcDir, "ZapretHub.exe");
        var dstExe = Path.Combine(dstDir, "ZapretHub.exe");

        if (!File.Exists(srcExe))
            return (false, $"Не найден исполняемый файл: {srcExe}");

        try
        {
            progress?.Report("Подготавливаю установку в Program Files\\ZapretHub...");
            Directory.CreateDirectory(dstDir);

            var dstZapretDir = Path.Combine(dstDir, "zapret");
            var preStatus = ZapretServiceManager.GetStatus(dstZapretDir);
            var hadServiceInDst = preStatus.ServiceInstalled &&
                ZapretServiceManager.GetServiceImagePath(ZapretServiceManager.ServiceName)
                    .Contains(dstZapretDir, StringComparison.OrdinalIgnoreCase);
            var hadRunningInDst = preStatus.ServiceState.Equals("Running", StringComparison.OrdinalIgnoreCase) && hadServiceInDst;
            var preStrategy = (string.IsNullOrWhiteSpace(preStatus.StrategyName) || preStatus.StrategyName == "—")
                ? "general (EXP)"
                : preStatus.StrategyName;

            // If we are running from an existing install upgrading itself, stop other instances first
            if (!srcDir.Equals(dstDir, StringComparison.OrdinalIgnoreCase))
            {
                await TryStopExistingInstancesInDirAsync(dstDir);

                // Release locked winws2.exe / WinDivert64.sys when overwriting an existing installation
                if (hadServiceInDst || ZapretServiceManager.GetServiceImagePath(ZapretServiceManager.WinDivertServiceName)
                        .Contains(dstZapretDir, StringComparison.OrdinalIgnoreCase))
                {
                    progress?.Report("Останавливаю службу zapret на время обновления файлов...");
                    await ZapretServiceManager.RemoveServicesAsync();
                }

                // Copy main executable & README
                progress?.Report("Копирую ZapretHub.exe и компоненты...");
                CopyFileWithRetry(srcExe, dstExe);

                var readmeSrc = Path.Combine(srcDir, "README.txt");
                if (File.Exists(readmeSrc))
                    CopyFileWithRetry(readmeSrc, Path.Combine(dstDir, "README.txt"));

                // Copy core\, extensions\, tor\ cleanly (never copying data\ secrets/config)
                foreach (var sub in new[] { "core", "extensions", "tor" })
                {
                    var s = Path.Combine(srcDir, sub);
                    if (Directory.Exists(s))
                        CopyDirectoryFiltered(s, Path.Combine(dstDir, sub), skipExistingUserFiles: false);
                }

                // Copy zapret\ while preserving any pre-existing installed user lists/flags/ACTIVE fakes
                var srcZap = Path.Combine(srcDir, "zapret");
                if (Directory.Exists(srcZap))
                {
                    progress?.Report("Копирую ядро zapret2 и списки...");
                    CopyDirectoryFiltered(srcZap, Path.Combine(dstDir, "zapret"), skipExistingUserFiles: true);
                }

                // Migrate portable user state -> %LocalAppData%\ZapretHub\ (if present)
                progress?.Report("Переношу настройки в %LocalAppData%\\ZapretHub...");
                MigratePortableDataToLocalAppData(srcDir, dstDir);
            }

            // Write .installed marker so ConfigService always uses %LocalAppData%\ZapretHub
            File.WriteAllText(Path.Combine(dstDir, InstalledMarkerFile), $"installed={AppUpdaterService.GetCurrentVersion()}\r\n", Utf8NoBom);

            // Create Start Menu & optional Desktop shortcuts
            progress?.Report("Создаю ярлыки и запись в «Приложения и возможности»...");
            TryCreateShortcut(StartMenuShortcutPath, dstExe, dstDir, "ZapretHub — обход блокировок DPI/DNS и Smart Geo-Bypass");
            if (createDesktopShortcut)
                TryCreateShortcut(DesktopShortcutPath, dstExe, dstDir, "ZapretHub — обход блокировок DPI/DNS и Smart Geo-Bypass");

            // Register Add/Remove Programs entry
            RegisterUninstallEntry(dstDir, dstExe);

            // Configure autostart (HKCU\Run with --minimized — zero UAC prompt on login)
            SetAutostart(enableAutostart, dstExe);

            // Rebind/restart zapret & WinDivert services if zapret service was already installed
            var st = ZapretServiceManager.GetStatus(dstZapretDir);
            var needReinstallSvc = (hadRunningInDst || hadServiceInDst) ||
                (st.ServiceInstalled &&
                 (ZapretServiceManager.IsZapretServiceStale(dstZapretDir) || ZapretServiceManager.IsWinDivertStale(dstZapretDir)));
            if (needReinstallSvc)
            {
                progress?.Report("Перепривязываю службы zapret и WinDivert к Program Files...");
                var strat = (string.IsNullOrWhiteSpace(st.StrategyName) || st.StrategyName == "—") ? preStrategy : st.StrategyName;
                var bat = Path.Combine(dstZapretDir, strat + ".bat");
                if (!File.Exists(bat)) bat = Path.Combine(dstZapretDir, "general (EXP).bat");
                if (File.Exists(bat))
                    await ZapretServiceManager.InstallOrReinstallServiceAsync(dstZapretDir, bat);
            }

            // Launch installed copy
            progress?.Report("Запускаю установленную версию ZapretHub...");
            if (!srcDir.Equals(dstDir, StringComparison.OrdinalIgnoreCase))
            {
                using var launched = Process.Start(new ProcessStartInfo(dstExe)
                {
                    Arguments = $"--wait-pid {Environment.ProcessId}",
                    WorkingDirectory = dstDir,
                    UseShellExecute = true
                });
            }

            return (true, $"ZapretHub v{AppUpdaterService.GetCurrentVersion()} установлен в {dstDir}.");
        }
        catch (Exception ex)
        {
            return (false, $"Ошибка установки: {ex.Message}");
        }
    }

    public static async Task<(bool Ok, string Message)> UninstallAsync(bool removeUserData, bool quiet = false)
    {
        if (!ZapretServiceManager.IsAdministrator())
            return (false, "Для удаления из Program Files нужны права администратора.");

        var installDir = Path.GetFullPath(DefaultInstallDir).TrimEnd(Path.DirectorySeparatorChar);
        var localDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ZapretHub");

        try
        {
            // Stop helper processes and remove zapret/WinDivert services
            KickGeoBypassService.Stop();
            PsiphonCoreService.Stop();
            UsqueService.Stop();
            PsiphonService.Stop();
            VpnHybridService.StopHybridProxy(restoreSystemProxy: false);
            await TryStopExistingInstancesInDirAsync(installDir);
            await ZapretServiceManager.RemoveServicesAsync();

            // Disable autostart & remove shortcuts & uninstall registry key
            try { SetAutostart(false); } catch { }
            TryDeleteFile(StartMenuShortcutPath);
            TryDeleteFile(DesktopShortcutPath);
            try { Registry.LocalMachine.DeleteSubKeyTree(UninstallRegKeyPath, throwOnMissingSubKey: false); } catch { }

            if (removeUserData && Directory.Exists(localDataDir))
            {
                try { Directory.Delete(localDataDir, recursive: true); } catch { }
            }

            // Schedule self-deletion after process exits (only for the exact Program Files\ZapretHub path;
            // skip when Inno Setup's own unins000.exe is invoking us quietly so it can remove files cleanly).
            var invokedByInno = quiet && File.Exists(Path.Combine(installDir, "unins000.exe"));
            var expectedPf = Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "ZapretHub"))
                .TrimEnd(Path.DirectorySeparatorChar);
            if (!invokedByInno && installDir.Equals(expectedPf, StringComparison.OrdinalIgnoreCase) && Directory.Exists(installDir))
            {
                var scriptPath = Path.Combine(Path.GetTempPath(), $"ZapretHub_uninstall_{Guid.NewGuid():N}.ps1");
                var escDir = installDir.Replace("'", "''");
                var escSelf = scriptPath.Replace("'", "''");
                var ps = $@"$ErrorActionPreference = 'SilentlyContinue'
$pidToWait = {Environment.ProcessId}
for ($i = 0; $i -lt 40; $i++) {{
    if (-not (Get-Process -Id $pidToWait -ErrorAction SilentlyContinue)) {{ break }}
    Start-Sleep -Milliseconds 300
}}
Start-Sleep -Milliseconds 400
for ($a = 0; $a -lt 8; $a++) {{
    if (-not (Test-Path '{escDir}')) {{ break }}
    Remove-Item -Path '{escDir}' -Recurse -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 400
}}
Remove-Item -Path '{escSelf}' -Force -ErrorAction SilentlyContinue
";
                File.WriteAllText(scriptPath, ps, new UTF8Encoding(true));
                using var p = Process.Start(new ProcessStartInfo("powershell.exe",
                    $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                });
            }

            return (true, "ZapretHub удалён с ПК (службы, автозапуск, ярлыки и файлы).");
        }
        catch (Exception ex)
        {
            return (false, $"Ошибка удаления: {ex.Message}");
        }
    }

    private static void MigratePortableDataToLocalAppData(string srcPortableDir, string dstInstallDir)
    {
        var srcData = Path.Combine(srcPortableDir, "data");
        if (!Directory.Exists(srcData)) return;

        var dstData = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ZapretHub");
        Directory.CreateDirectory(dstData);

        // Migrate settings.json updating embedded paths to Program Files\ZapretHub (do not overwrite existing installed settings)
        var srcSettings = Path.Combine(srcData, "settings.json");
        var dstSettings = Path.Combine(dstData, "settings.json");
        if (File.Exists(srcSettings) && !File.Exists(dstSettings))
        {
            try
            {
                var json = File.ReadAllText(srcSettings, Encoding.UTF8);
                var settings = JsonSerializer.Deserialize<Models.HubSettings>(json);
                if (settings != null)
                {
                    settings.ZapretDir = Path.Combine(dstInstallDir, "zapret");
                    settings.PsiphonPath = Path.Combine(dstInstallDir, "core", "psiphon3.exe");
                    if (!string.IsNullOrEmpty(settings.ProxyCorePath) && settings.ProxyCorePath.StartsWith(srcPortableDir, StringComparison.OrdinalIgnoreCase))
                        settings.ProxyCorePath = Path.Combine(dstInstallDir, "core", Path.GetFileName(settings.ProxyCorePath));
                    File.WriteAllText(dstSettings, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }), Utf8NoBom);
                }
            }
            catch { }
        }

        foreach (var fileName in new[] { "usque-config.json", "psiphon.config", "server_list.dat", "tor-bridges.txt" })
        {
            var sf = Path.Combine(srcData, fileName);
            var df = Path.Combine(dstData, fileName);
            if (File.Exists(sf) && !File.Exists(df))
            {
                try { File.Copy(sf, df, overwrite: false); } catch { }
            }
        }
    }

    private static void CopyDirectoryFiltered(string srcDir, string dstDir, bool skipExistingUserFiles)
    {
        Directory.CreateDirectory(dstDir);
        foreach (var file in Directory.GetFiles(srcDir, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(srcDir, file);
            if (rel.StartsWith(@"utils\backup-zaphub\", StringComparison.OrdinalIgnoreCase) ||
                rel.StartsWith(@"utils\test results\", StringComparison.OrdinalIgnoreCase))
                continue;

            var name = Path.GetFileName(file);
            if (name.Equals("usque-config.json", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("psiphon.config", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("psiphon-runtime.config", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("server_list.dat", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("secrets.dat", StringComparison.OrdinalIgnoreCase))
                continue;

            var target = Path.Combine(dstDir, rel);
            var isUserPreserved = skipExistingUserFiles && (
                name.Contains("user", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("ACTIVE_", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".enabled", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("ipset-all.txt", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("ipset-all.txt.backup", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("targets.txt", StringComparison.OrdinalIgnoreCase));

            if (isUserPreserved && File.Exists(target))
                continue;

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            CopyFileWithRetry(file, target);
        }
    }

    private static void CopyFileWithRetry(string src, string dst)
    {
        for (int a = 0; a < 8; a++)
        {
            try
            {
                File.Copy(src, dst, overwrite: true);
                return;
            }
            catch when (a < 7)
            {
                Thread.Sleep(400);
            }
        }
    }

    private static async Task TryStopExistingInstancesInDirAsync(string installDir)
    {
        var myPid = Environment.ProcessId;
        var normDir = Path.GetFullPath(installDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var targets = new List<Process>();
        try
        {
            foreach (var p in Process.GetProcessesByName("ZapretHub"))
            {
                if (p.Id == myPid) { p.Dispose(); continue; }
                try
                {
                    var path = p.MainModule?.FileName;
                    if (!string.IsNullOrEmpty(path) && path.StartsWith(normDir, StringComparison.OrdinalIgnoreCase))
                        targets.Add(p);
                    else
                        p.Dispose();
                }
                catch { p.Dispose(); }
            }
        }
        catch { }

        if (targets.Count == 0) return;

        try
        {
            using var ev = EventWaitHandle.OpenExisting(@"Local\ZapretHub_Exit_v2");
            ev.Set();
        }
        catch { }

        foreach (var p in targets)
        {
            try
            {
                if (!p.HasExited)
                {
                    using var cts = new CancellationTokenSource(4000);
                    try { await p.WaitForExitAsync(cts.Token); } catch { }
                }
            }
            catch { }
            finally { p.Dispose(); }
        }
    }

    private static void RegisterUninstallEntry(string installDir, string exePath)
    {
        long totalBytes = 0;
        try
        {
            foreach (var f in Directory.EnumerateFiles(installDir, "*", SearchOption.AllDirectories))
            {
                try { totalBytes += new FileInfo(f).Length; } catch { }
            }
        }
        catch { }

        var sizeKb = (int)Math.Min(int.MaxValue, Math.Max(1, totalBytes / 1024));
        using var key = Registry.LocalMachine.CreateSubKey(UninstallRegKeyPath);
        key.SetValue("DisplayName", "ZapretHub", RegistryValueKind.String);
        key.SetValue("DisplayVersion", AppUpdaterService.GetCurrentVersion(), RegistryValueKind.String);
        key.SetValue("Publisher", "ZapretHub", RegistryValueKind.String);
        key.SetValue("InstallLocation", installDir, RegistryValueKind.String);
        key.SetValue("DisplayIcon", $"\"{exePath}\",0", RegistryValueKind.String);
        key.SetValue("UninstallString", $"\"{exePath}\" --uninstall", RegistryValueKind.String);
        key.SetValue("QuietUninstallString", $"\"{exePath}\" --uninstall --quiet", RegistryValueKind.String);
        key.SetValue("URLInfoAbout", "https://github.com/ALEHANDROid/ZapretHub", RegistryValueKind.String);
        key.SetValue("EstimatedSize", sizeKb, RegistryValueKind.DWord);
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
    }

    private static void TryCreateShortcut(string shortcutPath, string targetExe, string workDir, string description)
    {
        object? shell = null;
        object? shortcut = null;
        try
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null) return;
            shell = Activator.CreateInstance(shellType);
            if (shell == null) return;
            shortcut = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { shortcutPath });
            if (shortcut == null) return;
            var scType = shortcut.GetType();
            scType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, new object[] { targetExe });
            scType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, shortcut, new object[] { workDir });
            scType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, shortcut, new object[] { $"{targetExe},0" });
            scType.InvokeMember("Description", BindingFlags.SetProperty, null, shortcut, new object[] { description });
            scType.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);
        }
        catch { }
        finally
        {
            if (shortcut != null) try { System.Runtime.InteropServices.Marshal.ReleaseComObject(shortcut); } catch { }
            if (shell != null) try { System.Runtime.InteropServices.Marshal.ReleaseComObject(shell); } catch { }
        }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
