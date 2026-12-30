using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using ZapretHub.Models;

namespace ZapretHub.Services;

public static class DiagnosticsService
{
    private static readonly HttpClient SharedHttpClient = CreateSharedClient();

    private static HttpClient CreateSharedClient()
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(3),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            MaxConnectionsPerServer = 8
        };
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"Mozilla/5.0 {NetworkHelpers.DefaultUserAgent}");
        return client;
    }

    public static async Task<(int MediaOk, int MediaTotal, int GamesOk, int GamesTotal, int SitesOk, int SitesTotal)> RunSimpleStatusProbesAsync(CancellationToken ct = default)
    {
        var media = new[]
        {
            ("YouTube", "https://www.youtube.com"),
            ("Discord", "https://discord.com"),
            ("Twitch", "https://www.twitch.tv"),
            ("Kick", "https://kick.com")
        };
        var games = new[]
        {
            ("Fortnite", "https://www.fortnite.com"),
            ("EA/BF6", "https://www.ea.com"),
            ("EAC", "https://download.eac-cdn.com"),
            ("Roblox", "https://www.roblox.com"),
            ("Marathon CDN", "http://cdn.deadorbit.net/")
        };
        var sites = new[]
        {
            ("Cloudflare", "https://www.cloudflare.com"),
            ("X", "https://x.com"),
            ("SoundCloud", "https://soundcloud.com")
        };

        async Task<ProbeResult> ProbeWithRetryAsync(string key, string url)
        {
            var r = await ProbeOneAsync(SharedHttpClient, key, url, ct);
            if (r.IsOk || ct.IsCancellationRequested) return r;
            await Task.Delay(250, ct);
            return await ProbeOneAsync(SharedHttpClient, key, url, ct);
        }

        async Task<(int Ok, int Total)> CheckGroup((string Key, string Url)[] group)
        {
            var tasks = group.Select(g => ProbeWithRetryAsync(g.Key, g.Url));
            var res = await Task.WhenAll(tasks);
            return (res.Count(r => r.IsOk), res.Length);
        }

        var t1 = CheckGroup(media);
        var t2 = CheckGroup(games);
        var t3 = CheckGroup(sites);
        await Task.WhenAll(t1, t2, t3);
        return (t1.Result.Ok, t1.Result.Total, t2.Result.Ok, t2.Result.Total, t3.Result.Ok, t3.Result.Total);
    }

    public static async Task<List<ProbeResult>> RunLiveProbesAsync(string zapretDir, CancellationToken ct = default)
    {
        var targets = ListsService.LoadTargets(zapretDir);
        if (targets.Count == 0)
        {
            targets = new List<(string, string)>
            {
                ("YouTube", "https://www.youtube.com"),
                ("Discord", "https://discord.com"),
                ("Cloudflare", "https://www.cloudflare.com"),
                ("Fortnite", "https://www.fortnite.com"),
                ("EA/BF6", "https://www.ea.com"),
                ("Roblox", "https://www.roblox.com"),
                ("X", "https://x.com")
            };
        }

        using var sem = new SemaphoreSlim(10);
        var tasks = targets.Select(async t =>
        {
            await sem.WaitAsync(ct);
            try { return await ProbeOneAsync(SharedHttpClient, t.Key, t.Url, ct); }
            finally { sem.Release(); }
        });

        var results = await Task.WhenAll(tasks);
        return results.ToList();
    }

    private static async Task<ProbeResult> ProbeOneAsync(HttpClient client, string key, string url, CancellationToken outerCt)
    {
        var sw = Stopwatch.StartNew();
        var res = new ProbeResult { Key = key, Target = url };
        long totalRead = 0;
        var gotHeaders = false;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
        cts.CancelAfter(TimeSpan.FromMilliseconds(4500));

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            gotHeaders = true;
            res.HttpCode = ((int)resp.StatusCode).ToString();

            // Read up to 64 KB to detect TSPU TCP 16-20 KB freeze
            await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
            var buf = new byte[8192];
            while (totalRead < 65536)
            {
                var n = await stream.ReadAsync(buf.AsMemory(0, buf.Length), cts.Token);
                if (n == 0) break;
                totalRead += n;
            }

            sw.Stop();
            res.BytesText = FormatBytes(totalRead);
            res.LatencyText = $"{sw.ElapsedMilliseconds} мс";
            if (resp.StatusCode == HttpStatusCode.UnavailableForLegalReasons)
            {
                res.Status = "GEO_451";
                res.IsOk = false;
                res.Detail = "Региональная блокировка (HTTP 451)";
            }
            else
            {
                res.Status = "OK";
                res.IsOk = true;
                res.Detail = totalRead >= 65536 ? "64+ КБ без обрыва" : "Ответ получен";
            }
        }
        catch (OperationCanceledException) when (!outerCt.IsCancellationRequested)
        {
            sw.Stop();
            res.LatencyText = $"{sw.ElapsedMilliseconds} мс";
            res.BytesText = FormatBytes(totalRead);
            if (gotHeaders && totalRead is >= 8192 and <= 32768)
            {
                res.Status = "FREEZE 16-20KB";
                res.Detail = "Заморозка ТСПУ после заголовков";
            }
            else if (gotHeaders)
            {
                res.Status = "BODY_TIMEOUT";
                res.Detail = "Заголовки получены, тело зависло";
            }
            else
            {
                var tcpState = await QuickTcp443CheckAsync(url, outerCt);
                res.Status = tcpState ? "TLS_TIMEOUT" : "TCP_BLOCKED";
                res.Detail = tcpState ? "TCP 443 открыт, таймаут после ClientHello" : "TCP 443 не отвечает (возможен IP-блок)";
            }
        }
        catch (HttpRequestException ex)
        {
            sw.Stop();
            res.LatencyText = $"{sw.ElapsedMilliseconds} мс";
            if (ex.InnerException is SocketException se && se.SocketErrorCode == SocketError.HostNotFound)
            {
                res.Status = "DNS_ERR";
                res.Detail = "Ошибка DNS";
            }
            else
            {
                res.Status = "ERR";
                res.Detail = ex.Message.Length > 70 ? ex.Message[..70] : ex.Message;
            }
        }
        catch (Exception ex)
        {
            sw.Stop();
            res.LatencyText = $"{sw.ElapsedMilliseconds} мс";
            res.Status = "ERR";
            res.Detail = ex.Message.Length > 70 ? ex.Message[..70] : ex.Message;
        }

        return res;
    }

    private static async Task<bool> QuickTcp443CheckAsync(string url, CancellationToken outerCt)
    {
        try
        {
            var uri = new Uri(url);
            using var tcp = new TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
            cts.CancelAfter(1800);
            await tcp.ConnectAsync(uri.Host, uri.Port > 0 ? uri.Port : 443, cts.Token);
            return tcp.Connected;
        }
        catch { return false; }
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} КБ";
        return $"{bytes / (1024.0 * 1024.0):F2} МБ";
    }

    public static List<ConflictItem> ScanConflicts(string zapretDir)
    {
        var items = new List<ConflictItem>();

        // BFE
        var bfe = GetServiceState("BFE");
        items.Add(new ConflictItem
        {
            Severity = bfe == "Running" ? "OK" : "ERROR",
            Name = "Base Filtering Engine (BFE)",
            Status = bfe,
            Recommendation = bfe == "Running" ? "Работает штатно" : "Необходим для работы WinDivert/zapret"
        });

        // Known conflicting services
        var suspects = new (string Match, string Label, string Sev, string Tip)[]
        {
            ("GoodbyeDPI", "GoodbyeDPI", "ERROR", "Удалите службу — прямой конфликт с WinDivert"),
            ("AmneziaVPN", "AmneziaVPN Service", "WARN", "Отключайте VPN при работе в режиме «Только zapret2»"),
            ("CloudflareWARP", "Cloudflare WARP", "WARN", "Держите Disconnected в режиме zapret2; используйте режим «Полный VPN»"),
            ("ovpn", "OpenVPN Connect", "WARN", "Не подключайте OpenVPN одновременно с WinDivert"),
            ("Killer", "Killer Network Service", "ERROR", "Может конфликтовать с zapret"),
            ("TracSrvWrapper", "Check Point", "ERROR", "Конфликтует с zapret"),
            ("EPWD", "Check Point EPWD", "ERROR", "Конфликтует с zapret"),
            ("SmartByte", "SmartByte", "ERROR", "Отключите в services.msc"),
            ("Adguard", "AdGuard", "WARN", "Может мешать Discord/HTTP-фильтрации")
        };

        try
        {
            var services = WinServiceHelper.ListRunningServices();
            foreach (var s in suspects)
            {
                var found = services.Where(svc =>
                    svc.Name.Contains(s.Match, StringComparison.OrdinalIgnoreCase) ||
                    svc.DisplayName.Contains(s.Match, StringComparison.OrdinalIgnoreCase)).ToList();
                foreach (var f in found)
                {
                    items.Add(new ConflictItem
                    {
                        Severity = s.Sev,
                        Name = $"{s.Label} ({f.Name})",
                        Status = f.State,
                        Recommendation = s.Tip
                    });
                }
            }
        }
        catch { }

        // Proxy check
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings");
            var enabled = Convert.ToInt32(key?.GetValue("ProxyEnable") ?? 0) == 1;
            var server = key?.GetValue("ProxyServer") as string ?? "";
            items.Add(new ConflictItem
            {
                Severity = enabled ? "WARN" : "OK",
                Name = "Системный прокси Windows",
                Status = enabled ? $"Включён ({server})" : "Выключен",
                Recommendation = enabled ? "Убедитесь, что это ожидаемый локальный прокси" : "Конфликтов нет"
            });
        }
        catch { }

        // DoH check (supports Windows 11 per-server DohInterfaceSettings\Doh\<ip>\DohFlags)
        int dohCount = 0;
        try
        {
            using var baseKey = Registry.LocalMachine.OpenSubKey(@"System\CurrentControlSet\Services\Dnscache\InterfaceSpecificParameters");
            if (baseKey != null)
            {
                foreach (var sub in baseKey.GetSubKeyNames())
                {
                    try
                    {
                        using var sk = baseKey.OpenSubKey(sub);
                        if (sk == null) continue;
                        var doh = sk.GetValue("DohFlags");
                        if (TryToInt64(doh, out var topFlags) && topFlags > 0) dohCount++;

                        using var dohSub = sk.OpenSubKey(@"DohInterfaceSettings\Doh");
                        if (dohSub != null)
                        {
                            foreach (var ipKey in dohSub.GetSubKeyNames())
                            {
                                using var ik = dohSub.OpenSubKey(ipKey);
                                var fl = ik?.GetValue("DohFlags");
                                if (TryToInt64(fl, out var ipFlags) && (ipFlags & 1) == 1) dohCount++;
                            }
                        }
                    }
                    catch { }
                }
            }
        }
        catch { }

        items.Add(new ConflictItem
        {
            Severity = dohCount > 0 ? "OK" : "WARN",
            Name = "Зашифрованный DNS (DoH)",
            Status = dohCount > 0 ? $"Настроен ({dohCount})" : "Не включён",
            Recommendation = dohCount > 0 ? "Защита от перехвата DNS активна" : "Нажмите «Включить Xbox-DNS DoH» во вкладке «Мои игры» или «Диагностика»"
        });

        // Global NRPT override check (e.g., OpenVPN Connect forcing 8.8.8.8/8.8.4.4 over Xbox-DNS DoH)
        var (nrptActive, nrptDetail) = DnsGuardService.DetectGlobalNrptOverride();
        if (nrptActive)
        {
            items.Add(new ConflictItem
            {
                Severity = "ERROR",
                Name = "Перехват DNS правилом NRPT",
                Status = nrptDetail,
                Recommendation = "Правило NRPT перебивает Xbox-DNS DoH (вызывает HTTP 451 в Back 4 Blood и ошибку tapir в Marathon). Отключите OpenVPN Connect / VPN с RU-выходом или переключите сервер."
            });
        }

        // Hosts duplicates check
        var hostsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"drivers\etc\hosts");
        try
        {
            if (File.Exists(hostsPath))
            {
                var nonEmpty = File.ReadAllLines(hostsPath)
                    .Select(l => l.Trim())
                    .Where(l => !string.IsNullOrEmpty(l) && !l.StartsWith('#'))
                    .ToList();
                var dupCount = nonEmpty.Count - nonEmpty.Distinct(StringComparer.OrdinalIgnoreCase).Count();
                items.Add(new ConflictItem
                {
                    Severity = dupCount > 0 ? "WARN" : "OK",
                    Name = "Файл hosts",
                    Status = $"{nonEmpty.Count} записей (дублей: {dupCount})",
                    Recommendation = dupCount > 0 ? "Есть дубли/статические IP — проверяйте актуальность для Telegram/Discord" : "Без дублей"
                });
            }
        }
        catch { }

        // Overlaps in zapret hostlists
        var overlaps = ListsService.FindHostlistOverlaps(zapretDir);
        items.Add(new ConflictItem
        {
            Severity = overlaps.Count > 0 ? "WARN" : "OK",
            Name = "Конфликты списков zapret",
            Status = overlaps.Count > 0 ? $"Пересечений: {overlaps.Count} ({string.Join(", ", overlaps.Take(5))})" : "Нет",
            Recommendation = overlaps.Count > 0 ? "Нажмите «Исправить конфликты» во вкладке «Списки и Игры»" : "Списки согласованы"
        });

        return items;
    }

    public static List<TestReportRow> LoadTestReports(string zapretDir)
    {
        var dir = Path.Combine(zapretDir, "utils", "test results");
        var list = new List<TestReportRow>();
        if (!Directory.Exists(dir)) return list;

        foreach (var file in Directory.GetFiles(dir, "*.txt").OrderByDescending(f => File.GetLastWriteTime(f)))
        {
            var row = new TestReportRow
            {
                FileName = Path.GetFileName(file),
                FullPath = file
            };
            try
            {
                foreach (var line in File.ReadLines(file, Encoding.UTF8))
                {
                    if (line.StartsWith("Test type", StringComparison.OrdinalIgnoreCase)) row.TestType = AfterColon(line);
                    else if (line.StartsWith("IPSet", StringComparison.OrdinalIgnoreCase)) row.IpsetMode = AfterColon(line);
                    else if (line.StartsWith("Started", StringComparison.OrdinalIgnoreCase)) row.StartedAt = AfterColon(line);
                    else if (line.StartsWith("Best strategy:", StringComparison.OrdinalIgnoreCase)) row.BestStrategy = AfterColon(line);
                }
            }
            catch { }
            list.Add(row);
        }
        return list;
    }

    public static List<StrategyScoreRow> ParseAnalytics(string reportPath)
    {
        var rows = new List<StrategyScoreRow>();
        if (!File.Exists(reportPath)) return rows;

        var inAnalytics = false;
        foreach (var raw in File.ReadLines(reportPath, Encoding.UTF8))
        {
            var line = raw.Trim();
            if (line.StartsWith("=== ANALYTICS ===", StringComparison.OrdinalIgnoreCase))
            {
                inAnalytics = true;
                continue;
            }
            if (!inAnalytics) continue;
            if (line.StartsWith("Best strategy:", StringComparison.OrdinalIgnoreCase)) break;
            if (string.IsNullOrEmpty(line)) continue;

            // DPI format
            var md = Regex.Match(line, @"^(.+?)\s*:\s*OK:\s*(\d+),\s*FAIL:\s*(\d+),\s*UNSUP:\s*(\d+),\s*BLOCKED:\s*(\d+)");
            if (md.Success)
            {
                rows.Add(new StrategyScoreRow
                {
                    Strategy = md.Groups[1].Value.Trim(),
                    Ok = int.Parse(md.Groups[2].Value),
                    Fail = int.Parse(md.Groups[3].Value),
                    Blocked = int.Parse(md.Groups[5].Value),
                    Extra = $"UNSUP: {md.Groups[4].Value}"
                });
                continue;
            }

            // Standard format
            var ms = Regex.Match(line, @"^(.+?)\s*:\s*HTTP OK:\s*(\d+),\s*ERR:\s*(\d+),\s*UNSUP:\s*(\d+),\s*Ping OK:\s*(\d+),\s*Fail:\s*(\d+)");
            if (ms.Success)
            {
                rows.Add(new StrategyScoreRow
                {
                    Strategy = ms.Groups[1].Value.Trim(),
                    Ok = int.Parse(ms.Groups[2].Value),
                    Fail = int.Parse(ms.Groups[3].Value),
                    Blocked = int.Parse(ms.Groups[6].Value),
                    Extra = $"Ping OK: {ms.Groups[5].Value}"
                });
            }
        }
        return rows.OrderByDescending(r => r.Ok).ThenBy(r => r.Fail).ToList();
    }

    public static void LaunchOfficialBenchmark(string zapretDir)
    {
        var ps1 = Path.Combine(zapretDir, "utils", "test zapret.ps1");
        if (!File.Exists(ps1)) throw new FileNotFoundException($"Не найден скрипт теста: {ps1}");

        var psi = new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -File \"{ps1}\"")
        {
            WorkingDirectory = zapretDir,
            UseShellExecute = true,
            Verb = "runas"
        };
        using var p = Process.Start(psi);
    }

    private static string GetServiceState(string name)
    {
        var (exists, state) = WinServiceHelper.QueryState(name);
        return exists ? state : "Не найдена";
    }

    private static string AfterColon(string line)
    {
        var idx = line.IndexOf(':');
        return idx >= 0 ? line[(idx + 1)..].Trim() : line;
    }

    private static readonly HashSet<string> PublicSafeIps = new(StringComparer.Ordinal)
    {
        "111.88.96.54", "111.88.96.55", "87.228.47.197", "1.1.1.1", "8.8.8.8", "8.8.4.4", "127.0.0.1", "203.0.113.113"
    };

    private static bool TryToInt64(object? raw, out long value)
    {
        value = 0;
        if (raw == null) return false;
        try { value = Convert.ToInt64(raw); return true; }
        catch { return false; }
    }

    private static string ScrubSensitiveText(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        // Scrub UNC paths and Windows drive paths (including spaces inside folder names)
        var s = Regex.Replace(text, @"\\\\[^\s,;)'""]+", "<path>");
        s = Regex.Replace(s, @"[A-Za-z]:\\(?:[^\r\n\\/:*?""<>|,;)'""]+\\)*[^\r\n\\/:*?""<>|,;)'""]*", "<path>");
        // Scrub IPv4 except known public DNS / loopback / RFC5737 stubs
        s = Regex.Replace(s, @"\b(?:\d{1,3}\.){3}\d{1,3}\b", m =>
            PublicSafeIps.Contains(m.Value) ? m.Value : "<ip>");
        // Scrub IPv6 literals (except loopback ::1)
        s = Regex.Replace(s, @"(?<![0-9a-fA-F:])(?:[0-9a-fA-F]{0,4}:){2,7}[0-9a-fA-F]{0,4}(?![0-9a-fA-F:])", m =>
            m.Value == "::1" ? m.Value : "<ipv6>");
        return s;
    }

    public static string BuildAnonymizedReport(
        string zapretDir,
        DnsHealthReport? dns,
        IEnumerable<ProbeResult>? probes,
        IEnumerable<DetectedGameRow>? games,
        IEnumerable<ConflictItem>? conflicts)
    {
        var st = ZapretServiceManager.GetStatus(zapretDir);
        var zapVer = ZapretUpdaterService.GetLocalVersion(zapretDir);
        var sb = new StringBuilder();

        sb.AppendLine("### Окружение");
        sb.AppendLine($"- ZapretHub: `v{AppUpdaterService.GetCurrentVersion()}` (portable: {(ConfigService.IsPortableMode ? "да" : "нет")})");
        sb.AppendLine($"- zapret2: `{zapVer}` • Стратегия: `{st.StrategyName}` • Служба: `{st.ServiceState}` • WinDivert: `{st.WinDivertState}`");
        sb.AppendLine($"- Режимы: `IPSet={st.IpsetMode}` ({st.IpsetCount}) • `GameFilter={st.GameFilterMode}` • `YouTube WS={st.YoutubeWsMode}`");
        sb.AppendLine($"- ОС: `Windows Build {Environment.OSVersion.Version.Build}` • Права админа: `{(st.IsAdmin ? "да" : "нет")}`");
        sb.AppendLine($"- Geo-Bypass: `{(KickGeoBypassService.IsRunning ? $"активен ({KickGeoBypassService.EgressLocation})" : "выключен")}` • `usque`: `{(UsqueService.IsRunning ? "активен" : "выключен")}` • `psiphon-core`: `{(PsiphonCoreService.IsConfigured ? "настроен" : "нет")}`");

        if (dns != null)
        {
            sb.AppendLine();
            sb.AppendLine("### DNS / DoH / NRPT (обезличено)");
            sb.AppendLine($"- Xbox-DNS DoH настроен: `{(dns.IsXboxDohConfigured ? "да" : "нет")}`");
            sb.AppendLine($"- Перехват UDP/53 провайдером: `{(dns.PlainDnsHijacked ? "да" : "нет")}`");
            sb.AppendLine($"- SmartDNS маршрут signon2: `{(dns.MarathonSignonViaSmartDns ? "да" : "нет")}`");
            sb.AppendLine($"- Глобальное правило NRPT (VPN override): `{(dns.NrptOverrideActive ? "да" : "нет")}`");
        }

        if (conflicts != null)
        {
            var issues = conflicts.Where(c => c.Severity is "ERROR" or "WARN").ToList();
            if (issues.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("### Конфликты");
                foreach (var c in issues.Take(12))
                    sb.AppendLine($"- `[{c.Severity}]` {ScrubSensitiveText(c.Name)}: {ScrubSensitiveText(c.Status)}");
            }
        }

        if (probes != null)
        {
            var pList = probes.ToList();
            if (pList.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("### Живые пробы");
                foreach (var p in pList.Take(25))
                    sb.AppendLine($"- `{p.Key}`: `{p.Status}` (HTTP `{p.HttpCode}`, {p.BytesText}, {p.LatencyText})");
            }
        }

        if (games != null)
        {
            // Include only known signature games to avoid listing arbitrary private software
            var matched = games.Where(g => g.Signature != null).ToList();
            if (matched.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("### Игры (только известные профили)");
                foreach (var g in matched.Take(20))
                {
                    var fails = g.FailedTargets.Count > 0 ? $" — {ScrubSensitiveText(string.Join(", ", g.FailedTargets.Take(3)))}" : "";
                    sb.AppendLine($"- **{g.Name}**: `{g.StatusCode}` ({g.StatusText}, {g.CoverageText}){fails}");
                }
            }
        }

        return sb.ToString().TrimEnd();
    }
}
