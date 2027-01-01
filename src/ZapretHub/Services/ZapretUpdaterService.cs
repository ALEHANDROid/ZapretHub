using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ZapretHub.Models;

namespace ZapretHub.Services;

public sealed class UpdateCheckResult
{
    public string LocalVersion { get; set; } = "unknown";
    public string LatestVersion { get; set; } = "unknown";
    public bool HasUpdate { get; set; }
    public string ReleaseUrl { get; set; } = "";
    public string ZipUrl { get; set; } = "";
    public string ZipName { get; set; } = "";
    public string ZipSha256 { get; set; } = "";
    public string Error { get; set; } = "";
}

public static class ZapretUpdaterService
{
    public const string LatestReleaseApiUrl = "https://api.github.com/repos/Flowseal/zapret-discord-youtube/releases/latest";
    public const string VersionTextUrl = "https://raw.githubusercontent.com/Flowseal/zapret-discord-youtube/main/.service/version.txt";
    public const string IpsetServiceUrl = "https://raw.githubusercontent.com/Flowseal/zapret-discord-youtube/refs/heads/main/.service/ipset-service.txt";
    private const long MaxZapretZipBytes = 250L * 1024 * 1024;

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    // Essential extra CIDRs not always included in upstream ipset-service.txt (Roblox, Meta/Instagram, Telegram)
    private static readonly string[] ExtraGameAndBlockedCidrs =
    {
        "128.116.0.0/17", "103.140.28.0/23", "141.193.3.0/24", "209.206.40.0/21",
        "57.144.0.0/14", "157.240.0.0/17", "157.240.192.0/18",
        "149.154.160.0/20", "91.108.4.0/22", "91.108.8.0/22", "91.108.12.0/22",
        "91.108.16.0/22", "91.108.20.0/22", "91.108.56.0/22", "91.105.192.0/23",
        "185.76.151.0/24", "2001:67c:4e8::/48", "2001:b28:f23c::/48",
        "2001:b28:f23d::/48", "2001:b28:f23f::/48", "2a0a:f280::/32"
    };

    private static readonly string[] PreservedRelativeFiles =
    {
        @"lists\list-general-user.txt",
        @"lists\list-exclude-user.txt",
        @"lists\ipset-exclude-user.txt",
        @"lists\ipset-all.txt",
        @"lists\ipset-all.txt.backup",
        @"utils\game_filter.enabled",
        @"utils\youtube_ws.enabled",
        @"utils\check_updates.enabled",
        @"utils\targets.txt",
        @"bin\ACTIVE_DISCORD_UDP.bin",
        @"bin\ACTIVE_GAME_UDP.bin"
    };

    public static string GetLocalVersion(string zapretDir)
    {
        var serviceBat = Path.Combine(zapretDir, "service.bat");
        if (!File.Exists(serviceBat)) return "unknown";
        try
        {
            foreach (var line in File.ReadLines(serviceBat, Encoding.UTF8))
            {
                var m = Regex.Match(line, @"^\s*@?set\s+""LOCAL_VERSION=([^""\s]+)""", RegexOptions.IgnoreCase);
                if (m.Success) return m.Groups[1].Value.Trim();
            }
        }
        catch { }
        return "unknown";
    }

    public static async Task<UpdateCheckResult> CheckForUpdatesAsync(string zapretDir, string mirrorUrl = "", CancellationToken ct = default)
    {
        var result = new UpdateCheckResult { LocalVersion = GetLocalVersion(zapretDir) };
        var urls = new List<string> { LatestReleaseApiUrl };
        if (!string.IsNullOrWhiteSpace(mirrorUrl))
        {
            var m = mirrorUrl.Trim();
            if (Uri.TryCreate(m, UriKind.Absolute, out var mu) && mu.Scheme == Uri.UriSchemeHttps)
                urls.Add(m);
            else
                return new UpdateCheckResult { LocalVersion = result.LocalVersion, Error = "Зеркало обновлений должно использовать https://." };
        }

        Exception? lastEx = null;
        foreach (var apiUrl in urls)
        {
            try
            {
                using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                reqCts.CancelAfter(TimeSpan.FromSeconds(12));
                var json = await NetworkHelpers.GetStringHttpsOnlyAsync(SharedClient, apiUrl, reqCts.Token);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                var tag = root.TryGetProperty("tag_name", out var tagEl) ? (tagEl.GetString() ?? "") : "";
                result.LatestVersion = tag.Trim().TrimStart('v', 'V');
                result.ReleaseUrl = root.TryGetProperty("html_url", out var urlEl) ? (urlEl.GetString() ?? "") : "";

                if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
                {
                    foreach (var asset in assets.EnumerateArray())
                    {
                        var name = asset.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "") : "";
                        if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;
                        result.ZipName = name;
                        result.ZipUrl = asset.TryGetProperty("browser_download_url", out var dEl) ? (dEl.GetString() ?? "") : "";
                        if (asset.TryGetProperty("digest", out var digEl))
                        {
                            var dig = digEl.GetString() ?? "";
                            if (dig.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                                result.ZipSha256 = dig["sha256:".Length..].Trim();
                        }
                        break;
                    }
                }

                result.HasUpdate = IsNewerVersion(result.LocalVersion, result.LatestVersion);
                result.Error = "";
                return result;
            }
            catch (Exception ex) { lastEx = ex; }
        }

        result.Error = $"Ошибка проверки: {lastEx?.Message}";
        return result;
    }

    // Bootstrap a complete, known release. The update path intentionally skips files
    // such as ACTIVE_*.bin and ipset-all.txt that a new installation needs.
    internal const string FirstRunArchive = "zapret-discord-youtube-2.0.0.zip";
    private const string FirstRunUrl = "https://github.com/Flowseal/zapret-discord-youtube/releases/download/2.0.0/" + FirstRunArchive;
    private const string FirstRunAssetApi = "https://api.github.com/repos/Flowseal/zapret-discord-youtube/releases/assets/826909585";
    private const string FirstRunHash = "d684dd566ff286a4c4fc5615e06455058859f01e98142e2853468a9509ac3d70";

    internal static bool HasVerifiedLocalArchive(string directory)
    {
        try
        {
            var archive = new FileInfo(Path.Combine(directory, FirstRunArchive));
            return archive.Exists && archive.Length == 1795254 &&
                   FirstRunHash.Equals(SafeZip.ComputeSha256(archive.FullName), StringComparison.OrdinalIgnoreCase);
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    public static Task<string> EnsureFirstRunCoreAsync(CancellationToken ct) => Task.Run(async () =>
    {
        var retry = false;
        async Task GetPackageAsync(string path, CancellationToken token)
        {
            if (HasVerifiedLocalArchive(ConfigService.AppBaseDir))
            {
                File.Copy(Path.Combine(ConfigService.AppBaseDir, FirstRunArchive), path);
                return;
            }

            var url = retry ? FirstRunAssetApi : FirstRunUrl;
            using var client = CreateSharedClient(retry ? 30 : 10);
            client.DefaultRequestHeaders.Accept.Clear();
            client.DefaultRequestHeaders.Accept.ParseAdd("application/octet-stream");
            retry = true;
            await NetworkHelpers.DownloadHttpsOnlyFileAsync(client, url, path, 12 * 1024 * 1024, token);
        }
        return await PrepareFirstRunCoreAsync(ConfigService.ManagedZapretDir, GetPackageAsync, ct);
    }, ct);

    internal static async Task<string> PrepareFirstRunCoreAsync(string target,
        Func<string, CancellationToken, Task> download, CancellationToken ct)
    {
        if (ConfigService.CanStartZapret(target)) return target;
        var parent = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(parent);
        // Keep an incomplete previous installation intact, including user lists.
        if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
        {
            target = Path.Combine(parent, "zapret-2.0.0");
            if (ConfigService.CanStartZapret(target)) return target;
        }
        var staging = Path.Combine(parent, $".setup-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(75));
            var zip = Path.Combine(staging, "package.zip");
            try
            {
                await download(zip, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!timeout.IsCancellationRequested &&
                                       ex is HttpRequestException or TaskCanceledException)
            {
                // A short-lived connection failure should not require another click.
                File.Delete(zip);
                await Task.Delay(TimeSpan.FromSeconds(1), timeout.Token).ConfigureAwait(false);
                await download(zip, timeout.Token).ConfigureAwait(false);
            }
            if (!FirstRunHash.Equals(SafeZip.ComputeSha256(zip), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Проверка загруженных файлов не пройдена.");
            var unpacked = Path.Combine(staging, "files");
            SafeZip.ExtractSafely(zip, unpacked, 64 * 1024 * 1024);
            var payload = FindPayloadRoot(unpacked) ?? throw new InvalidDataException("Архив неполный.");
            foreach (var file in new[] { @"bin\WinDivert.dll", @"bin\WinDivert64.sys", @"bin\cygwin1.dll",
                                         @"lua\zapret-lib.lua", @"lists\list-general.txt", "general (EXP).bat" })
                if (!File.Exists(Path.Combine(payload, file))) throw new InvalidDataException($"Нет файла {file}.");
            ZapretServiceManager.BuildWinws2Args(payload, Path.Combine(payload, "general (EXP).bat"));
            ct.ThrowIfCancellationRequested();
            if (ConfigService.CanStartZapret(target)) return target;
            if (Directory.Exists(target)) Directory.Delete(target, recursive: false);
            Directory.Move(payload, target);
            return target;
        }
        finally
        {
            try { Directory.Delete(staging, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    public static async Task<(bool Ok, string Message)> UpdateZapretFromLocalZipAsync(
        string zapretDir,
        string localZipPath,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        if (!File.Exists(localZipPath))
            return (false, $"Локальный архив не найден: {localZipPath}");

        var statusBefore = ZapretServiceManager.GetStatus(zapretDir);
        if (statusBefore.ServiceInstalled && !ZapretServiceManager.IsAdministrator())
            return (false, "Служба zapret установлена — для её остановки и оффлайн-обновления запустите ZapretHub от имени администратора.");

        var tempExtract = Path.Combine(Path.GetTempPath(), $"ZapretHub_offline_{Guid.NewGuid():N}");
        try
        {
            var localVer = GetLocalVersion(zapretDir);
            progress?.Report($"Распаковываю оффлайн-архив {Path.GetFileName(localZipPath)}...");
            SafeZip.ExtractSafely(localZipPath, tempExtract);

            var payloadRoot = FindPayloadRoot(tempExtract);
            if (payloadRoot == null)
                return (false, "В архиве не найдены bin\\winws2.exe и service.bat. Обновление отменено.");

            return await ApplyExtractedCoreAsync(zapretDir, payloadRoot, statusBefore, localVer, "Оффлайн ZIP", progress, ct);
        }
        catch (Exception ex)
        {
            return (false, $"Ошибка оффлайн-обновления: {ex.Message}");
        }
        finally
        {
            try { if (Directory.Exists(tempExtract)) Directory.Delete(tempExtract, true); } catch { }
        }
    }

    public static async Task<(bool Ok, string Message)> UpdateZapretCoreAsync(
        string zapretDir,
        UpdateCheckResult info,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(info.ZipUrl))
            return (false, "В релизе не найден ZIP-архив для скачивания.");
        if (!Uri.TryCreate(info.ZipUrl, UriKind.Absolute, out var zipUri) || zipUri.Scheme != Uri.UriSchemeHttps)
            return (false, "Отказано: ссылка на архив должна использовать защищённый протокол HTTPS.");
        if (string.IsNullOrWhiteSpace(info.ZipSha256))
            return (false, "Отказано: в ответе GitHub отсутствует контрольная сумма SHA-256 архива (используйте проверенный оффлайн ZIP при необходимости).");

        var statusBefore = ZapretServiceManager.GetStatus(zapretDir);
        if (statusBefore.ServiceInstalled && !ZapretServiceManager.IsAdministrator())
            return (false, "Служба zapret установлена — для её остановки и обновления ядра запустите ZapretHub от имени администратора.");

        var tempId = Guid.NewGuid().ToString("N")[..8];
        var tempZip = Path.Combine(Path.GetTempPath(), $"ZapretHub_update_{tempId}.zip");
        var tempExtract = Path.Combine(Path.GetTempPath(), $"ZapretHub_extract_{tempId}");

        try
        {
            progress?.Report($"Скачиваю {info.ZipName}...");
            using (var dlCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                dlCts.CancelAfter(TimeSpan.FromSeconds(90));
                await NetworkHelpers.DownloadHttpsOnlyFileAsync(SharedClient, zipUri.ToString(), tempZip, MaxZapretZipBytes, dlCts.Token);
            }

            progress?.Report("Проверяю SHA-256 архива...");
            var actualHash = SafeZip.ComputeSha256(tempZip);
            if (!actualHash.Equals(info.ZipSha256, StringComparison.OrdinalIgnoreCase))
                return (false, $"Не совпал SHA-256 архива! Ожидался {info.ZipSha256}, получен {actualHash}. Обновление отменено.");

            progress?.Report("Распаковываю и проверяю целостность...");
            SafeZip.ExtractSafely(tempZip, tempExtract);

            var payloadRoot = FindPayloadRoot(tempExtract);
            if (payloadRoot == null)
                return (false, "В скачанном архиве не найдены bin\\winws2.exe и service.bat. Обновление отменено.");

            return await ApplyExtractedCoreAsync(zapretDir, payloadRoot, statusBefore, info.LocalVersion, "SHA-256 проверен", progress, ct);
        }
        catch (Exception ex)
        {
            return (false, $"Ошибка обновления ядра: {ex.Message}");
        }
        finally
        {
            try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
            try { if (Directory.Exists(tempExtract)) Directory.Delete(tempExtract, true); } catch { }
        }
    }

    private static async Task<(bool Ok, string Message)> ApplyExtractedCoreAsync(
        string zapretDir,
        string payloadRoot,
        ZapretStatus statusBefore,
        string localVersion,
        string sourceNote,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        var safeVer = Regex.Replace(localVersion ?? "unknown", @"[^A-Za-z0-9._-]", "_");
        var stamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");
        var backupDir = Path.Combine(zapretDir, "utils", "backup-zaphub", $"pre-update-{safeVer}-{stamp}");
        Directory.CreateDirectory(backupDir);
        progress?.Report("Сохраняю резервную копию настроек, списков и ядра...");
        var preservedSnapshots = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var rel in PreservedRelativeFiles)
        {
            var full = Path.Combine(zapretDir, rel);
            if (!File.Exists(full)) continue;
            preservedSnapshots[rel] = await File.ReadAllBytesAsync(full, ct);
            var bDst = Path.Combine(backupDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(bDst)!);
            File.Copy(full, bDst, true);
        }

        // Backup replaced core directories/files for rollback if copy fails halfway
        var rollbackDir = Path.Combine(backupDir, "_core_rollback");
        BackupCoreForRollback(zapretDir, rollbackDir);

        var serviceBatPath = Path.Combine(zapretDir, "service.bat");
        if (File.Exists(serviceBatPath))
            File.Copy(serviceBatPath, Path.Combine(backupDir, "service.bat"), true);

        var wasRunning = statusBefore.ServiceState.Equals("Running", StringComparison.OrdinalIgnoreCase) || statusBefore.Winws2Pid.HasValue;
        var prevStrategy = statusBefore.StrategyName;
        if (statusBefore.ServiceInstalled || statusBefore.Winws2Pid.HasValue)
        {
            progress?.Report("Останавливаю службу zapret и WinDivert...");
            await ZapretServiceManager.RemoveServicesAsync();
            await Task.Delay(500, ct);
        }

        progress?.Report("Копирую новые файлы ядра zapret2...");
        try
        {
            CopyCoreFiles(payloadRoot, zapretDir);
        }
        catch (Exception copyEx)
        {
            progress?.Report("Ошибка копирования — откатываю прежнее ядро...");
            try { CopyDirectoryMerge(rollbackDir, zapretDir, _ => true); } catch { }
            return (false, $"Ошибка копирования файлов ядра (выполнен откат): {copyEx.Message}");
        }

        progress?.Report("Восстанавливаю пользовательские списки и настройки...");
        foreach (var kv in preservedSnapshots)
        {
            var dst = Path.Combine(zapretDir, kv.Key);
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            FileIo.WriteAllBytesAtomic(dst, kv.Value);
        }

        if (statusBefore.ServiceInstalled || wasRunning)
        {
            var bat = (!string.IsNullOrWhiteSpace(prevStrategy) && prevStrategy != "—")
                ? Path.Combine(zapretDir, prevStrategy + ".bat")
                : "";
            if (string.IsNullOrEmpty(bat) || !File.Exists(bat))
                bat = ZapretServiceManager.ListStrategies(zapretDir).FirstOrDefault()?.FullPath ?? "";
            if (File.Exists(bat))
            {
                progress?.Report($"Переустанавливаю службу со стратегией {Path.GetFileNameWithoutExtension(bat)}...");
                await ZapretServiceManager.InstallOrReinstallServiceAsync(zapretDir, bat);
                if (!wasRunning)
                    await ZapretServiceManager.StopServiceAsync();
            }
        }

        var newVer = GetLocalVersion(zapretDir);
        return (true, $"Ядро обновлено: {localVersion} → {newVer} ({sourceNote}, списки и настройки сохранены). Бэкап: {backupDir}");
    }

    public static async Task<(bool Ok, string Message)> UpdateIpsetMergeAsync(string zapretDir, CancellationToken ct = default)
    {
        try
        {
            using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            reqCts.CancelAfter(TimeSpan.FromSeconds(25));
            var remoteRaw = await NetworkHelpers.GetStringHttpsOnlyAsync(SharedClient, IpsetServiceUrl, reqCts.Token);

            var merged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var ordered = new List<string>();
            int remoteValid = 0;

            foreach (var raw in remoteRaw.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
            {
                var c = raw.Trim();
                if (ListsService.IsValidCidr(c, out _))
                {
                    remoteValid++;
                    if (merged.Add(c)) ordered.Add(c);
                }
            }

            if (remoteValid < 1000)
                return (false, $"Загруженный ipset подозрительно мал ({remoteValid} CIDR). Обновление отменено.");

            var (currentMode, _) = ListsService.GetIpsetStatus(zapretDir);
            var targetPath = currentMode == "loaded"
                ? Path.Combine(zapretDir, "lists", "ipset-all.txt")
                : Path.Combine(zapretDir, "lists", "ipset-all.txt.backup");

            int preserved = 0;
            if (File.Exists(targetPath))
            {
                ZapretServiceManager.BackupFileOnce(zapretDir, targetPath);
                foreach (var raw in File.ReadLines(targetPath, Encoding.UTF8))
                {
                    var c = raw.Trim();
                    if (c == "203.0.113.113/32") continue;
                    if (ListsService.IsValidCidr(c, out _) && merged.Add(c))
                    {
                        ordered.Add(c);
                        preserved++;
                    }
                }
            }

            int extraAdded = 0;
            foreach (var c in ExtraGameAndBlockedCidrs)
            {
                if (merged.Add(c))
                {
                    ordered.Add(c);
                    extraAdded++;
                }
            }

            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            FileIo.WriteAllTextAtomic(targetPath, string.Join("\r\n", ordered) + "\r\n", Utf8NoBom);

            var where = currentMode == "loaded" ? "ipset-all.txt" : "ipset-all.txt.backup (текущий режим не изменён)";
            return (true, $"Обновлён {where}: {ordered.Count} уникальных CIDR (из GitHub: {remoteValid}, сохранено своих: {preserved}, добавлено игровых/блок.: {extraAdded}). Перезапустите службу для применения.");
        }
        catch (Exception ex)
        {
            return (false, $"Ошибка обновления ipset: {ex.Message}");
        }
    }

    private static void CopyCoreFiles(string srcRoot, string dstRoot)
    {
        // Top-level .bat files
        foreach (var bat in Directory.GetFiles(srcRoot, "*.bat"))
            File.Copy(bat, Path.Combine(dstRoot, Path.GetFileName(bat)), true);

        // lua\
        CopyDirectoryMerge(Path.Combine(srcRoot, "lua"), Path.Combine(dstRoot, "lua"), _ => true);

        // bin\ (do not overwrite ACTIVE_*.bin)
        CopyDirectoryMerge(Path.Combine(srcRoot, "bin"), Path.Combine(dstRoot, "bin"),
            name => !name.StartsWith("ACTIVE_", StringComparison.OrdinalIgnoreCase));

        // lists\ (update only base upstream lists, not user files or ipset-all)
        var allowedLists = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "list-general.txt", "list-exclude.txt", "list-google.txt", "ipset-exclude.txt"
        };
        CopyDirectoryMerge(Path.Combine(srcRoot, "lists"), Path.Combine(dstRoot, "lists"),
            name => allowedLists.Contains(name));

        // utils\test zapret.ps1
        var srcTest = Path.Combine(srcRoot, "utils", "test zapret.ps1");
        if (File.Exists(srcTest))
        {
            Directory.CreateDirectory(Path.Combine(dstRoot, "utils"));
            File.Copy(srcTest, Path.Combine(dstRoot, "utils", "test zapret.ps1"), true);
        }
    }

    private static void BackupCoreForRollback(string zapretDir, string rollbackDir)
    {
        try
        {
            Directory.CreateDirectory(rollbackDir);
            foreach (var bat in Directory.GetFiles(zapretDir, "*.bat"))
                File.Copy(bat, Path.Combine(rollbackDir, Path.GetFileName(bat)), true);
            CopyDirectoryMerge(Path.Combine(zapretDir, "lua"), Path.Combine(rollbackDir, "lua"), _ => true);
            CopyDirectoryMerge(Path.Combine(zapretDir, "bin"), Path.Combine(rollbackDir, "bin"),
                name => !name.StartsWith("ACTIVE_", StringComparison.OrdinalIgnoreCase));
        }
        catch { }
    }

    private static void CopyDirectoryMerge(string srcDir, string dstDir, Func<string, bool> includeFile)
    {
        if (!Directory.Exists(srcDir)) return;
        Directory.CreateDirectory(dstDir);
        foreach (var file in Directory.GetFiles(srcDir))
        {
            var name = Path.GetFileName(file);
            if (includeFile(name))
                File.Copy(file, Path.Combine(dstDir, name), true);
        }
        foreach (var sub in Directory.GetDirectories(srcDir))
        {
            CopyDirectoryMerge(sub, Path.Combine(dstDir, Path.GetFileName(sub)), includeFile);
        }
    }

    private static string? FindPayloadRoot(string extractDir)
    {
        if (File.Exists(Path.Combine(extractDir, "bin", "winws2.exe")) && File.Exists(Path.Combine(extractDir, "service.bat")))
            return extractDir;
        foreach (var sub in Directory.GetDirectories(extractDir))
        {
            if (File.Exists(Path.Combine(sub, "bin", "winws2.exe")) && File.Exists(Path.Combine(sub, "service.bat")))
                return sub;
        }
        return null;
    }

    public static bool IsNewerVersion(string localVer, string remoteVer)
    {
        if (string.IsNullOrWhiteSpace(remoteVer) || remoteVer == "unknown") return false;
        if (string.IsNullOrWhiteSpace(localVer) || localVer == "unknown") return true;

        static (Version Ver, string Pre) SplitSemVer(string s)
        {
            var clean = s.Trim().TrimStart('v', 'V');
            var dash = clean.IndexOf('-');
            var core = dash >= 0 ? clean[..dash] : clean;
            var pre = dash >= 0 ? clean[(dash + 1)..] : "";
            return Version.TryParse(core, out var v) ? (v, pre) : (new Version(0, 0), clean);
        }

        var (lv, lPre) = SplitSemVer(localVer);
        var (rv, rPre) = SplitSemVer(remoteVer);
        if (lv.Major > 0 || lv.Minor > 0 || rv.Major > 0 || rv.Minor > 0)
        {
            if (rv != lv) return rv > lv;
            // Same core version: stable (empty pre) is newer than prerelease
            if (string.IsNullOrEmpty(rPre) && !string.IsNullOrEmpty(lPre)) return true;
            if (!string.IsNullOrEmpty(rPre) && string.IsNullOrEmpty(lPre)) return false;
            return string.Compare(rPre, lPre, StringComparison.OrdinalIgnoreCase) > 0;
        }
        return !string.Equals(localVer.Trim(), remoteVer.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static readonly HttpClient SharedClient = CreateSharedClient();

    private static HttpClient CreateSharedClient(int connectSeconds = 6)
    {
        var handler = new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(2), ConnectTimeout = TimeSpan.FromSeconds(connectSeconds) };
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"{NetworkHelpers.DefaultUserAgent} (+https://github.com/Flowseal/zapret-discord-youtube)");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }
}
