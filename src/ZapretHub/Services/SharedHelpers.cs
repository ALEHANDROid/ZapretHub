using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ZapretHub.Services;

public static partial class FileIo
{
    public static void WriteAllTextAtomic(string path, string contents, Encoding encoding)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = path + ".tmp." + Guid.NewGuid().ToString("N")[..8];
        try
        {
            File.WriteAllText(tmp, contents, encoding);
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    public static void WriteAllBytesAtomic(string path, byte[] bytes)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = path + ".tmp." + Guid.NewGuid().ToString("N")[..8];
        try
        {
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    public static bool IsPathInsideDirectory(string fullPath, string baseDirectory)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || string.IsNullOrWhiteSpace(baseDirectory))
            return false;
        var full = Path.GetFullPath(fullPath);
        var normBase = Path.GetFullPath(baseDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                       + Path.DirectorySeparatorChar;
        return full.StartsWith(normBase, StringComparison.OrdinalIgnoreCase);
    }

    public static void KillAndDispose(ref Process? proc, int waitMs = 2000)
    {
        var p = proc;
        proc = null;
        if (p == null) return;
        try
        {
            if (!p.HasExited)
            {
                p.Kill(entireProcessTree: true);
                p.WaitForExit(waitMs);
            }
        }
        catch { }
        finally
        {
            try { p.Dispose(); } catch { }
        }
    }
}

public static class ProcessRunner
{
    public sealed record Result(int ExitCode, string StdOut, string StdErr, bool TimedOut);

    public static async Task<Result> RunAsync(
        string exe,
        IEnumerable<string> args,
        int timeoutMs = 15000,
        string? stdinContent = null,
        CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = stdinContent != null,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        return await ExecuteCoreAsync(psi, timeoutMs, stdinContent, ct).ConfigureAwait(false);
    }

    public static async Task<Result> RunRawArgsAsync(
        string exe,
        string arguments,
        int timeoutMs = 15000,
        CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo(exe, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        return await ExecuteCoreAsync(psi, timeoutMs, null, ct).ConfigureAwait(false);
    }

    private static async Task<Result> ExecuteCoreAsync(
        ProcessStartInfo psi,
        int timeoutMs,
        string? stdinContent,
        CancellationToken ct)
    {
        using var proc = Process.Start(psi);
        if (proc == null)
            return new Result(-1, "", $"Не удалось запустить {psi.FileName}", false);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeoutMs);

        var outTask = proc.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var errTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);

        if (stdinContent != null)
        {
            try
            {
                await proc.StandardInput.WriteAsync(stdinContent.AsMemory(), timeoutCts.Token).ConfigureAwait(false);
                await proc.StandardInput.FlushAsync(timeoutCts.Token).ConfigureAwait(false);
                proc.StandardInput.Close();
            }
            catch { }
        }

        bool timedOut = false;
        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            timedOut = !ct.IsCancellationRequested;
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            try { proc.WaitForExit(1500); } catch { }
            if (ct.IsCancellationRequested)
            {
                await SafeObserveAsync(outTask, errTask).ConfigureAwait(false);
                throw;
            }
        }

        var stdout = await SafeReadAsync(outTask).ConfigureAwait(false);
        var stderr = await SafeReadAsync(errTask).ConfigureAwait(false);
        var exitCode = -1;
        try { exitCode = proc.HasExited ? proc.ExitCode : -1; } catch { }
        return new Result(exitCode, stdout.Trim(), stderr.Trim(), timedOut);
    }

    private static async Task<string> SafeReadAsync(Task<string> task)
    {
        try
        {
            using var cts = new CancellationTokenSource(2000);
            return await task.WaitAsync(cts.Token).ConfigureAwait(false);
        }
        catch { return ""; }
    }

    private static async Task SafeObserveAsync(Task<string> t1, Task<string> t2)
    {
        try { await Task.WhenAll(t1, t2).WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false); } catch { }
    }

    /// <summary>
    /// Escapes a command-line string for nested embedding inside sc.exe binPath= "..."
    /// following Windows CommandLineToArgvW backslash-before-quote rules.
    /// </summary>
    public static string EscapeForScBinPath(string value)
    {
        var sb = new StringBuilder(value.Length + 16);
        int backslashes = 0;
        foreach (var ch in value)
        {
            if (ch == '\\')
            {
                backslashes++;
                sb.Append('\\');
            }
            else if (ch == '"')
            {
                sb.Append('\\', backslashes + 1);
                sb.Append('"');
                backslashes = 0;
            }
            else
            {
                backslashes = 0;
                sb.Append(ch);
            }
        }
        if (backslashes > 0) sb.Append('\\', backslashes);
        return sb.ToString();
    }
}

public static class WinInetHelper
{
    private const int INTERNET_OPTION_SETTINGS_CHANGED = 39;
    private const int INTERNET_OPTION_REFRESH = 37;

    [DllImport("wininet.dll", SetLastError = true)]
    private static extern bool InternetSetOptionW(IntPtr hInternet, int dwOption, IntPtr lpBuffer, int dwBufferLength);

    public static void NotifySettingsChanged()
    {
        try
        {
            InternetSetOptionW(IntPtr.Zero, INTERNET_OPTION_SETTINGS_CHANGED, IntPtr.Zero, 0);
            InternetSetOptionW(IntPtr.Zero, INTERNET_OPTION_REFRESH, IntPtr.Zero, 0);
        }
        catch { }
    }
}

public static partial class NetworkHelpers
{
    [GeneratedRegex(@"^(?:[a-z0-9](?:[a-z0-9-]*[a-z0-9])?\.)+(?:[a-z]{2,}|xn--[a-z0-9-]{2,})\z", RegexOptions.IgnoreCase)]
    private static partial Regex SafeDomainRegex();

    public static string AppVersionString
    {
        get
        {
            var ver = Assembly.GetExecutingAssembly().GetName().Version;
            return ver == null ? "0.0.0" : $"{ver.Major}.{ver.Minor}.{Math.Max(0, ver.Build)}";
        }
    }

    public static string DefaultUserAgent => $"ZapretHub/{AppVersionString}";

    public static string[] NormalizeDomains(IEnumerable<string?>? domains, bool excludeRussian = true)
    {
        if (domains == null) return Array.Empty<string>();
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in domains)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var d = raw.Trim().ToLowerInvariant();
            if (d.StartsWith("http://", StringComparison.Ordinal)) d = d[7..];
            else if (d.StartsWith("https://", StringComparison.Ordinal)) d = d[8..];
            var end = d.AsSpan().IndexOfAny('/', '?', '#');
            if (end >= 0) d = d[..end];
            if (d.Contains('@')) continue;
            var colon = d.IndexOf(':');
            if (colon >= 0) d = d[..colon];
            if (d.StartsWith("*.", StringComparison.Ordinal)) d = d[2..];
            d = d.Trim('.');
            if (string.IsNullOrEmpty(d)) continue;
            if (excludeRussian && (d.EndsWith(".ru", StringComparison.Ordinal) ||
                                   d.EndsWith(".su", StringComparison.Ordinal) ||
                                   d.EndsWith(".рф", StringComparison.Ordinal) ||
                                   d.EndsWith(".xn--p1ai", StringComparison.Ordinal)))
                continue;
            if (!SafeDomainRegex().IsMatch(d)) continue;
            if (seen.Add(d)) list.Add(d);
        }
        return list.ToArray();
    }

    public static async Task<bool> CanConnectLoopbackAsync(int port, int timeoutMs, CancellationToken ct = default)
    {
        if (port is < 1 or > 65535) return false;
        try
        {
            using var tcp = new TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeoutMs);
            await tcp.ConnectAsync(IPAddress.Loopback, port, cts.Token);
            return tcp.Connected;
        }
        catch { return false; }
    }

    public static int PickFreePort(int preferred, int avoid = -1)
    {
        if (preferred is >= 1024 and <= 65535 && preferred != avoid && IsPortAvailable(preferred))
            return preferred;
        for (int attempt = 0; attempt < 5; attempt++)
        {
            using var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            var port = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            if (port != avoid) return port;
        }
        return preferred == avoid ? preferred + 2 : preferred;
    }

    public static bool IsPortAvailable(int port)
    {
        try
        {
            using var l = new TcpListener(IPAddress.Loopback, port);
            l.Start();
            l.Stop();
            return true;
        }
        catch { return false; }
    }

    public static async Task<string> GetStringHttpsOnlyAsync(HttpClient client, string url, CancellationToken ct, int maxRedirects = 5)
    {
        var current = url;
        for (int i = 0; i <= maxRedirects; i++)
        {
            if (!Uri.TryCreate(current, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
                throw new InvalidOperationException($"Отказано: ожидается HTTPS-ссылка ({current}).");
            using var resp = await client.GetAsync(uri, HttpCompletionOption.ResponseContentRead, ct);
            if (resp.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                var loc = resp.Headers.Location ?? throw new InvalidOperationException("Редирект без заголовка Location.");
                current = loc.IsAbsoluteUri ? loc.ToString() : new Uri(uri, loc).ToString();
                continue;
            }
            resp.EnsureSuccessStatusCode();
            return await resp.Content.ReadAsStringAsync(ct);
        }
        throw new InvalidOperationException("Превышено число редиректов.");
    }

    public static async Task DownloadHttpsOnlyFileAsync(HttpClient client, string url, string destPath, long maxBytes, CancellationToken ct, int maxRedirects = 5)
    {
        var current = url;
        for (int i = 0; i <= maxRedirects; i++)
        {
            if (!Uri.TryCreate(current, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
                throw new InvalidOperationException($"Отказано: ожидается HTTPS-ссылка ({current}).");
            using var resp = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
            if (resp.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                var loc = resp.Headers.Location ?? throw new InvalidOperationException("Редирект без заголовка Location.");
                current = loc.IsAbsoluteUri ? loc.ToString() : new Uri(uri, loc).ToString();
                continue;
            }
            resp.EnsureSuccessStatusCode();
            if (resp.Content.Headers.ContentLength is long len && len > maxBytes)
                throw new InvalidOperationException($"Файл превышает допустимый размер ({len / (1024 * 1024)} МБ).");

            var dir = Path.GetDirectoryName(Path.GetFullPath(destPath));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using var dst = File.Create(destPath);
            var buf = new byte[65536];
            long total = 0;
            int read;
            while ((read = await src.ReadAsync(buf, ct)) > 0)
            {
                total += read;
                if (total > maxBytes)
                    throw new InvalidOperationException("Превышен максимальный размер загружаемого файла.");
                await dst.WriteAsync(buf.AsMemory(0, read), ct);
            }
            return;
        }
        throw new InvalidOperationException("Превышено число редиректов.");
    }

    public static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}

public static class SafeZip
{
    public const long MaxArchiveExtractBytes = 600L * 1024 * 1024;

    public static string ComputeSha256(string filePath)
    {
        using var sha = SHA256.Create();
        using var fs = File.OpenRead(filePath);
        return Convert.ToHexString(sha.ComputeHash(fs));
    }

    public static void ExtractSafely(string zipPath, string destinationDir, long maxTotalBytes = MaxArchiveExtractBytes)
    {
        var fullDest = Path.GetFullPath(destinationDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        Directory.CreateDirectory(fullDest);
        long totalExtracted = 0;

        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            var relName = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
            var targetPath = Path.GetFullPath(Path.Combine(fullDest, relName));
            if (!targetPath.StartsWith(fullDest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Обнаружен небезопасный путь в архиве: {entry.FullName}");

            if (string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(targetPath);
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            using var src = entry.Open();
            using var dst = File.Create(targetPath);
            var buf = new byte[65536];
            int read;
            while ((read = src.Read(buf, 0, buf.Length)) > 0)
            {
                totalExtracted += read;
                if (totalExtracted > maxTotalBytes)
                    throw new InvalidDataException("Превышен допустимый объём распаковки архива.");
                dst.Write(buf, 0, read);
            }
        }
    }
}

public static class UsqueHelper
{
    // Fixed stripes serialize the same file without keeping paths or abandoned waiters alive.
    private static readonly SemaphoreSlim[] ConfigLocks =
        Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public static bool HasValidConfig(string configPath)
    {
        try
        {
            if (!File.Exists(configPath)) return false;
            var fi = new FileInfo(configPath);
            if (fi.Length < 50 || fi.Length > 1024 * 1024) return false;
            var json = File.ReadAllText(configPath, Encoding.UTF8);
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch { return false; }
    }

    public static async Task<(bool Ok, string Error)> EnsureRegisteredAsync(
        string usqueExe,
        string configPath,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        configPath = Path.GetFullPath(configPath);
        var hash = (uint)StringComparer.OrdinalIgnoreCase.GetHashCode(configPath);
        var gate = ConfigLocks[hash % ConfigLocks.Length];
        await gate.WaitAsync(ct);
        try
        {
            if (HasValidConfig(configPath)) return (true, "");

            var dir = Path.GetDirectoryName(configPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            try { if (File.Exists(configPath)) File.Delete(configPath); } catch { }

            var psi = new ProcessStartInfo(usqueExe)
            {
                WorkingDirectory = Path.GetDirectoryName(usqueExe)!,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(configPath);
            psi.ArgumentList.Add("register");
            psi.ArgumentList.Add("-a");

            using var proc = Process.Start(psi);
            if (proc == null) return (false, "не удалось запустить usque.exe");

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(25));

            var outTask = proc.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var errTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);

            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException)
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                try { proc.WaitForExit(1500); } catch { }
                try { await Task.WhenAll(outTask, errTask).WaitAsync(TimeSpan.FromMilliseconds(500)); } catch { }
                if (ct.IsCancellationRequested) throw;
                return (false, "таймаут регистрации (25 с)");
            }

            string stderr = "", stdout = "";
            try { stderr = (await errTask.WaitAsync(TimeSpan.FromSeconds(2))).Trim(); } catch { }
            try { stdout = (await outTask.WaitAsync(TimeSpan.FromSeconds(2))).Trim(); } catch { }

            if (proc.ExitCode == 0 && HasValidConfig(configPath))
                return (true, "");

            var errText = !string.IsNullOrEmpty(stderr) ? stderr : stdout;
            var lastLine = errText.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? $"exit {proc.ExitCode}";
            return (false, NetworkHelpers.Truncate(lastLine, 140));
        }
        finally
        {
            gate.Release();
        }
    }
}
