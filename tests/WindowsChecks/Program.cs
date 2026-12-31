using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using ZapretHub.Services;

internal static class Program
{
    [DllImport("user32.dll")]
    private static extern int GetGuiResources(IntPtr process, int flags);

    private static readonly Func<Color, Icon> CreateIcon = typeof(ZapretHub.MainWindow)
        .GetMethod("CreateDotIcon", BindingFlags.Static | BindingFlags.NonPublic)!
        .CreateDelegate<Func<Color, Icon>>();

    private static (long Heap, int Handles, int Gdi, int User) Sample()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        using var p = Process.GetCurrentProcess();
        return (GC.GetTotalMemory(false), p.HandleCount, GetGuiResources(p.Handle, 0), GetGuiResources(p.Handle, 1));
    }

    private static void Exercise(int start, int count)
    {
        var cancelled = new CancellationToken(true);
        for (int i = start; i < start + count; i++)
        {
            var task = UsqueHelper.EnsureRegisteredAsync("", $"cancelled-{i}.json", cancelled);
            if (!task.IsCanceled) throw new Exception("Cancellation ignored");
            if (i % 10 == 0)
            {
                using var icon = CreateIcon(Color.CornflowerBlue);
                if (icon.Width != 32) throw new Exception("Unexpected tray icon");
            }
        }
    }

    [STAThread]
    private static int Main()
    {
        try { return RunChecks(); }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }

    private static int RunChecks()
    {
        var dir = Directory.CreateTempSubdirectory("ZapretHub-checks-");
        try
        {
            var path = Path.Combine(dir.FullName, "config.json");
            for (int i = 0; i < 100; i++)
                FileIo.WriteAllTextAtomic(path, "{\"value\":\"" + new string('x', 64) + "\"}", Encoding.UTF8);
            Parallel.For(0, 100, i =>
            {
                if (!UsqueHelper.EnsureRegisteredAsync("", path, default).GetAwaiter().GetResult().Ok)
                    throw new Exception("Existing config was not recognized");
            });
            if (dir.GetFiles().Length != 1) throw new Exception("Temporary files left behind");
        }
        finally { dir.Delete(recursive: true); }

        Exercise(0, 2000);
        var before = Sample();
        Exercise(2000, 20000);
        var after = Sample();
        Console.WriteLine($"Retained bytes: {after.Heap - before.Heap}, handles: {after.Handles - before.Handles}, GDI: {after.Gdi - before.Gdi}, USER: {after.User - before.User}");
        var domains = NetworkHelpers.NormalizeDomains(["https://Example.org?x=1", "example.net#fragment",
            "EXAMPLE.ORG/path", "example.ru", "https://example.com:secret@invalid.net/"]);
        Console.WriteLine($"Domains parsed: {domains.Length}/2");
        CheckWindow();
        return after.Heap - before.Heap < 1024 * 1024 && after.Handles - before.Handles < 16
            && after.Gdi <= before.Gdi + 2 && after.User <= before.User + 2
            && domains.SequenceEqual(["example.org", "example.net"]) ? 0 : 1;
    }

    private static void CheckWindow()
    {
        // Isolate settings in the test output. Do not start App.Run, services or network probes.
        var marker = Path.Combine(ConfigService.EmbeddedZapretDir, "bin", "winws2.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
        using (File.Open(marker, FileMode.CreateNew)) { }
        try
        {
            if (!ConfigService.IsPortableMode) throw new Exception("Test profile is not isolated");
            var json = ConfigService.SettingsPath;
            using (var file = File.Open(json, FileMode.CreateNew))
                file.Write("{\"ProxyDomains\":null,\"GeoBypassDomains\":null,\"GameTunnelExtraCidrs\":null}"u8);
            try
            {
                var settings = ConfigService.Load();
                if (settings.ProxyDomains == null || settings.GeoBypassDomains == null ||
                    settings.GameTunnelExtraCidrs == null) throw new Exception("Null settings list");
                using var disabled = System.Windows.Threading.Dispatcher.CurrentDispatcher.DisableProcessing();
                var app = new ZapretHub.App();
                app.InitializeComponent();
                var window = new ZapretHub.MainWindow();
                var mode = typeof(ZapretHub.MainWindow).GetMethod("ApplyUiMode",
                    BindingFlags.Instance | BindingFlags.NonPublic)!.CreateDelegate<Action<bool, bool>>(window);
                for (int i = 0; i < 500; i++)
                {
                    mode(i % 2 == 0, false);
                    if (window.Width < window.MinWidth || window.Height < window.MinHeight)
                        throw new Exception("Invalid window dimensions");
                }
                Console.WriteLine("WPF initialization and 500 mode switches passed");
            }
            finally { File.Delete(json); }
        }
        finally { File.Delete(marker); }
    }
}
