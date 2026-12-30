using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using ZapretHub.Models;

namespace ZapretHub.Services;

public static partial class ZapretServiceManager
{
    public const string ServiceName = "zapret";
    public const string WinDivertServiceName = "WinDivert";
    private const int MaxHashCacheEntries = 256;
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly object HashCacheLock = new();
    private static readonly Dictionary<string, (DateTime Mtime, long Length, string Hash)> HashCache = new(StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"\d+")]
    private static partial Regex DigitsRegex();

    [GeneratedRegex(@"--lua-desync=([a-zA-Z0-9_]+)")]
    private static partial Regex LuaDesyncRegex();

    [GeneratedRegex(@"^([1-9]\d{0,4})(?:-([1-9]\d{0,4}))?$")]
    private static partial Regex PortRangeRegex();

    [GeneratedRegex(@"^mode=([a-z0-9-]+)$", RegexOptions.IgnoreCase)]
    private static partial Regex YoutubeWsModeRegex();

    public static bool IsAdministrator()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(id);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    public static void RelaunchAsAdmin()
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe)) return;
        var psi = new ProcessStartInfo(exe)
        {
            Arguments = $"--wait-pid {Environment.ProcessId}",
            UseShellExecute = true,
            Verb = "runas"
        };
        using var p = Process.Start(psi);
    }

    public static ZapretStatus GetStatus(string zapretDir)
    {
        var status = new ZapretStatus { IsAdmin = IsAdministrator() };

        var (svcExists, svcState) = WinServiceHelper.QueryState(ServiceName);
        status.ServiceInstalled = svcExists;
        status.ServiceState = svcState;

        var (wdExists, wdState) = WinServiceHelper.QueryState(WinDivertServiceName);
        status.WinDivertState = wdExists ? wdState : "Не запущен";

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"System\CurrentControlSet\Services\{ServiceName}");
            if (key != null)
            {
                status.ServiceInstalled = true;
                var strat = key.GetValue("zapret-discord-youtube") as string;
                if (!string.IsNullOrWhiteSpace(strat)) status.StrategyName = strat;
            }
        }
        catch { }

        try
        {
            var procs = Process.GetProcessesByName("winws2");
            if (procs.Length > 0) status.Winws2Pid = procs[0].Id;
            foreach (var p in procs) p.Dispose();
        }
        catch { }

        var (ipMode, ipCount) = ListsService.GetIpsetStatus(zapretDir);
        status.IpsetMode = ipMode;
        status.IpsetCount = ipCount;

        var gf = LoadGameFilter(zapretDir);
        status.GameFilterMode = gf.Mode;
        status.GameFilterTcp = gf.Tcp;
        status.GameFilterUdp = gf.Udp;

        status.YoutubeWsMode = LoadYoutubeWsMode(zapretDir);
        status.CheckUpdatesEnabled = File.Exists(Path.Combine(zapretDir, "utils", "check_updates.enabled"));

        var (disc, game) = GetActiveFakeNames(zapretDir);
        status.ActiveDiscordFake = disc;
        status.ActiveGameFake = game;

        return status;
    }

    public static List<StrategyInfo> ListStrategies(string zapretDir)
    {
        var list = new List<StrategyInfo>();
        if (!Directory.Exists(zapretDir)) return list;

        var files = Directory.GetFiles(zapretDir, "*.bat")
            .Where(f => !Path.GetFileName(f).StartsWith("service", StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => DigitsRegex().Replace(Path.GetFileName(f), m => m.Value.PadLeft(8, '0')), StringComparer.OrdinalIgnoreCase);

        foreach (var file in files)
        {
            var text = "";
            try { text = File.ReadAllText(file, Encoding.UTF8); } catch { }

            var info = new StrategyInfo
            {
                FileName = Path.GetFileName(file),
                DisplayName = Path.GetFileNameWithoutExtension(file),
                FullPath = file,
                HandlesUnknownTcp = text.Contains("--payload=unknown", StringComparison.OrdinalIgnoreCase),
                UsesQuicUpgrade = text.Contains("quic_upgrade", StringComparison.OrdinalIgnoreCase),
                UsesDiscordUdpLen = text.Contains("udplen", StringComparison.OrdinalIgnoreCase) && text.Contains("Discord Voice", StringComparison.OrdinalIgnoreCase)
            };

            info.YoutubeSummary = ExtractProfileAction(text, "Youtube");
            info.GameUdpSummary = ExtractProfileAction(text, "GameFilter UDP");

            var tags = new List<string>();
            if (info.HandlesUnknownTcp) tags.Add("unknown TCP");
            if (info.UsesQuicUpgrade) tags.Add("quic_upgrade");
            if (info.UsesDiscordUdpLen) tags.Add("Discord udplen");
            info.Notes = tags.Count > 0 ? string.Join(", ", tags) : "Базовый набор";

            list.Add(info);
        }

        return list;
    }

    private static string ExtractProfileAction(string batContent, string profileName)
    {
        var idx = batContent.IndexOf($"--name=\"{profileName}\"", StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
            idx = batContent.IndexOf($"--name={profileName}", StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return "—";
        var end = batContent.IndexOf("--new", idx, StringComparison.OrdinalIgnoreCase);
        var slice = end > idx ? batContent[idx..end] : batContent[idx..];
        var matches = LuaDesyncRegex().Matches(slice);
        if (matches.Count == 0) return "—";
        return string.Join(" + ", matches.Select(m => m.Groups[1].Value).Distinct());
    }

    public static (string Mode, string Tcp, string Udp) LoadGameFilter(string zapretDir)
    {
        var mode = "disabled";
        var tcp = "1024-65535";
        var udp = "1024-65535";
        var path = Path.Combine(zapretDir, "utils", "game_filter.enabled");
        if (!File.Exists(path)) return (mode, tcp, udp);

        foreach (var raw in File.ReadAllLines(path))
        {
            var line = raw.Trim();
            if (string.IsNullOrEmpty(line)) continue;
            var eq = line.IndexOf('=');
            if (eq < 0)
            {
                if (line.Equals("all", StringComparison.OrdinalIgnoreCase)) mode = "all";
                else if (line.Equals("tcp", StringComparison.OrdinalIgnoreCase)) mode = "tcp";
                else if (line.Equals("udp", StringComparison.OrdinalIgnoreCase)) mode = "udp";
                continue;
            }
            var k = line[..eq].Trim().ToLowerInvariant();
            var v = line[(eq + 1)..].Trim().ToLowerInvariant();
            if (k == "mode" && (v is "disabled" or "all" or "tcp" or "udp")) mode = v;
            else if (k == "tcp" && IsValidPortRange(v)) tcp = v.Replace(" ", "");
            else if (k == "udp" && IsValidPortRange(v)) udp = v.Replace(" ", "");
        }

        return (mode, tcp, udp);
    }

    public static void SaveGameFilter(string zapretDir, string mode, string tcpRange, string udpRange)
    {
        tcpRange = tcpRange.Replace(" ", "");
        udpRange = udpRange.Replace(" ", "");
        if (!IsValidPortRange(tcpRange)) throw new ArgumentException($"Некорректный диапазон TCP портов: {tcpRange}");
        if (!IsValidPortRange(udpRange)) throw new ArgumentException($"Некорректный диапазон UDP портов: {udpRange}");
        if (mode is not ("disabled" or "all" or "tcp" or "udp")) throw new ArgumentException($"Некорректный режим GameFilter: {mode}");

        var path = Path.Combine(zapretDir, "utils", "game_filter.enabled");
        BackupFileOnce(zapretDir, path);
        FileIo.WriteAllTextAtomic(path, $"mode={mode}\r\ntcp={tcpRange}\r\nudp={udpRange}\r\n", Utf8NoBom);
    }

    public static bool IsValidPortRange(string range)
    {
        if (string.IsNullOrWhiteSpace(range)) return false;
        var parts = range.Replace(" ", "").Split(',');
        foreach (var part in parts)
        {
            var m = PortRangeRegex().Match(part);
            if (!m.Success) return false;
            var a = int.Parse(m.Groups[1].Value);
            var b = m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : a;
            if (a < 1 || b > 65535 || a > b) return false;
        }
        return true;
    }

    public static string LoadYoutubeWsMode(string zapretDir)
    {
        var path = Path.Combine(zapretDir, "utils", "youtube_ws.enabled");
        if (!File.Exists(path)) return "ws-disorder";
        foreach (var line in File.ReadAllLines(path))
        {
            var m = YoutubeWsModeRegex().Match(line.Trim());
            if (m.Success)
            {
                var v = m.Groups[1].Value.ToLowerInvariant();
                if (v is "disabled" or "ws-fake" or "ws-disorder" or "ws-disorder2") return v;
            }
        }
        return "ws-disorder";
    }

    public static void SaveYoutubeWsMode(string zapretDir, string mode)
    {
        if (mode is not ("disabled" or "ws-fake" or "ws-disorder" or "ws-disorder2"))
            throw new ArgumentException($"Неизвестный режим YouTube WS: {mode}");
        var path = Path.Combine(zapretDir, "utils", "youtube_ws.enabled");
        BackupFileOnce(zapretDir, path);
        FileIo.WriteAllTextAtomic(path, $"mode={mode}\r\n", Utf8NoBom);
    }

    public static void SetCheckUpdatesEnabled(string zapretDir, bool enabled)
    {
        var path = Path.Combine(zapretDir, "utils", "check_updates.enabled");
        if (enabled) File.WriteAllText(path, "ENABLED\r\n", Utf8NoBom);
        else if (File.Exists(path)) File.Delete(path);
    }

    public static List<FakeFileOption> ListFakeFiles(string zapretDir)
    {
        var binDir = Path.Combine(zapretDir, "bin");
        var list = new List<FakeFileOption>();
        if (!Directory.Exists(binDir)) return list;

        foreach (var file in Directory.GetFiles(binDir, "*.bin").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (name.StartsWith("ACTIVE_", StringComparison.OrdinalIgnoreCase)) continue;
            list.Add(new FakeFileOption
            {
                BaseName = name,
                FullPath = file,
                Hash = ComputeSha256(file)
            });
        }
        return list;
    }

    public static (string DiscordFake, string GameFake) GetActiveFakeNames(string zapretDir)
    {
        var binDir = Path.Combine(zapretDir, "bin");
        var fakes = ListFakeFiles(zapretDir);
        string Resolve(string activeName)
        {
            var path = Path.Combine(binDir, activeName);
            if (!File.Exists(path)) return "(не найден)";
            var hash = ComputeSha256(path);
            var hit = fakes.FirstOrDefault(f => f.Hash.Equals(hash, StringComparison.OrdinalIgnoreCase));
            return hit?.BaseName ?? "(пользовательский)";
        }
        return (Resolve("ACTIVE_DISCORD_UDP.bin"), Resolve("ACTIVE_GAME_UDP.bin"));
    }

    public static void ReplaceActiveFake(string zapretDir, string targetActiveFileName, string sourceFakeFullPath)
    {
        if (targetActiveFileName is not ("ACTIVE_DISCORD_UDP.bin" or "ACTIVE_GAME_UDP.bin"))
            throw new ArgumentException("Недопустимое имя активного фейка.");
        var binDir = Path.Combine(zapretDir, "bin");
        if (!FileIo.IsPathInsideDirectory(sourceFakeFullPath, binDir) || !File.Exists(sourceFakeFullPath))
            throw new ArgumentException("Файл фейка должен находиться внутри папки zapret\\bin.");
        var dst = Path.Combine(binDir, targetActiveFileName);
        BackupFileOnce(zapretDir, dst);
        File.Copy(sourceFakeFullPath, dst, true);
    }

    public static string BuildWinws2Args(string zapretDir, string batFilePath)
    {
        if (!File.Exists(batFilePath))
            throw new FileNotFoundException($"Не найден файл стратегии: {batFilePath}");

        var gf = LoadGameFilter(zapretDir);
        var gfAll = gf.Mode switch
        {
            "all" or "tcp" => gf.Tcp,
            "udp" => gf.Udp,
            _ => "12"
        };
        var gfTcp = gf.Mode is "all" or "tcp" ? gf.Tcp : "12";
        var gfUdp = gf.Mode is "all" or "udp" ? gf.Udp : "12";

        var wsMode = LoadYoutubeWsMode(zapretDir);
        var (wsOptions, wsProfile) = wsMode switch
        {
            "ws-fake" => (
                @"--wf-tcp-empty=1 --ipcache-hostname=1 --lua-init=@""..\lua\wssize-compensate.lua"" --lua-init=@""..\lua\wssize-retry.lua"" --blob=gz:0x00000000",
                @"--name=GooglevideoWS --filter-tcp=443 --hostlist-domains=googlevideo.com --payload=all --in-range=-s1 --lua-desync=wssize_first_retry --lua-desync=wssize_compensate --in-range=x --lua-desync=wssize:wsize=1:scale=1 --payload=tls_client_hello --lua-desync=fake:blob=gz:tcp_seq=-10000:tcp_ack=-66000:ip_id=zero:repeats=5 --lua-desync=multidisorder:pos=1,midsld:ip_id=zero --new"),
            "ws-disorder" => (
                @"--wf-tcp-empty=1 --ipcache-hostname=1 --lua-init=@""..\lua\wssize-compensate.lua"" --lua-init=@""..\lua\wssize-retry.lua""",
                @"--name=GooglevideoWS --filter-tcp=443 --hostlist-domains=googlevideo.com --payload=all --in-range=-s1 --lua-desync=wssize_first_retry --lua-desync=wssize_compensate --in-range=x --lua-desync=wssize:wsize=1:scale=1 --payload=tls_client_hello --lua-desync=multidisorder:pos=1,midsld-1:ip_id=zero --new"),
            "ws-disorder2" => (
                @"--wf-tcp-empty=1 --ipcache-hostname=1 --lua-init=@""..\lua\wssize-compensate.lua"" --lua-init=@""..\lua\wssize-retry.lua""",
                @"--name=GooglevideoWS --filter-tcp=443 --hostlist-domains=googlevideo.com --payload=all --in-range=-s1 --lua-desync=wssize_first_retry --lua-desync=wssize_compensate --in-range=x --lua-desync=wssize:wsize=1:scale=1 --payload=tls_client_hello --lua-desync=multidisorder:pos=1,sld+2,midsld+2,endhost-3:ip_id=zero --new"),
            _ => ("", "")
        };

        var lines = File.ReadAllLines(batFilePath, Encoding.UTF8);
        var sb = new StringBuilder("--chdir");
        var capture = 0;

        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (string.IsNullOrEmpty(line)) continue;

            if (capture == 0 && line.StartsWith("start ", StringComparison.OrdinalIgnoreCase))
            {
                var idx = line.IndexOf("winws2.exe\"", StringComparison.OrdinalIgnoreCase);
                if (idx >= 0)
                {
                    line = line[(idx + "winws2.exe\"".Length)..].Trim();
                    capture = 1;
                }
            }

            if (capture == 1)
            {
                if (line.EndsWith('^'))
                {
                    line = line[..^1].Trim();
                }
                else
                {
                    capture = 2;
                }

                line = line
                    .Replace("%BIN%", @".\", StringComparison.OrdinalIgnoreCase)
                    .Replace("%LISTS%", @"..\lists\", StringComparison.OrdinalIgnoreCase)
                    .Replace("%LUA%", @"..\lua\", StringComparison.OrdinalIgnoreCase)
                    .Replace("%GameFilter%", gfAll, StringComparison.OrdinalIgnoreCase)
                    .Replace("%GameFilterTCP%", gfTcp, StringComparison.OrdinalIgnoreCase)
                    .Replace("%GameFilterUDP%", gfUdp, StringComparison.OrdinalIgnoreCase)
                    .Replace("%YoutubeWSOptions%", wsOptions, StringComparison.OrdinalIgnoreCase)
                    .Replace("%YoutubeWSProfile%", wsProfile, StringComparison.OrdinalIgnoreCase)
                    .Trim();

                if (!string.IsNullOrEmpty(line))
                {
                    sb.Append(' ');
                    sb.Append(line);
                }
            }

            if (capture == 2) break;
        }

        if (capture != 2)
            throw new InvalidOperationException($"Не удалось разобрать команду winws2.exe в файле {Path.GetFileName(batFilePath)}.");

        return sb.ToString();
    }

    public static string GetServiceImagePath(string serviceName)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"System\CurrentControlSet\Services\{serviceName}");
            return key?.GetValue("ImagePath") as string ?? "";
        }
        catch { return ""; }
    }

    public static bool IsWinDivertStale(string zapretDir)
    {
        var raw = GetServiceImagePath(WinDivertServiceName).Trim().Trim('"');
        if (string.IsNullOrEmpty(raw)) return false;
        if (raw.StartsWith(@"\??\", StringComparison.Ordinal)) raw = raw[4..];
        else if (raw.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase))
            raw = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), raw[@"\SystemRoot\".Length..]);
        var expected = Path.GetFullPath(Path.Combine(zapretDir, "bin", "WinDivert64.sys"));
        try
        {
            var actual = Path.GetFullPath(raw);
            return !actual.Equals(expected, StringComparison.OrdinalIgnoreCase);
        }
        catch { return true; }
    }

    public static bool IsZapretServiceStale(string zapretDir)
    {
        var raw = GetServiceImagePath(ServiceName).Trim();
        if (string.IsNullOrEmpty(raw)) return false;
        var expected = Path.GetFullPath(Path.Combine(zapretDir, "bin", "winws2.exe"));
        return !raw.Contains(expected, StringComparison.OrdinalIgnoreCase);
    }

    public static async Task<(bool Ok, string Log)> InstallOrReinstallServiceAsync(string zapretDir, string batFilePath)
    {
        if (!IsAdministrator())
            return (false, "Нужны права администратора. Нажмите «Запустить от админа» в верхней панели.");

        var winws2 = Path.GetFullPath(Path.Combine(zapretDir, "bin", "winws2.exe"));
        if (!File.Exists(winws2))
            return (false, $"Не найден winws2.exe по пути: {winws2}");

        var fullZapretDir = Path.GetFullPath(zapretDir);
        if (!fullZapretDir.EndsWith(Path.DirectorySeparatorChar)) fullZapretDir += Path.DirectorySeparatorChar;
        var fullBat = Path.GetFullPath(batFilePath);
        if (!fullBat.StartsWith(fullZapretDir, StringComparison.OrdinalIgnoreCase))
            return (false, "Отказано: файл стратегии должен находиться внутри папки zapret.");

        var args = BuildWinws2Args(zapretDir, fullBat);
        var innerCmd = $"\"{winws2}\" {args}";
        var escapedBinPath = ProcessRunner.EscapeForScBinPath(innerCmd);
        var strategyName = Path.GetFileNameWithoutExtension(fullBat).Replace("\"", "");

        var log = new StringBuilder();
        var wdStale = IsWinDivertStale(zapretDir);
        log.AppendLine(await RunCommandAsync("netsh.exe", "interface tcp set global timestamps=enabled"));
        log.AppendLine(await RunCommandAsync("sc.exe", $"stop {ServiceName}"));
        await Task.Delay(500);
        log.AppendLine(await RunCommandAsync("sc.exe", $"delete {ServiceName}"));
        await Task.Delay(300);

        if (wdStale)
        {
            log.AppendLine("WinDivert указывал на старую папку — пересоздаю драйвер...");
            log.AppendLine(await RunCommandAsync("taskkill.exe", "/IM winws.exe /IM winws2.exe /F"));
            log.AppendLine(await RunCommandAsync("sc.exe", $"stop {WinDivertServiceName}"));
            await Task.Delay(300);
            log.AppendLine(await RunCommandAsync("sc.exe", $"delete {WinDivertServiceName}"));
            log.AppendLine(await RunCommandAsync("sc.exe", "stop WinDivert14"));
            log.AppendLine(await RunCommandAsync("sc.exe", "delete WinDivert14"));
            await Task.Delay(500);
        }

        var createOut = await RunCommandAsync("sc.exe", $"create {ServiceName} binPath= \"{escapedBinPath}\" DisplayName= \"zapret\" start= auto");
        log.AppendLine(createOut);

        await RunCommandAsync("sc.exe", $"description {ServiceName} \"Zapret DPI bypass software\"");
        try
        {
            using var svcKey = Registry.LocalMachine.OpenSubKey($@"System\CurrentControlSet\Services\{ServiceName}", writable: true);
            svcKey?.SetValue("zapret-discord-youtube", strategyName, RegistryValueKind.String);
        }
        catch (Exception ex)
        {
            log.AppendLine($"reg write warn: {ex.Message}");
        }

        var startOut = await RunCommandAsync("sc.exe", $"start {ServiceName}");
        log.AppendLine(startOut);
        await Task.Delay(700);

        var status = GetStatus(zapretDir);
        var ok = status.ServiceState.Equals("Running", StringComparison.OrdinalIgnoreCase);
        return (ok, log.ToString().Trim());
    }

    public static async Task<(bool Ok, string Log)> StartServiceAsync()
    {
        if (!IsAdministrator()) return (false, "Нужны права администратора.");
        var res = await ProcessRunner.RunRawArgsAsync("sc.exe", $"start {ServiceName}", 15000);
        await Task.Delay(500);
        var (_, state) = WinServiceHelper.QueryState(ServiceName);
        var ok = state.Equals("Running", StringComparison.OrdinalIgnoreCase);
        return (ok, FormatResult("sc.exe", $"start {ServiceName}", res));
    }

    public static async Task<(bool Ok, string Log)> StopServiceAsync()
    {
        if (!IsAdministrator()) return (false, "Нужны права администратора.");
        var res = await ProcessRunner.RunRawArgsAsync("sc.exe", $"stop {ServiceName}", 15000);
        await Task.Delay(500);
        var (exists, state) = WinServiceHelper.QueryState(ServiceName);
        var ok = !exists || state.Equals("Stopped", StringComparison.OrdinalIgnoreCase);
        return (ok, FormatResult("sc.exe", $"stop {ServiceName}", res));
    }

    public static async Task<(bool Ok, string Log)> RemoveServicesAsync()
    {
        if (!IsAdministrator()) return (false, "Нужны права администратора.");
        var sb = new StringBuilder();
        sb.AppendLine(await RunCommandAsync("net.exe", $"stop {ServiceName}"));
        sb.AppendLine(await RunCommandAsync("sc.exe", $"delete {ServiceName}"));
        sb.AppendLine(await RunCommandAsync("taskkill.exe", "/IM winws.exe /IM winws2.exe /F"));
        sb.AppendLine(await RunCommandAsync("net.exe", $"stop {WinDivertServiceName}"));
        sb.AppendLine(await RunCommandAsync("sc.exe", $"delete {WinDivertServiceName}"));
        sb.AppendLine(await RunCommandAsync("net.exe", "stop WinDivert14"));
        sb.AppendLine(await RunCommandAsync("sc.exe", "delete WinDivert14"));
        await Task.Delay(400);
        var (exists, _) = WinServiceHelper.QueryState(ServiceName);
        return (!exists, sb.ToString().Trim());
    }

    public static async Task<string> EnableTcpTimestampsAsync()
    {
        if (!IsAdministrator()) return "Нужны права администратора.";
        return await RunCommandAsync("netsh.exe", "interface tcp set global timestamps=enabled");
    }

    public static void BackupFileOnce(string zapretDir, string fullPath)
    {
        try
        {
            if (!File.Exists(fullPath)) return;
            var backupDir = Path.Combine(zapretDir, "utils", "backup-zaphub", DateTime.Now.ToString("yyyy-MM-dd"));
            Directory.CreateDirectory(backupDir);
            var dst = Path.Combine(backupDir, Path.GetFileName(fullPath));
            if (!File.Exists(dst)) File.Copy(fullPath, dst, false);
        }
        catch { }
    }

    public static async Task<string> RunCommandAsync(string exe, string args)
    {
        try
        {
            var res = await ProcessRunner.RunRawArgsAsync(exe, args, 15000);
            return FormatResult(exe, args, res);
        }
        catch (Exception ex)
        {
            return $"{exe} error: {ex.Message}";
        }
    }

    private static string FormatResult(string exe, string args, ProcessRunner.Result res)
    {
        var combined = (res.StdOut + "\n" + res.StdErr).Trim();
        var suffix = res.TimedOut ? " (timeout)" : "";
        return $"{exe} {args} -> exit {res.ExitCode}{suffix}" + (string.IsNullOrEmpty(combined) ? "" : $": {combined}");
    }

    private static string ComputeSha256(string path)
    {
        var fi = new FileInfo(path);
        lock (HashCacheLock)
        {
            if (HashCache.TryGetValue(path, out var entry) && entry.Mtime == fi.LastWriteTimeUtc && entry.Length == fi.Length)
                return entry.Hash;
        }
        using var sha = SHA256.Create();
        using var fs = File.OpenRead(path);
        var hash = Convert.ToHexString(sha.ComputeHash(fs));
        lock (HashCacheLock)
        {
            if (HashCache.Count >= MaxHashCacheEntries) HashCache.Clear();
            HashCache[path] = (fi.LastWriteTimeUtc, fi.Length, hash);
        }
        return hash;
    }
}
