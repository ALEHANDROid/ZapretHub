using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security;
using System.Security.Principal;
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
    public const string AutostartTaskName = "ZapretHub";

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

    private static readonly string[] PreservedUserFiles =
    {
        "list-general-user.txt",
        "list-exclude-user.txt",
        "ipset-exclude-user.txt",
        "ipset-all.txt",
        "ipset-all.txt.backup",
        "targets.txt"
    };

    public static bool IsAutostartEnabled() =>
        IsAutostartEnabledAsync().GetAwaiter().GetResult();

    public static async Task<bool> IsAutostartEnabledAsync()
    {
        try
        {
            var res = await ProcessRunner.RunAsync(
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "schtasks.exe"),
                new[] { "/Query", "/TN", AutostartTaskName },
                timeoutMs: 4000).ConfigureAwait(false);
            return res.ExitCode == 0;
        }
        catch { return false; }
    }

    public static void SetAutostart(bool enabled, string? targetExePath = null) =>
        SetAutostartAsync(enabled, targetExePath).GetAwaiter().GetResult();

    public static async Task SetAutostartAsync(bool enabled, string? targetExePath = null)
    {
        // Always remove legacy HKCU\Run entry (Windows skips Run entries for requireAdministrator manifests)
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegKeyPath, writable: true);
            key?.DeleteValue(RunValueName, throwOnMissingValue: false);
        }
        catch { }

        var schtasks = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "schtasks.exe");
        if (!enabled)
        {
            var delRes = await ProcessRunner.RunAsync(
                schtasks,
                new[] { "/Delete", "/TN", AutostartTaskName, "/F" },
                timeoutMs: 6000).ConfigureAwait(false);
            if (delRes.ExitCode != 0 && !delRes.StdErr.Contains("cannot find", StringComparison.OrdinalIgnoreCase) &&
                !delRes.StdErr.Contains("не удается найти", StringComparison.OrdinalIgnoreCase) &&
                !delRes.StdErr.Contains("does not exist", StringComparison.OrdinalIgnoreCase))
            {
                if (await IsAutostartEnabledAsync().ConfigureAwait(false))
                    throw new InvalidOperationException($"Не удалось удалить задачу автозапуска: {delRes.StdErr}");
            }
            return;
        }

        if (!ZapretServiceManager.IsAdministrator())
            throw new InvalidOperationException("Для создания задачи автозапуска с повышенными правами требуются права администратора.");

        var exe = string.IsNullOrWhiteSpace(targetExePath)
            ? (IsInstalled ? InstalledExePath : (Environment.ProcessPath ?? Path.Combine(ConfigService.AppBaseDir, "ZapretHub.exe")))
            : targetExePath;
        var fullExe = Path.GetFullPath(exe);
        var workDir = Path.GetDirectoryName(fullExe) ?? ConfigService.AppBaseDir;

        string userId;
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            userId = id.Name;
        }
        catch
        {
            userId = Environment.UserName;
        }

        var xml = $@"<?xml version=""1.0"" encoding=""UTF-16""?>
<Task version=""1.4"" xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task"">
  <RegistrationInfo>
    <Description>Автозапуск ZapretHub в трее при входе в систему</Description>
  </RegistrationInfo>
  <Triggers>
    <LogonTrigger>
      <Enabled>true</Enabled>
      <UserId>{SecurityElement.Escape(userId)}</UserId>
    </LogonTrigger>
  </Triggers>
  <Principals>
    <Principal id=""Author"">
      <UserId>{SecurityElement.Escape(userId)}</UserId>
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>HighestAvailable</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>true</AllowHardTerminate>
    <StartWhenAvailable>false</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>false</Hidden>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>7</Priority>
  </Settings>
  <Actions Context=""Author"">
    <Exec>
      <Command>{SecurityElement.Escape(fullExe)}</Command>
      <Arguments>--minimized</Arguments>
      <WorkingDirectory>{SecurityElement.Escape(workDir)}</WorkingDirectory>
    </Exec>
  </Actions>
</Task>";

        var tempXml = Path.Combine(Path.GetTempPath(), $"ZapretHub_task_{Guid.NewGuid():N}.xml");
        try
        {
            File.WriteAllText(tempXml, xml, Encoding.Unicode);
            var res = await ProcessRunner.RunAsync(
                schtasks,
                new[] { "/Create", "/TN", AutostartTaskName, "/XML", tempXml, "/F" },
                timeoutMs: 8000).ConfigureAwait(false);
            if (res.ExitCode != 0)
            {
                var err = !string.IsNullOrEmpty(res.StdErr) ? res.StdErr : res.StdOut;
                throw new InvalidOperationException($"schtasks завершился с кодом {res.ExitCode}: {err}");
            }
        }
        finally
        {
            try { if (File.Exists(tempXml)) File.Delete(tempXml); } catch { }
        }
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

    private static void LogInstallStep(string step)
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ZapretHub");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "install.log"), $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {step}\r\n", Utf8NoBom);
        }
        catch { }
    }

    public static Task<(bool Ok, string Message)> InstallFromCurrentAsync(
        bool createDesktopShortcut,
        bool enableAutostart,
        IProgress<string>? progress = null) =>
        Task.Run(() => InstallFromCurrentCoreAsync(createDesktopShortcut, enableAutostart, progress));

    private static async Task<(bool Ok, string Message)> InstallFromCurrentCoreAsync(
        bool createDesktopShortcut,
        bool enableAutostart,
        IProgress<string>? progress)
    {
        if (!ZapretServiceManager.IsAdministrator())
            return (false, "Для установки в Program Files нужны права администратора.");

        var srcDir = Path.GetFullPath(ConfigService.AppBaseDir).TrimEnd(Path.DirectorySeparatorChar);
        var dstDir = Path.GetFullPath(DefaultInstallDir).TrimEnd(Path.DirectorySeparatorChar);
        // Browsers may rename repeated downloads to "ZapretHub (1).exe".
        var srcExe = Environment.ProcessPath ?? Path.Combine(srcDir, "ZapretHub.exe");
        var portable = ConfigService.IsPortableMode;
        var dstExe = Path.Combine(dstDir, "ZapretHub.exe");

        if (!File.Exists(srcExe))
            return (false, $"Не найден исполняемый файл: {srcExe}");

        try
        {
            LogInstallStep("start");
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

            // When running from portable or a different directory, stop existing installed instances first
            if (!srcDir.Equals(dstDir, StringComparison.OrdinalIgnoreCase))
            {
                await TryStopExistingInstancesInDirAsync(dstDir).ConfigureAwait(false);

                // Release locked winws2.exe / WinDivert64.sys when overwriting an existing installation
                if (portable && (hadServiceInDst || ZapretServiceManager.GetServiceImagePath(ZapretServiceManager.WinDivertServiceName)
                        .Contains(dstZapretDir, StringComparison.OrdinalIgnoreCase)))
                {
                    LogInstallStep("remove_old_services");
                    progress?.Report("Останавливаю службу zapret на время обновления файлов...");
                    await ZapretServiceManager.RemoveServicesAsync().WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                }

                // Copy main executable & README
                LogInstallStep("copy_exe_and_core");
                progress?.Report("Копирую ZapretHub.exe и компоненты...");
                // Local SDK builds launched via ZapretHub.cmd need their managed files.
                // A published single-file application has no external entry assembly.
                var entryDll = Path.Combine(srcDir, "ZapretHub.dll");
                if (File.Exists(entryDll) && AppContext.GetData("APP_CONTEXT_DEPS_FILES") is string deps &&
                    deps.Split(';').Contains(Path.Combine(srcDir, "ZapretHub.deps.json"), StringComparer.OrdinalIgnoreCase))
                {
                    foreach (var name in new[] { "ZapretHub.dll", "ZapretHub.deps.json", "ZapretHub.runtimeconfig.json" })
                        CopyFileWithRetry(Path.Combine(srcDir, name), Path.Combine(dstDir, name));
                }
                CopyFileWithRetry(srcExe, dstExe);
                if (!portable && !ConfigService.CanStartZapret(dstZapretDir) &&
                    ZapretUpdaterService.HasVerifiedLocalArchive(srcDir))
                {
                    var archive = ZapretUpdaterService.FirstRunArchive;
                    CopyFileWithRetry(Path.Combine(srcDir, archive), Path.Combine(dstDir, archive));
                }

                // A standalone EXE may live in Downloads next to unrelated data and programs.
                if (portable)
                {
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
                        LogInstallStep("copy_zapret");
                        progress?.Report("Копирую ядро zapret2 и списки...");
                        CopyDirectoryFiltered(srcZap, Path.Combine(dstDir, "zapret"), skipExistingUserFiles: true);
                    }

                    // Migrate portable user state -> %LocalAppData%\ZapretHub\ (replacing stale settings if old ZapretDir no longer exists)
                    LogInstallStep("migrate_data");
                    progress?.Report("Переношу настройки в %LocalAppData%\\ZapretHub...");
                    MigratePortableDataToLocalAppData(srcDir, dstDir);
                }
            }

            // Write .installed marker so ConfigService always uses %LocalAppData%\ZapretHub
            FileIo.WriteAllTextAtomic(
                Path.Combine(dstDir, InstalledMarkerFile),
                $"installed={AppUpdaterService.GetCurrentVersion()}\r\n",
                Utf8NoBom);

            // Create Start Menu & optional Desktop shortcuts
            LogInstallStep("shortcuts_and_reg");
            progress?.Report("Создаю ярлыки и запись в «Приложения и возможности»...");
            TryCreateShortcut(StartMenuShortcutPath, dstExe, dstDir, "ZapretHub — обход блокировок DPI/DNS и Smart Geo-Bypass");
            if (createDesktopShortcut)
                TryCreateShortcut(DesktopShortcutPath, dstExe, dstDir, "ZapretHub — обход блокировок DPI/DNS и Smart Geo-Bypass");

            // Register Add/Remove Programs entry
            RegisterUninstallEntry(dstDir, dstExe);

            // Configure autostart via Task Scheduler (HighestAvailable — zero UAC prompt on login)
            LogInstallStep($"set_autostart={enableAutostart}");
            await SetAutostartAsync(enableAutostart, dstExe).ConfigureAwait(false);

            // Rebind/restart zapret & WinDivert services if zapret service was already installed
            var st = ZapretServiceManager.GetStatus(dstZapretDir);
            var needReinstallSvc = (hadRunningInDst || hadServiceInDst) ||
                (st.ServiceInstalled &&
                 (ZapretServiceManager.IsZapretServiceStale(dstZapretDir) || ZapretServiceManager.IsWinDivertStale(dstZapretDir)));
            if (portable && needReinstallSvc)
            {
                LogInstallStep("rebind_services_start");
                progress?.Report("Перепривязываю службы zapret и WinDivert к Program Files...");
                var strat = (string.IsNullOrWhiteSpace(st.StrategyName) || st.StrategyName == "—") ? preStrategy : st.StrategyName;
                var bat = Path.Combine(dstZapretDir, strat + ".bat");
                if (!File.Exists(bat)) bat = Path.Combine(dstZapretDir, "general (EXP).bat");
                if (File.Exists(bat))
                {
                    try
                    {
                        var (svcOk, svcLog) = await ZapretServiceManager.InstallOrReinstallServiceAsync(dstZapretDir, bat)
                            .WaitAsync(TimeSpan.FromSeconds(45))
                            .ConfigureAwait(false);
                        if (svcOk && !preStatus.ServiceState.Equals("Running", StringComparison.OrdinalIgnoreCase))
                            await ZapretServiceManager.StopServiceAsync().ConfigureAwait(false);
                        LogInstallStep($"rebind_services_done ok={svcOk}");
                        if (!svcOk) LogInstallStep($"rebind_services_warn: {NetworkHelpers.Truncate(svcLog, 200)}");
                    }
                    catch (TimeoutException)
                    {
                        LogInstallStep("rebind_services_timeout");
                    }
                }
            }

            // Launch installed copy
            LogInstallStep("launch_installed");
            progress?.Report("Запускаю установленную версию ZapretHub...");
            if (!srcDir.Equals(dstDir, StringComparison.OrdinalIgnoreCase))
            {
                using var launched = Process.Start(new ProcessStartInfo(dstExe)
                {
                    Arguments = $"--wait-pid {Environment.ProcessId}",
                    WorkingDirectory = dstDir,
                    UseShellExecute = true
                });
                LogInstallStep($"launched_pid={launched?.Id ?? -1}");
            }

            LogInstallStep("done");
            return (true, $"ZapretHub v{AppUpdaterService.GetCurrentVersion()} установлен в {dstDir}.");
        }
        catch (Exception ex)
        {
            LogInstallStep($"error: {ex.Message}");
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
            // Stop helper processes, clear stale owned proxy/PAC, and remove zapret/WinDivert services
            GameTunnelService.Stop();
            KickGeoBypassService.Stop();
            KickGeoBypassService.CleanupStalePacOnStartup();
            PsiphonCoreService.Stop();
            UsqueService.Stop();
            PsiphonService.Stop();
            VpnHybridService.StopHybridProxy(restoreSystemProxyOverride: true);
            await TryStopExistingInstancesInDirAsync(installDir, forceKillAfterWait: true);
            TryKillProcessesInDir("tor", installDir);
            TryKillProcessesInDir("usque", installDir);
            TryKillProcessesInDir("psiphon3", installDir);
            TryKillProcessesInDir("sing-box", installDir);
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

        var normSrc = Path.GetFullPath(srcPortableDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        // Migrate settings.json updating embedded paths to Program Files\ZapretHub.
        // Replace an existing installed settings.json only if its saved ZapretDir no longer exists (stale v1.0 config).
        var srcSettings = Path.Combine(srcData, "settings.json");
        var dstSettings = Path.Combine(dstData, "settings.json");
        var shouldMigrateSettings = File.Exists(srcSettings);
        if (shouldMigrateSettings && File.Exists(dstSettings))
        {
            try
            {
                var existing = JsonSerializer.Deserialize<Models.HubSettings>(File.ReadAllText(dstSettings, Encoding.UTF8));
                var existingValid = existing != null &&
                    !string.IsNullOrWhiteSpace(existing.ZapretDir) &&
                    File.Exists(Path.Combine(existing.ZapretDir, "bin", "winws2.exe"));
                if (existingValid)
                    shouldMigrateSettings = false;
                else
                    File.Copy(dstSettings, dstSettings + ".bak", overwrite: true);
            }
            catch { }
        }
        if (shouldMigrateSettings)
        {
            try
            {
                var json = File.ReadAllText(srcSettings, Encoding.UTF8);
                var settings = JsonSerializer.Deserialize<Models.HubSettings>(json);
                if (settings != null)
                {
                    settings.ZapretDir = Path.Combine(dstInstallDir, "zapret");
                    settings.PsiphonPath = Path.Combine(dstInstallDir, "core", "psiphon3.exe");
                    if (!string.IsNullOrEmpty(settings.ProxyCorePath) && settings.ProxyCorePath.StartsWith(normSrc, StringComparison.OrdinalIgnoreCase))
                        settings.ProxyCorePath = Path.Combine(dstInstallDir, "core", Path.GetFileName(settings.ProxyCorePath));
                    FileIo.WriteAllTextAtomic(dstSettings, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }), Utf8NoBom);
                }
            }
            catch { }
        }

        foreach (var fileName in new[] { "usque-config.json", "usque-game-config.json", "psiphon.config", "server_list.dat", "tor-bridges.txt" })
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
                name.Equals("usque-game-config.json", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("psiphon.config", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("psiphon-runtime.config", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("server_list.dat", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("secrets.dat", StringComparison.OrdinalIgnoreCase))
                continue;

            var target = Path.Combine(dstDir, rel);
            var isUserPreserved = skipExistingUserFiles && (
                PreservedUserFiles.Contains(name, StringComparer.OrdinalIgnoreCase) ||
                name.StartsWith("ACTIVE_", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".enabled", StringComparison.OrdinalIgnoreCase));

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

    private static async Task TryStopExistingInstancesInDirAsync(string installDir, bool forceKillAfterWait = false)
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
                if (forceKillAfterWait && !p.HasExited)
                {
                    try { p.Kill(entireProcessTree: true); p.WaitForExit(1500); } catch { }
                }
            }
            catch { }
            finally { p.Dispose(); }
        }
    }

    private static void TryKillProcessesInDir(string processName, string installDir)
    {
        var normDir = Path.GetFullPath(installDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        try
        {
            foreach (var p in Process.GetProcessesByName(processName))
            {
                try
                {
                    var path = p.MainModule?.FileName;
                    if (!string.IsNullOrEmpty(path) && path.StartsWith(normDir, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!p.HasExited) { p.Kill(entireProcessTree: true); p.WaitForExit(1500); }
                    }
                }
                catch { }
                finally { p.Dispose(); }
            }
        }
        catch { }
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
