using System.IO;
using System.Text;
using System.Text.Json;
using ZapretHub.Models;

namespace ZapretHub.Services;

public static class ConfigService
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public static string AppBaseDir => AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    public static string EmbeddedZapretDir => Path.Combine(AppBaseDir, "zapret");

    public static string EmbeddedSingBoxPath => Path.Combine(AppBaseDir, "core", "sing-box.exe");

    public static string EmbeddedPsiphonPath => Path.Combine(AppBaseDir, "core", "psiphon3.exe");

    public static string EmbeddedPsiphonCorePath => Path.Combine(AppBaseDir, "core", "psiphon-tunnel-core.exe");

    public static string EmbeddedPsiphonCoreI686Path => Path.Combine(AppBaseDir, "core", "psiphon-tunnel-core-i686.exe");

    public static string EmbeddedUsquePath => Path.Combine(AppBaseDir, "core", "usque.exe");

    public static bool IsInstalledMode => InstallService.IsInstalled;

    public static bool IsPortableMode => !IsInstalledMode && File.Exists(Path.Combine(EmbeddedZapretDir, "bin", "winws2.exe"));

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

        settings.ZapretDir = DetectZapretDir(settings.ZapretDir);
        settings.ProxyCorePath = DetectProxyCorePath(settings.ProxyCorePath);
        settings.PsiphonPath = DetectPsiphonPath(settings.PsiphonPath);
        return settings;
    }

    public static void Save(HubSettings settings)
    {
        Directory.CreateDirectory(AppDataDir);
        var json = JsonSerializer.Serialize(settings, JsonOpts);
        File.WriteAllText(SettingsPath, json, Utf8NoBom);
    }

    public static string DetectZapretDir(string preferred)
    {
        // 1. Embedded portable core next to ZapretHub.exe always has highest priority
        if (File.Exists(Path.Combine(EmbeddedZapretDir, "bin", "winws2.exe")))
            return EmbeddedZapretDir;

        // 2. Saved user path if valid
        if (!string.IsNullOrWhiteSpace(preferred) && File.Exists(Path.Combine(preferred, "bin", "winws2.exe")))
            return preferred;

        // 3. Existing external zapret-discord-youtube-* folder on C:\
        try
        {
            var candidates = Directory.GetDirectories(@"C:\", "zapret-discord-youtube-*")
                .Where(d => File.Exists(Path.Combine(d, "bin", "winws2.exe")))
                .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (candidates.Count > 0) return candidates[0];
        }
        catch { }

        return preferred;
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
