using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace ZapretHub.Services;

public sealed class AppUpdateCheckResult
{
    public string LocalVersion { get; set; } = AppUpdaterService.GetCurrentVersion();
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
    private const long MaxUpdateZipBytes = 350L * 1024 * 1024;

    public static string GetCurrentVersion()
    {
        var assembly = Assembly.GetExecutingAssembly();
        var display = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(display)) return display.Split('+')[0];
        var ver = assembly.GetName().Version;
        if (ver == null) return "1.6.2";
        return $"{ver.Major}.{ver.Minor}.{Math.Max(0, ver.Build)}";
    }

    public static async Task<AppUpdateCheckResult> CheckForAppUpdateAsync(CancellationToken ct = default)
    {
        var result = new AppUpdateCheckResult { LocalVersion = GetCurrentVersion() };
        try
        {
            using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            reqCts.CancelAfter(TimeSpan.FromSeconds(12));
            var json = await NetworkHelpers.GetStringHttpsOnlyAsync(SharedClient, LatestReleaseApiUrl, reqCts.Token);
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
                    if (!name.Equals(ExpectedAssetName, StringComparison.OrdinalIgnoreCase))
                        continue;

                    result.ZipName = name;
                    result.ZipUrl = asset.TryGetProperty("browser_download_url", out var dEl) ? (dEl.GetString() ?? "") : "";
                    result.ZipSha256 = "";
                    if (asset.TryGetProperty("digest", out var digEl))
                    {
                        var dig = digEl.GetString() ?? "";
                        if (dig.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                            result.ZipSha256 = dig["sha256:".Length..].Trim();
                    }
                    break;
                }
            }

            result.HasUpdate = ZapretUpdaterService.IsNewerVersion(result.LocalVersion, result.LatestVersion);
            if (result.HasUpdate && string.IsNullOrWhiteSpace(result.ZipUrl))
                result.Error = "Релиз ещё не содержит ZapretHub-Portable.zip.";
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
                await NetworkHelpers.DownloadHttpsOnlyFileAsync(SharedClient, info.ZipUrl, tempZip, MaxUpdateZipBytes, dlCts.Token);
            }

            progress?.Report("Проверяю SHA-256...");
            var actualHash = SafeZip.ComputeSha256(tempZip);
            if (!actualHash.Equals(info.ZipSha256, StringComparison.OrdinalIgnoreCase))
            {
                TryDeleteFile(tempZip);
                return (false, $"Не совпал SHA-256! Ожидался {info.ZipSha256}, получен {actualHash}. Обновление отменено.");
            }

            progress?.Report("Распаковываю и проверяю структуру...");
            SafeZip.ExtractSafely(tempZip, tempExtract);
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

            var script = BuildApplyScript(pid, payloadRoot, targetDir, targetExe, tempExtract, scriptPath, info.LatestVersion);
            // UTF-8 with BOM so Windows PowerShell 5.1 handles non-ASCII paths cleanly
            FileIo.WriteAllTextAtomic(scriptPath, script, new UTF8Encoding(true));

            progress?.Report("Применяю обновление и перезапускаю ZapretHub...");
            var psi = new ProcessStartInfo("powershell.exe",
                $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            using var p = Process.Start(psi);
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
        string scriptPath,
        string newVersion)
    {
        static string Esc(string s) => s.Replace("'", "''");
        var pRoot = Esc(payloadRoot);
        var tDir = Esc(targetDir);
        var tExe = Esc(targetExe);
        var tmp = Esc(tempExtract);
        var self = Esc(scriptPath);
        var ver = Esc(newVersion);

        return $@"$ErrorActionPreference = 'SilentlyContinue'
$errors = New-Object System.Collections.Generic.List[string]
function Copy-Retry([string]$from, [string]$to) {{
    for ($a = 0; $a -lt 8; $a++) {{
        try {{
            Copy-Item -LiteralPath $from -Destination $to -Force -ErrorAction Stop
            return $true
        }} catch {{
            if ($a -eq 7) {{ $errors.Add(""$to : $($_.Exception.Message)"") }}
            Start-Sleep -Milliseconds 500
        }}
    }}
    return $false
}}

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
if (Test-Path $newExe) {{ [void](Copy-Retry $newExe (Join-Path $dst 'ZapretHub.exe')) }}
$newReadme = Join-Path $src 'README.txt'
if (Test-Path $newReadme) {{ [void](Copy-Retry $newReadme (Join-Path $dst 'README.txt')) }}

# 2. Update companion extension & tor folders
foreach ($sub in @('extensions','tor')) {{
    $srcSub = Join-Path $src $sub
    if (Test-Path $srcSub) {{
        $dstSub = Join-Path $dst $sub
        New-Item -ItemType Directory -Force -Path $dstSub | Out-Null
        Get-ChildItem -Path $srcSub -File -Recurse | ForEach-Object {{
            $rel = $_.FullName.Substring($srcSub.Length).TrimStart('\')
            $target = Join-Path $dstSub $rel
            $parent = Split-Path -Parent $target
            if (-not (Test-Path $parent)) {{ New-Item -ItemType Directory -Force -Path $parent | Out-Null }}
            [void](Copy-Retry $_.FullName $target)
        }}
    }}
}}

# 2b. Update embedded core binaries (usque / wintun / psiphon, never touching data\)
$srcCore = Join-Path $src 'core'
if (Test-Path $srcCore) {{
    $dstCore = Join-Path $dst 'core'
    New-Item -ItemType Directory -Force -Path $dstCore | Out-Null
    Get-ChildItem -Path $srcCore -File | ForEach-Object {{
        [void](Copy-Retry $_.FullName (Join-Path $dstCore $_.Name))
    }}
}}

# 3. Update zapret base files while preserving user data, lists, ACTIVE fakes, and flags
$srcZap = Join-Path $src 'zapret'
$dstZap = Join-Path $dst 'zapret'
if ((Test-Path $srcZap) -and (Test-Path $dstZap)) {{
    Get-ChildItem -Path $srcZap -Filter '*.bat' -File | ForEach-Object {{
        [void](Copy-Retry $_.FullName (Join-Path $dstZap $_.Name))
    }}
    $srcBin = Join-Path $srcZap 'bin'
    $dstBin = Join-Path $dstZap 'bin'
    if (Test-Path $srcBin) {{
        New-Item -ItemType Directory -Force -Path $dstBin | Out-Null
        Get-ChildItem -Path $srcBin -File | Where-Object {{ $_.Name -notlike 'ACTIVE_*' }} | ForEach-Object {{
            [void](Copy-Retry $_.FullName (Join-Path $dstBin $_.Name))
        }}
    }}
    $srcLua = Join-Path $srcZap 'lua'
    if (Test-Path $srcLua) {{
        $dstLua = Join-Path $dstZap 'lua'
        New-Item -ItemType Directory -Force -Path $dstLua | Out-Null
        Get-ChildItem -Path $srcLua -File -Recurse | ForEach-Object {{
            $rel = $_.FullName.Substring($srcLua.Length).TrimStart('\')
            $target = Join-Path $dstLua $rel
            $parent = Split-Path -Parent $target
            if (-not (Test-Path $parent)) {{ New-Item -ItemType Directory -Force -Path $parent | Out-Null }}
            [void](Copy-Retry $_.FullName $target)
        }}
    }}
    $srcLists = Join-Path $srcZap 'lists'
    $dstLists = Join-Path $dstZap 'lists'
    if (Test-Path $srcLists) {{
        New-Item -ItemType Directory -Force -Path $dstLists | Out-Null
        foreach ($ln in @('list-general.txt','list-exclude.txt','list-google.txt','ipset-exclude.txt','ipset-game-eu.txt')) {{
            $lf = Join-Path $srcLists $ln
            if (Test-Path $lf) {{ [void](Copy-Retry $lf (Join-Path $dstLists $ln)) }}
        }}
    }}
    $srcTest = Join-Path $srcZap 'utils\test zapret.ps1'
    if (Test-Path $srcTest) {{
        $dstUtils = Join-Path $dstZap 'utils'
        New-Item -ItemType Directory -Force -Path $dstUtils | Out-Null
        [void](Copy-Retry $srcTest (Join-Path $dstUtils 'test zapret.ps1'))
    }}
}}

if ($errors.Count -gt 0) {{
    $errors | Set-Content -LiteralPath (Join-Path $env:TEMP 'ZapretHub_update_error.log') -Encoding UTF8
    Add-Type -AssemblyName PresentationFramework
    [System.Windows.MessageBox]::Show('Обновление прервано. Возможна частичная замена файлов. Переустановите программу из проверенного архива. Журнал: %TEMP%\ZapretHub_update_error.log', 'ZapretHub')
    exit 1
}}

# 4. Update .installed marker & Add/Remove Programs DisplayVersion when installed
$marker = Join-Path $dst '.installed'
if (Test-Path $marker) {{
    Set-Content -Path $marker -Value ""installed={ver}"" -Encoding UTF8 -ErrorAction SilentlyContinue
    $uninstKey = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\ZapretHub'
    if (Test-Path $uninstKey) {{
        Set-ItemProperty -Path $uninstKey -Name 'DisplayVersion' -Value '{ver}' -ErrorAction SilentlyContinue
    }}
}}

# 5. Relaunch updated ZapretHub
$exe = '{tExe}'
if (Test-Path $exe) {{
    Start-Process -FilePath $exe -WorkingDirectory $dst
}}

# 6. Cleanup temp files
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

    private static readonly HttpClient SharedClient = CreateSharedClient();

    private static HttpClient CreateSharedClient()
    {
        var handler = new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(2), ConnectTimeout = TimeSpan.FromSeconds(6) };
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"{NetworkHelpers.DefaultUserAgent} (+https://github.com/ALEHANDROid/ZapretHub)");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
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
