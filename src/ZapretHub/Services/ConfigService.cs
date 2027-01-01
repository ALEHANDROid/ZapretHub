using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ZapretHub.Models;

namespace ZapretHub.Services;

public static partial class ConfigService
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    [GeneratedRegex(@"\d+")]
    private static partial Regex DigitsRegex();

    public static string AppBaseDir => Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);

    public static string EmbeddedZapretDir => Path.Combine(AppBaseDir, "zapret");

    // The Windows service needs a stable path even if the single-file launcher moves.
    public static string ManagedZapretDir => Path.Combine(InstallService.DefaultInstallDir, "zapret");

    public static string EmbeddedSingBoxPath => Path.Combine(AppBaseDir, "core", "sing-box.exe");

    public static string EmbeddedPsiphonPath => Path.Combine(AppBaseDir, "core", "psiphon3.exe");

    public static string EmbeddedPsiphonCorePath => Path.Combine(AppBaseDir, "core", "psiphon-tunnel-core.exe");

    public static string EmbeddedPsiphonCoreI686Path => Path.Combine(AppBaseDir, "core", "psiphon-tunnel-core-i686.exe");

    public static string EmbeddedUsquePath => Path.Combine(AppBaseDir, "core", "usque.exe");

    public static string EmbeddedWintunPath => Path.Combine(AppBaseDir, "core", "wintun.dll");

    public static bool IsInstalledMode => InstallService.IsInstalled;

    public static bool HasZapretCore(string? directory) =>
        !string.IsNullOrWhiteSpace(directory) && Path.IsPathFullyQualified(directory) &&
        File.Exists(Path.Combine(directory, "bin", "winws2.exe"));

    // An interrupted manual extraction may leave only the executable. Keep the
    // directory available to the advanced editor but don't try to run it.
    internal static bool CanStartZapret(string directory)
    {
        if (!HasZapretCore(directory) ||
            !File.Exists(Path.Combine(directory, "bin", "WinDivert64.sys")) ||
            !File.Exists(Path.Combine(directory, "bin", "WinDivert.dll"))) return false;
        try { return Directory.EnumerateFiles(directory, "general*.bat").Any(); }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    public static bool IsPortableMode => !IsInstalledMode && HasZapretCore(EmbeddedZapretDir);

    public static string AppDataDir
    {
        get
        {
            if (IsPortableMode)
            {
                var portableData = Path.Combine(AppBaseDir, "data");
                try
                {
                    Directory.CreateDirectory(portableData);
                    return portableData;
                }
                catch { }
            }
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ZapretHub");
        }
    }

    public static string SettingsPath => Path.Combine(AppDataDir, "settings.json");

    public static HubSettings Load()
    {
        HubSettings settings = new();
        try
        {
            if (File.Exists(SettingsPath))
            {
                var json = File.ReadAllText(SettingsPath, Encoding.UTF8);
                var loaded = JsonSerializer.Deserialize<HubSettings>(json);
                if (loaded != null) settings = loaded;
            }
        }
        catch { }

        // A JSON null bypasses the non-null default initializers in HubSettings.
        settings.ProxyDomains ??= [];
        settings.GeoBypassDomains ??= [];
        settings.GameTunnelExtraCidrs ??= [];
        settings.ZapretDir = DetectZapretDir(settings.ZapretDir ?? "");
        settings.ProxyCorePath = DetectProxyCorePath(settings.ProxyCorePath);
        settings.PsiphonPath = DetectPsiphonPath(settings.PsiphonPath);
        return settings;
    }

    public static void Save(HubSettings settings)
    {
        Directory.CreateDirectory(AppDataDir);
        var json = JsonSerializer.Serialize(settings, JsonOpts);
        FileIo.WriteAllTextAtomic(SettingsPath, json, Utf8NoBom);
    }

    public static string DetectZapretDir(string preferred)
    {
        // 1. Embedded portable core next to ZapretHub.exe always has highest priority
        if (HasZapretCore(EmbeddedZapretDir))
            return EmbeddedZapretDir;

        // 2. Saved user path if valid
        if (HasZapretCore(preferred))
            return preferred;

        if (HasZapretCore(ManagedZapretDir))
            return ManagedZapretDir;

        // 3. Existing external zapret-discord-youtube-* folder on C:\ (natural version sort: 1.10 > 1.9)
        try
        {
            var candidates = Directory.GetDirectories(@"C:\", "zapret-discord-youtube-*")
                .Where(d => File.Exists(Path.Combine(d, "bin", "winws2.exe")))
                .OrderByDescending(d => DigitsRegex().Replace(Path.GetFileName(d), m => m.Value.PadLeft(8, '0')), StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (candidates.Count > 0) return candidates[0];
        }
        catch { }

        // A standalone EXE has no core yet. Never resolve a missing or stale path
        // against the launcher's working directory, including during offline setup.
        return EmbeddedZapretDir;
    }

    public static string DetectProxyCorePath(string preferred)
    {
        if (File.Exists(EmbeddedSingBoxPath))
            return EmbeddedSingBoxPath;

        if (!string.IsNullOrWhiteSpace(preferred) && File.Exists(preferred))
            return preferred;

        return "";
    }

    public static string DetectPsiphonPath(string preferred)
    {
        if (File.Exists(EmbeddedPsiphonPath))
            return EmbeddedPsiphonPath;

        if (!string.IsNullOrWhiteSpace(preferred) && File.Exists(preferred))
            return preferred;

        return "";
    }
}
