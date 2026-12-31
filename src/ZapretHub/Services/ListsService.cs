using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace ZapretHub.Services;

public static class ListsService
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly object IpsetCacheLock = new();
    private static string _cachedIpsetPath = "";
    private static DateTime _cachedIpsetMtime;
    private static long _cachedIpsetLen = -1;
    private static (string Mode, int LineCount) _cachedIpsetResult = ("missing", 0);

    public static readonly string[] EditableFiles =
    {
        @"lists\list-general-user.txt",
        @"lists\list-exclude.txt",
        @"lists\list-exclude-user.txt",
        @"lists\list-google.txt",
        @"lists\ipset-exclude-user.txt",
        @"utils\targets.txt"
    };

    public static (string Mode, int LineCount) GetIpsetStatus(string zapretDir)
    {
        var path = Path.Combine(zapretDir, "lists", "ipset-all.txt");
        if (!File.Exists(path)) return ("missing", 0);

        var fi = new FileInfo(path);
        lock (IpsetCacheLock)
        {
            if (_cachedIpsetPath.Equals(path, StringComparison.OrdinalIgnoreCase) &&
                _cachedIpsetMtime == fi.LastWriteTimeUtc &&
                _cachedIpsetLen == fi.Length)
            {
                return _cachedIpsetResult;
            }
        }

        (string Mode, int LineCount) res;
        if (fi.Length == 0)
        {
            res = ("any", 0);
        }
        else if (fi.Length < 1024)
        {
            var raw = File.ReadAllText(path, Encoding.UTF8).Trim();
            if (raw.Length == 0) res = ("any", 0);
            else if (raw.Equals("203.0.113.113/32", StringComparison.Ordinal)) res = ("none", 1);
            else
            {
                int count = 0;
                foreach (var line in raw.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
                    if (!string.IsNullOrWhiteSpace(line)) count++;
                res = ("loaded", count);
            }
        }
        else
        {
            int count = 0;
            foreach (var line in File.ReadLines(path, Encoding.UTF8))
                if (!string.IsNullOrWhiteSpace(line)) count++;
            res = ("loaded", count);
        }

        lock (IpsetCacheLock)
        {
            _cachedIpsetPath = path;
            _cachedIpsetMtime = fi.LastWriteTimeUtc;
            _cachedIpsetLen = fi.Length;
            _cachedIpsetResult = res;
        }
        return res;
    }

    public static void SetIpsetMode(string zapretDir, string targetMode)
    {
        var listFile = Path.Combine(zapretDir, "lists", "ipset-all.txt");
        var backupFile = listFile + ".backup";
        var (current, _) = GetIpsetStatus(zapretDir);

        ZapretServiceManager.BackupFileOnce(zapretDir, listFile);

        if (targetMode == "none")
        {
            if (current == "loaded")
                File.Move(listFile, backupFile, overwrite: true);
            FileIo.WriteAllTextAtomic(listFile, "203.0.113.113/32\r\n", Utf8NoBom);
        }
        else if (targetMode == "any")
        {
            if (current == "loaded")
                File.Move(listFile, backupFile, overwrite: true);
            FileIo.WriteAllTextAtomic(listFile, "", Utf8NoBom);
        }
        else if (targetMode == "loaded")
        {
            if (current == "loaded") return;
            if (!File.Exists(backupFile))
                throw new FileNotFoundException("Нет файла lists\\ipset-all.txt.backup для восстановления списка loaded.");
            File.Move(backupFile, listFile, overwrite: true);
        }
        else
        {
            throw new ArgumentException($"Неизвестный режим ipset: {targetMode}");
        }
    }

    public static (int Total, int IPv4, int IPv6, int Invalid) ValidateIpset(string zapretDir)
    {
        var path = Path.Combine(zapretDir, "lists", "ipset-all.txt");
        if (!File.Exists(path)) return (0, 0, 0, 0);

        int v4 = 0, v6 = 0, bad = 0;
        foreach (var raw in File.ReadLines(path, Encoding.UTF8))
        {
            var l = raw.Trim();
            if (string.IsNullOrEmpty(l)) continue;
            if (IsValidCidr(l, out var isV6))
            {
                if (isV6) v6++; else v4++;
            }
            else bad++;
        }
        return (v4 + v6 + bad, v4, v6, bad);
    }

    public static bool IsValidCidr(string cidr, out bool isV6)
    {
        isV6 = false;
        var parts = cidr.Trim().Split('/');
        if (parts.Length != 2) return false;
        if (!IPAddress.TryParse(parts[0], out var ip)) return false;
        if (!int.TryParse(parts[1], out var prefix)) return false;
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            isV6 = false;
            return prefix >= 0 && prefix <= 32;
        }
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            isV6 = true;
            return prefix >= 0 && prefix <= 128;
        }
        return false;
    }

    public static string? FindIpInIpset(string zapretDir, string ipInput)
    {
        if (!IPAddress.TryParse(ipInput.Trim(), out var target)) return "Некорректный IP-адрес.";
        var path = Path.Combine(zapretDir, "lists", "ipset-all.txt");
        if (!File.Exists(path)) return "Файл ipset-all.txt не найден.";

        var (mode, _) = GetIpsetStatus(zapretDir);
        if (mode == "any") return "Режим any — совпадают ВСЕ внешние IP (кроме ipset-exclude*.txt).";
        if (mode == "none") return "Режим none — совпадает только заглушка 203.0.113.113/32.";

        var tBytes = target.GetAddressBytes();
        foreach (var raw in File.ReadLines(path, Encoding.UTF8))
        {
            var line = raw.Trim();
            if (string.IsNullOrEmpty(line)) continue;
            var slash = line.IndexOf('/');
            if (slash < 0) continue;
            if (!IPAddress.TryParse(line[..slash], out var net)) continue;
            if (net.AddressFamily != target.AddressFamily) continue;
            if (!int.TryParse(line[(slash + 1)..], out var prefix)) continue;
            if (BytesMatchPrefix(tBytes, net.GetAddressBytes(), prefix))
                return $"НАЙДЕН в подсети: {line}";
        }
        return "НЕ найден в ipset-all.txt.";
    }

    private static bool BytesMatchPrefix(byte[] ip, byte[] net, int prefix)
    {
        if (ip.Length != net.Length || prefix < 0 || prefix > ip.Length * 8) return false;
        var fullBytes = prefix / 8;
        var remBits = prefix % 8;
        for (int i = 0; i < fullBytes; i++)
            if (ip[i] != net[i]) return false;
        if (remBits > 0)
        {
            var mask = (byte)(0xFF << (8 - remBits));
            if ((ip[fullBytes] & mask) != (net[fullBytes] & mask)) return false;
        }
        return true;
    }

    public static void AddCidrToIpset(string zapretDir, string cidr)
    {
        cidr = cidr.Trim();
        if (!IsValidCidr(cidr, out _))
            throw new ArgumentException($"Некорректный CIDR: {cidr}");
        var (mode, _) = GetIpsetStatus(zapretDir);
        if (mode != "loaded")
            throw new InvalidOperationException("Сначала переключите IPSet Filter в режим loaded.");

        AppendUniqueLine(zapretDir, Path.Combine(zapretDir, "lists", "ipset-all.txt"), cidr);
    }

    public static void AddCidrToIpsetBackup(string zapretDir, string cidr)
    {
        cidr = cidr.Trim();
        if (!IsValidCidr(cidr, out _)) return;
        var path = Path.Combine(zapretDir, "lists", "ipset-all.txt.backup");
        if (!File.Exists(path)) return;
        AppendUniqueLine(zapretDir, path, cidr);
    }

    public static void AddCidrToIpsetExcludeUser(string zapretDir, string cidr)
    {
        cidr = cidr.Trim();
        if (!IsValidCidr(cidr, out _))
            throw new ArgumentException($"Некорректный CIDR: {cidr}");

        AppendUniqueLine(zapretDir, Path.Combine(zapretDir, "lists", "ipset-exclude-user.txt"), cidr);
    }

    private static void AppendUniqueLine(string zapretDir, string path, string value)
    {
        var existing = File.Exists(path)
            ? File.ReadLines(path, Encoding.UTF8).Select(l => l.Trim()).Where(l => !string.IsNullOrEmpty(l)).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!existing.Add(value)) return;

        var needsLeadingNewline = false;
        if (File.Exists(path))
        {
            ZapretServiceManager.BackupFileOnce(zapretDir, path);
            var fi = new FileInfo(path);
            if (fi.Length > 0)
            {
                using var fs = File.OpenRead(path);
                fs.Seek(-1, SeekOrigin.End);
                needsLeadingNewline = fs.ReadByte() != '\n';
            }
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.AppendAllText(path, (needsLeadingNewline ? "\r\n" : "") + value + "\r\n", Utf8NoBom);
    }

    public static bool IsCidrExcluded(string zapretDir, string cidr)
    {
        cidr = cidr.Trim();
        foreach (var file in new[] { "ipset-exclude.txt", "ipset-exclude-user.txt" })
        {
            var path = Path.Combine(zapretDir, "lists", file);
            if (!File.Exists(path)) continue;
            if (File.ReadLines(path, Encoding.UTF8).Any(l => l.Trim().Equals(cidr, StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        return false;
    }

    public static string ReadRelativeFile(string zapretDir, string relPath)
    {
        if (string.IsNullOrWhiteSpace(zapretDir)) return "";
        var full = ResolveListPath(zapretDir, relPath);
        return File.Exists(full) ? File.ReadAllText(full, Encoding.UTF8) : "";
    }

    private static string ResolveListPath(string zapretDir, string relPath)
    {
        if (string.IsNullOrWhiteSpace(zapretDir) || !Path.IsPathFullyQualified(zapretDir))
            throw new InvalidOperationException("Сначала выберите папку zapret2.");
        if (string.IsNullOrWhiteSpace(relPath) || Path.IsPathRooted(relPath))
            throw new ArgumentException($"Недопустимый относительный путь: {relPath}");
        var full = Path.GetFullPath(Path.Combine(zapretDir, relPath));
        if (!FileIo.IsPathInsideDirectory(full, zapretDir))
            throw new ArgumentException($"Недопустимый относительный путь: {relPath}");
        return full;
    }

    public static void SaveRelativeFile(string zapretDir, string relPath, string content)
    {
        var full = ResolveListPath(zapretDir, relPath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        ZapretServiceManager.BackupFileOnce(zapretDir, full);
        var normalized = content.Replace("\r\n", "\n").Replace("\n", "\r\n");
        if (!normalized.EndsWith("\r\n")) normalized += "\r\n";
        FileIo.WriteAllTextAtomic(full, normalized, Utf8NoBom);
    }

    public static List<string> FindHostlistOverlaps(string zapretDir)
    {
        var gen = ReadDomainSet(Path.Combine(zapretDir, "lists", "list-general.txt"))
            .Union(ReadDomainSet(Path.Combine(zapretDir, "lists", "list-general-user.txt")), StringComparer.OrdinalIgnoreCase);
        var exc = ReadDomainSet(Path.Combine(zapretDir, "lists", "list-exclude.txt"))
            .Union(ReadDomainSet(Path.Combine(zapretDir, "lists", "list-exclude-user.txt")), StringComparer.OrdinalIgnoreCase)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return gen.Where(d => exc.Contains(d) && !d.Equals("domain.example.abc", StringComparison.OrdinalIgnoreCase))
            .OrderBy(d => d, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static int FixHostlistOverlaps(string zapretDir)
    {
        var overlaps = FindHostlistOverlaps(zapretDir).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (overlaps.Count == 0) return 0;

        int removed = 0;
        foreach (var rel in new[] { @"lists\list-exclude.txt", @"lists\list-exclude-user.txt" })
        {
            var full = Path.Combine(zapretDir, rel);
            if (!File.Exists(full)) continue;
            var lines = File.ReadAllLines(full, Encoding.UTF8);
            var filtered = lines.Where(l => !overlaps.Contains(l.Trim().TrimStart('^'))).ToArray();
            if (filtered.Length != lines.Length)
            {
                removed += lines.Length - filtered.Length;
                ZapretServiceManager.BackupFileOnce(zapretDir, full);
                FileIo.WriteAllTextAtomic(full, string.Join("\r\n", filtered) + "\r\n", Utf8NoBom);
            }
        }
        return removed;
    }

    public static void AddDomainToGeneralUser(string zapretDir, string domain)
    {
        AddDomainToListFile(zapretDir, "list-general-user.txt", domain);
    }

    public static void AddDomainToExcludeUser(string zapretDir, string domain)
    {
        AddDomainToListFile(zapretDir, "list-exclude-user.txt", domain);
    }

    public static HashSet<string> GetExcludedDomains(string zapretDir)
    {
        var set = ReadDomainSet(Path.Combine(zapretDir, "lists", "list-exclude.txt"));
        set.UnionWith(ReadDomainSet(Path.Combine(zapretDir, "lists", "list-exclude-user.txt")));
        return set;
    }

    public static HashSet<string> GetExcludedCidrs(string zapretDir)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in new[] { "ipset-exclude.txt", "ipset-exclude-user.txt" })
        {
            var path = Path.Combine(zapretDir, "lists", file);
            if (!File.Exists(path)) continue;
            foreach (var line in File.ReadLines(path, Encoding.UTF8))
            {
                var trimmed = line.Trim();
                if (!string.IsNullOrEmpty(trimmed)) set.Add(trimmed);
            }
        }
        return set;
    }

    public static bool IsDomainExcluded(string zapretDir, string domain)
        => GetExcludedDomains(zapretDir).Contains(domain.Trim().ToLowerInvariant());

    private static void AddDomainToListFile(string zapretDir, string fileName, string domain)
    {
        var cleaned = NetworkHelpers.NormalizeDomains(new[] { domain }, excludeRussian: false).FirstOrDefault();
        if (string.IsNullOrWhiteSpace(cleaned) || cleaned.Contains('\r') || cleaned.Contains('\n') || cleaned.Contains('#'))
            throw new ArgumentException($"Некорректный домен: {domain}");

        var full = Path.Combine(zapretDir, "lists", fileName);
        var set = ReadDomainSet(full);
        if (set.Contains(cleaned)) return;

        AppendUniqueLine(zapretDir, full, cleaned);
    }

    public static List<(string Key, string Url)> LoadTargets(string zapretDir)
    {
        var path = Path.Combine(zapretDir, "utils", "targets.txt");
        var list = new List<(string, string)>();
        if (!File.Exists(path)) return list;

        foreach (var raw in File.ReadLines(path, Encoding.UTF8))
        {
            var m = Regex.Match(raw, @"^\s*(\w+)\s*=\s*""(.+)""\s*$");
            if (!m.Success) continue;
            var key = m.Groups[1].Value;
            var val = m.Groups[2].Value;
            if (val.StartsWith("PING:", StringComparison.OrdinalIgnoreCase)) continue;
            list.Add((key, val));
        }
        return list;
    }

    private static HashSet<string> ReadDomainSet(string path)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(path)) return set;
        foreach (var raw in File.ReadLines(path, Encoding.UTF8))
        {
            var l = raw.Trim();
            if (string.IsNullOrEmpty(l) || l.StartsWith('#')) continue;
            set.Add(l.TrimStart('^'));
        }
        return set;
    }
}
