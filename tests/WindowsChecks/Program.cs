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
            CheckListPaths(dir.FullName);
            CheckFirstRunAsync(dir.FullName).GetAwaiter().GetResult();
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

    private static async Task CheckFirstRunAsync(string root)
    {
        var target = Path.Combine(root, "Program Files", "ZapretHub", "zapret");
        var parent = Path.GetDirectoryName(target)!;
        try
        {
            await ZapretUpdaterService.PrepareFirstRunCoreAsync(target,
                (file, token) => File.WriteAllTextAsync(file, "bad archive", token), default);
            throw new Exception("Unverified download was accepted");
        }
        catch (InvalidDataException) { }
        try
        {
            await ZapretUpdaterService.PrepareFirstRunCoreAsync(target,
                (_, _) => throw new OperationCanceledException(), default);
            throw new Exception("Interrupted download was accepted");
        }
        catch (OperationCanceledException) { }
        if (Directory.EnumerateFileSystemEntries(parent).Any())
            throw new Exception("Failed first run left files behind");

        // Optional integration test with the real release. Never run the driver or touch services.
        var zip = Environment.GetEnvironmentVariable("ZAPRETHUB_TEST_CORE_ZIP");
        if (!string.IsNullOrEmpty(zip))
        {
            var sidecar = Path.Combine(root, ZapretUpdaterService.FirstRunArchive);
            File.WriteAllText(sidecar, "incomplete");
            if (ZapretUpdaterService.HasVerifiedLocalArchive(root)) throw new Exception("Invalid archive accepted");
            File.Copy(zip, sidecar, true);
            if (!ZapretUpdaterService.HasVerifiedLocalArchive(root)) throw new Exception("Offline archive unavailable");
            var attempts = 0;
            var installed = await ZapretUpdaterService.PrepareFirstRunCoreAsync(target, (file, _) =>
            {
                if (++attempts == 1)
                {
                    File.WriteAllText(file, "partial");
                    throw new System.Net.Http.HttpRequestException("Temporary download interruption");
                }
                File.Copy(zip, file);
                return Task.CompletedTask;
            }, default);
            if (attempts != 2) throw new Exception("Unexpected first-run retry count");
            if (installed != target || !ConfigService.HasZapretCore(target) ||
                !File.Exists(Path.Combine(target, "lists", "ipset-all.txt")) ||
                !File.Exists(Path.Combine(target, "bin", "ACTIVE_GAME_UDP.bin")))
                throw new Exception("Incomplete first run");
            var incomplete = Path.Combine(root, "другая папка", "zapret");
            Directory.CreateDirectory(Path.Combine(incomplete, "bin"));
            var old = Path.Combine(incomplete, "bin", "winws2.exe");
            File.WriteAllText(old, "preserve");
            var repaired = await ZapretUpdaterService.PrepareFirstRunCoreAsync(incomplete,
                (file, _) => { File.Copy(zip, file); return Task.CompletedTask; }, default);
            if (File.ReadAllText(old) != "preserve" || !ConfigService.CanStartZapret(repaired))
                throw new Exception("Incomplete core was overwritten or not recovered");
            Console.WriteLine("Official archive validated, installed and recovered in isolated directories");
        }
        else
        {
            Directory.CreateDirectory(Path.Combine(target, "bin"));
            File.WriteAllText(Path.Combine(target, "bin", "winws2.exe"), "existing");
            if (ConfigService.CanStartZapret(target)) throw new Exception("Incomplete core accepted");
            File.WriteAllText(Path.Combine(target, "bin", "WinDivert.dll"), "test");
            File.WriteAllText(Path.Combine(target, "bin", "WinDivert64.sys"), "test");
            File.WriteAllText(Path.Combine(target, "general.bat"), "test");
        }
        var again = await ZapretUpdaterService.PrepareFirstRunCoreAsync(target,
            (_, _) => throw new Exception("Repeated download"), default);
        if (again != target) throw new Exception("Did not reuse installation");
        Console.WriteLine("First run rejection, cleanup and offline reuse passed");
    }

    private static void CheckListPaths(string root)
    {
        var relative = ListsService.EditableFiles[0];
        foreach (var missing in new[] { "", "  " })
        {
            if (FileIo.IsPathInsideDirectory(relative, missing) || ListsService.ReadRelativeFile(missing, relative) != "")
                throw new Exception("Missing core resolved to the working directory");
            try
            {
                ListsService.SaveRelativeFile(missing, relative, "unexpected");
                throw new Exception("Saved a list without a configured folder");
            }
            catch (InvalidOperationException) { }
        }
        foreach (var invalid in new[] { @"..\outside.txt", Path.Combine(root, "absolute.txt") })
        {
            try
            {
                ListsService.ReadRelativeFile(root, invalid);
                throw new Exception("Accepted a non-relative or out-of-folder path");
            }
            catch (ArgumentException) { }
        }
        ListsService.SaveRelativeFile(root, relative, "a.example\nb.example");
        if (ListsService.ReadRelativeFile(root, relative) != "a.example\r\nb.example\r\n")
            throw new Exception("List round trip failed");
        Console.WriteLine("Missing core, file boundaries and list round trip passed");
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
                var lists = (System.Windows.Controls.ComboBox)window.FindName("CmbListFile");
                if (lists.Items.Count != 0) throw new Exception("Editor opened before visiting lists");
                ((System.Windows.Controls.RadioButton)window.FindName("NavLists")).IsChecked = true;
                if (lists.SelectedIndex != 0 || !lists.IsEnabled) throw new Exception("Portable list editor unavailable");
                var mode = typeof(ZapretHub.MainWindow).GetMethod("ApplyUiMode",
                    BindingFlags.Instance | BindingFlags.NonPublic)!.CreateDelegate<Action<bool, bool>>(window);
                mode(true, false);
                var simple = (System.Windows.Controls.Grid)window.FindName("SimpleRoot");
                var visual = typeof(ZapretHub.MainWindow).GetMethod("SetSimplePowerVisual",
                    BindingFlags.Instance | BindingFlags.NonPublic)!.CreateDelegate<Action<bool, string, string, string?>>(window);
                var power = (System.Windows.Controls.Button)window.FindName("BtnSimplePower");
                foreach (var active in new[] { false, true })
                {
                    visual(active, active ? "Подключено" : "Не подключено", "", null);
                    if (System.Windows.Automation.AutomationProperties.GetName(power) != (active ? "Выключить" : "Включить"))
                        throw new Exception("Unexpected power action");
                }
                if (simple.Visibility != System.Windows.Visibility.Visible ||
                    window.FindName("BtnSimpleInstall") is not System.Windows.Documents.Hyperlink)
                    throw new Exception("Single-click install missing");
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
