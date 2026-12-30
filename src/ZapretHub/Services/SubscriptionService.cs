using System.Diagnostics;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using ZapretHub.Models;

namespace ZapretHub.Services;

public sealed class SubscriptionNodeRow
{
    public string Protocol { get; set; } = "";
    public string Tag { get; set; } = "";
    public string Endpoint { get; set; } = "";
    public string Security { get; set; } = "";
    public string LatencyText { get; set; } = "—";
    public int SortMs { get; set; } = int.MaxValue;
    public bool Reachable { get; set; }
    public string RawUri { get; set; } = "";
}

public static class SubscriptionService
{
    private static readonly HttpClient SharedClient = CreateClient();

    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(5)
        };
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = 2 * 1024 * 1024 };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(NetworkHelpers.DefaultUserAgent);
        return client;
    }

    public static async Task<List<SubscriptionNodeRow>> LoadAndCheckAsync(string urlOrText, CancellationToken ct = default)
    {
        var raw = (urlOrText ?? "").Trim();
        if (string.IsNullOrEmpty(raw))
            throw new ArgumentException("Вставьте ссылку на подписку (https://...) или список узлов/Base64.");

        string content = raw;
        if (raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && !raw.Contains('\n'))
        {
            using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            reqCts.CancelAfter(TimeSpan.FromSeconds(15));
            content = (await NetworkHelpers.GetStringHttpsOnlyAsync(SharedClient, raw, reqCts.Token)).Trim();
        }

        var lines = DecodeSubscriptionLines(content);
        var parsed = new List<(ParsedProxyProfile Profile, string Raw)>();
        foreach (var line in lines)
        {
            try { parsed.Add((VpnHybridService.ParseProxyUri(line), line)); }
            catch { }
        }

        if (parsed.Count == 0)
            throw new InvalidOperationException("Не найдено поддерживаемых узлов (vless://, socks5://, http://).");

        var slice = parsed.Take(60).ToList();
        using var sem = new SemaphoreSlim(12);
        var tasks = slice.Select(async item =>
        {
            await sem.WaitAsync(ct);
            try { return await CheckNodeTcpAsync(item.Profile, item.Raw, ct); }
            finally { sem.Release(); }
        });

        var results = await Task.WhenAll(tasks);
        return results
            .OrderByDescending(r => r.Reachable)
            .ThenBy(r => r.SortMs)
            .ToList();
    }

    public static List<string> DecodeSubscriptionLines(string content)
    {
        var trimmed = (content ?? "").Trim().TrimStart('\uFEFF');
        if (!trimmed.Contains("://", StringComparison.Ordinal))
        {
            try
            {
                var b64 = trimmed.Replace("\r", "").Replace("\n", "").Replace(" ", "").Replace('-', '+').Replace('_', '/');
                var mod = b64.Length % 4;
                if (mod > 0) b64 += new string('=', 4 - mod);
                var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(b64)).TrimStart('\uFEFF');
                if (decoded.Contains("://", StringComparison.Ordinal)) trimmed = decoded;
            }
            catch { }
        }

        return trimmed
            .Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => l.Contains("://", StringComparison.Ordinal))
            .ToList();
    }

    private static async Task<SubscriptionNodeRow> CheckNodeTcpAsync(ParsedProxyProfile p, string raw, CancellationToken outerCt)
    {
        var row = new SubscriptionNodeRow
        {
            Protocol = p.Protocol.ToUpperInvariant(),
            Tag = p.Tag,
            Endpoint = $"{p.Host}:{p.Port}",
            Security = p.Security,
            RawUri = raw
        };

        var sw = Stopwatch.StartNew();
        try
        {
            using var tcp = new TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
            cts.CancelAfter(2500);
            await tcp.ConnectAsync(p.Host, p.Port, cts.Token);
            sw.Stop();
            row.Reachable = tcp.Connected;
            row.SortMs = (int)sw.ElapsedMilliseconds;
            row.LatencyText = $"{sw.ElapsedMilliseconds} мс";
        }
        catch
        {
            sw.Stop();
            row.Reachable = false;
            row.LatencyText = "недоступен";
        }

        return row;
    }
}
