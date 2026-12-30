using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ZapretHub.Services;

public sealed class AppUpdateCheckResult
{
    public string LocalVersion { get; set; } = "1.0.0";
    public string LatestVersion { get; set; } = "";
    public bool HasUpdate { get; set; }
    public string ReleaseUrl { get; set; } = "";
    public string ZipUrl { get; set; } = "";
    public string ZipName { get; set; } = "";
    public string ZipSha256 { get; set; } = "";
    public string Notes { get; set; } = "";
    public string Error { get; set; } = "";
}

public static class AppUpdaterService
{
    public const string LatestReleaseApiUrl = "https://api.github.com/repos/ALEHANDROid/ZapretHub/releases/latest";
    public const string ExpectedAssetName = "ZapretHub-Portable.zip";

    public static string GetCurrentVersion()
    {
        var ver = Assembly.GetExecutingAssembly().GetName().Version;
        if (ver == null) return "1.5.5";
        return $"{ver.Major}.{ver.Minor}.{Math.Max(0, ver.Build)}";
    }

    public static async Task<AppUpdateCheckResult> CheckForAppUpdateAsync(CancellationToken ct = default)
    {
        var result = new AppUpdateCheckResult { LocalVersion = GetCurrentVersion() };
        try
        {
            using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            reqCts.CancelAfter(TimeSpan.FromSeconds(12));
            var json = await SharedClient.GetStringAsync(LatestReleaseApiUrl, reqCts.Token);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var tag = root.TryGetProperty("tag_name", out var tagEl) ? (tagEl.GetString() ?? "") : "";
            result.LatestVersion = tag.Trim().TrimStart('v', 'V');
            result.ReleaseUrl = root.TryGetProperty("html_url", out var urlEl) ? (urlEl.GetString() ?? "") : "";
            result.Notes = root.TryGetProperty("body", out var bodyEl) ? (bodyEl.GetString() ?? "") : "";

            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    var name = asset.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "") : "";
                    if (!name.Equals(ExpectedAssetName, StringComparison.OrdinalIgnoreCase) &&
                        !name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                        continue;

                    result.ZipName = name;
                    result.ZipUrl = asset.TryGetProperty("browser_download_url", out var dEl) ? (dEl.GetString() ?? "") : "";
                    if (asset.TryGetProperty("digest", out var digEl))
                    {
                        var dig = digEl.GetString() ?? "";
                        if (dig.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                            result.ZipSha256 = dig["sha256:".Length..].Trim();
                    }
                    if (name.Equals(ExpectedAssetName, StringComparison.OrdinalIgnoreCase))
                        break;
                }
            }

            result.HasUpdate = ZapretUpdaterService.IsNewerVersion(result.LocalVersion, result.LatestVersion);
            result.Error = "";
            return result;
        }
        catch (Exception ex)
        {
            result.Error = $"Не удалось проверить обновления ZapretHub: {ex.Message}";
            return result;
        }
    }

    public static async Task<(bool Ok, string Message)> DownloadAndLaunchSelfUpdateAsync(
        AppUpdateCheckResult info,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(info.ZipUrl))
            return (false, "В релизе GitHub не найден архив ZapretHub-Portable.zip.");

        if (!Uri.TryCreate(info.ZipUrl, UriKind.Absolute, out var zipUri) || zipUri.Scheme != Uri.UriSchemeHttps)
            return (false, "Отказано: ссылка на обновление должна использовать HTTPS.");

        if (string.IsNullOrWhiteSpace(info.ZipSha256))
            return (false, "Отказано: в ответе GitHub отсутствует контрольная сумма SHA-256.");

        var stamp = Guid.NewGuid().ToString("N")[..8];
        var tempZip = Path.Combine(Path.GetTempPath(), $"ZapretHub_selfupdate_{stamp}.zip");
        var tempExtract = Path.Combine(Path.GetTempPath(), $"ZapretHub_selfextract_{stamp}");
        var scriptPath = Path.Combine(Path.GetTempPath(), $"ZapretHub_apply_{stamp}.ps1");

        try
        {
            progress?.Report($"Скачиваю ZapretHub v{info.LatestVersion}...");
            using (var dlCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                dlCts.CancelAfter(TimeSpan.FromMinutes(3));
                await using var resp = await SharedClient.GetStreamAsync(zipUri, dlCts.Token);
                await using var fs = File.Create(tempZip);
                await resp.CopyToAsync(fs, dlCts.Token);
            }

            progress?.Report("Проверяю SHA-256...");
            var actualHash = ComputeSha256(tempZip);
            if (!actualHash.Equals(info.ZipSha256, StringComparison.OrdinalIgnoreCase))
            {
                TryDeleteFile(tempZip);
                return (false, $"Не совпал SHA-256! Ожидался {info.ZipSha256}, получен {actualHash}. Обновление отменено.");
            }

            progress?.Report("Распаковываю и проверяю структуру...");
            ExtractZipSafely(tempZip, tempExtract);
            TryDeleteFile(tempZip);

            var payloadRoot = FindAppRoot(tempExtract);
            if (payloadRoot == null)
            {
                TryDeleteDir(tempExtract);
                return (false, "В архиве не найден ZapretHub.exe. Обновление отменено.");
            }

            var targetDir = ConfigService.AppBaseDir;
            var targetExe = Path.Combine(targetDir, "ZapretHub.exe");
            var pid = Environment.ProcessId;

            var script = BuildApplyScript(pid, payloadRoot, targetDir, targetExe, tempExtract, scriptPath);
            // UTF-8 with BOM so Windows PowerShell 5.1 handles non-ASCII paths cleanly
            File.WriteAllText(scriptPath, script, new UTF8Encoding(true));

            progress?.Report("Применяю обновление и перезапускаю ZapretHub...");
            var psi = new ProcessStartInfo("powershell.exe",
                $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            Process.Start(psi);
            return (true, $"Обновление до v{info.LatestVersion} проверено (SHA-256 OK). Перезапускаю ZapretHub...");
        }
        catch (Exception ex)
        {
            TryDeleteFile(tempZip);
            TryDeleteDir(tempExtract);
            TryDeleteFile(scriptPath);
            return (false, $"Ошибка автообновления: {ex.Message}");
        }
    }

    private static string BuildApplyScript(
        int pid,
        string payloadRoot,
        string targetDir,
        string targetExe,
        string tempExtract,
        string scriptPath)
    {
        static string Esc(string s) => s.Replace("'", "''");
        var pRoot = Esc(payloadRoot);
        var tDir = Esc(targetDir);
        var tExe = Esc(targetExe);
        var tmp = Esc(tempExtract);
        var self = Esc(scriptPath);

        return $@"$ErrorActionPreference = 'SilentlyContinue'
$pidToWait = {pid}
for ($i = 0; $i -lt 40; $i++) {{
    if (-not (Get-Process -Id $pidToWait -ErrorAction SilentlyContinue)) {{ break }}
    Start-Sleep -Milliseconds 500
}}
Start-Sleep -Milliseconds 400

$src = '{pRoot}'
$dst = '{tDir}'

# 1. Replace main exe & README
$newExe = Join-Path $src 'ZapretHub.exe'
if (Test-Path $newExe) {{
    for ($a = 0; $a -lt 8; $a++) {{
        try {{
            Copy-Item -Path $newExe -Destination (Join-Path $dst 'ZapretHub.exe') -Force -ErrorAction Stop
            break
        }} catch {{
            Start-Sleep -Milliseconds 500
        }}
    }}
}}
$newReadme = Join-Path $src 'README.txt'
if (Test-Path $newReadme) {{ Copy-Item -Path $newReadme -Destination (Join-Path $dst 'README.txt') -Force }}

# 2. Update companion extension folder
$srcExt = Join-Path $src 'extensions'
if (Test-Path $srcExt) {{
    $dstExt = Join-Path $dst 'extensions'
    New-Item -ItemType Directory -Force -Path $dstExt | Out-Null
    Copy-Item -Path (Join-Path $srcExt '*') -Destination $dstExt -Recurse -Force
}}

# 2b. Update embedded core binaries (usque / psiphon / etc., never touching data\)
$srcCore = Join-Path $src 'core'
if (Test-Path $srcCore) {{
    $dstCore = Join-Path $dst 'core'
    New-Item -ItemType Directory -Force -Path $dstCore | Out-Null
    Get-ChildItem -Path $srcCore -File | ForEach-Object {{
        $target = Join-Path $dstCore $_.Name
        for ($a = 0; $a -lt 8; $a++) {{
            try {{
                Copy-Item -Path $_.FullName -Destination $target -Force -ErrorAction Stop
                break
            }} catch {{
                Start-Sleep -Milliseconds 500
            }}
        }}
    }}
}}

# 3. Update zapret base files while preserving user data, lists, ACTIVE fakes, and flags
$srcZap = Join-Path $src 'zapret'
$dstZap = Join-Path $dst 'zapret'
if ((Test-Path $srcZap) -and (Test-Path $dstZap)) {{
    Get-ChildItem -Path $srcZap -Filter '*.bat' -File | ForEach-Object {{
        Copy-Item -Path $_.FullName -Destination (Join-Path $dstZap $_.Name) -Force
    }}
    $srcLua = Join-Path $srcZap 'lua'
    if (Test-Path $srcLua) {{
        $dstLua = Join-Path $dstZap 'lua'
        New-Item -ItemType Directory -Force -Path $dstLua | Out-Null
        Copy-Item -Path (Join-Path $srcLua '*') -Destination $dstLua -Recurse -Force
    }}
    $srcLists = Join-Path $srcZap 'lists'
    $dstLists = Join-Path $dstZap 'lists'
    if (Test-Path $srcLists) {{
        New-Item -ItemType Directory -Force -Path $dstLists | Out-Null
        foreach ($ln in @('list-general.txt','list-exclude.txt','list-google.txt','ipset-exclude.txt')) {{
            $lf = Join-Path $srcLists $ln
            if (Test-Path $lf) {{ Copy-Item -Path $lf -Destination (Join-Path $dstLists $ln) -Force }}
        }}
    }}
    $srcTest = Join-Path $srcZap 'utils\test zapret.ps1'
    if (Test-Path $srcTest) {{
        $dstUtils = Join-Path $dstZap 'utils'
        New-Item -ItemType Directory -Force -Path $dstUtils | Out-Null
        Copy-Item -Path $srcTest -Destination (Join-Path $dstUtils 'test zapret.ps1') -Force
    }}
}}

# 4. Relaunch updated ZapretHub
$exe = '{tExe}'
if (Test-Path $exe) {{
    Start-Process -FilePath $exe -WorkingDirectory $dst
}}

# 5. Cleanup temp files
Start-Sleep -Seconds 1
Remove-Item -Path '{tmp}' -Recurse -Force
Remove-Item -Path '{self}' -Force
";
    }

    private static string? FindAppRoot(string extractDir)
    {
        if (File.Exists(Path.Combine(extractDir, "ZapretHub.exe")))
            return extractDir;
        foreach (var sub in Directory.GetDirectories(extractDir))
        {
            if (File.Exists(Path.Combine(sub, "ZapretHub.exe")))
                return sub;
        }
        return null;
    }

    private static void ExtractZipSafely(string zipPath, string destinationDir)
    {
        var fullDest = Path.GetFullPath(destinationDir);
        if (!fullDest.EndsWith(Path.DirectorySeparatorChar))
            fullDest += Path.DirectorySeparatorChar;
        Directory.CreateDirectory(fullDest);

        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name))
                continue;
            var targetPath = Path.GetFullPath(Path.Combine(fullDest, entry.FullName));
            if (!targetPath.StartsWith(fullDest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Небезопасный путь в архиве (Zip-Slip): {entry.FullName}");
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            entry.ExtractToFile(targetPath, overwrite: true);
        }
    }

    private static readonly HttpClient SharedClient = CreateSharedClient();

    private static HttpClient CreateSharedClient()
    {
        var handler = new SocketsHttpHandler { AllowAutoRedirect = true, PooledConnectionLifetime = TimeSpan.FromMinutes(2), ConnectTimeout = TimeSpan.FromSeconds(6) };
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"ZapretHub/{GetCurrentVersion()} (+https://github.com/ALEHANDROid/ZapretHub)");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    private static string ComputeSha256(string path)
    {
        using var sha = SHA256.Create();
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(sha.ComputeHash(fs));
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void TryDeleteDir(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch { }
    }
}
