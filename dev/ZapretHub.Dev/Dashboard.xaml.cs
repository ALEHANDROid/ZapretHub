using Microsoft.Win32;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using Button = System.Windows.Controls.Button;
using Clipboard = System.Windows.Clipboard;
using System.Windows.Shapes;
using System.Windows.Media.Animation;
using System.Diagnostics;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ZapretHub.Dev;

public partial class Dashboard : Window
{
    private readonly CancellationTokenSource lifetime = new();
    private string snapshot = "";
    private readonly List<long?> samples = new();
    private readonly List<string> log = new();
    private static readonly string[] Names = ["ChatGPT", "Discord", "YouTube", "Twitch", "GitHub"];
    private static readonly string[] Hosts = ["chatgpt.com", "discord.com", "www.youtube.com", "www.twitch.tv", "github.com"];
    private bool light;
    private object page = null!;

    private void Theme(object sender, RoutedEventArgs e)
    {
        light = !light;
        Palette();
    }

    private void Palette()
    {
        string[] keys = ["Base2","Card2","Chip2","Ink2","Muted2","Accent2","Warn2"];
        string[] colors = light
            ? ["#EDF2F7","#FFFFFF","#E4ECF4","#122339","#455A73","#007563","#A34411"]
            : ["#0B1120","#141F32","#22334D","#F2F6FF","#ABC0D9","#66E6CB","#FFC086"];
        for (int i=0;i<keys.Length;i++)
            Resources[keys[i]] = new SolidColorBrush((Color)System.Windows.Media.ColorConverter.ConvertFromString(colors[i]));
        SelectPage(page);
        Draw();
    }

    private void Navigate(object sender, RoutedEventArgs e) => SelectPage(sender);
    private void SelectPage(object selected)
    {
        page = selected;
        foreach (var (button, panel, title) in new (Button,FrameworkElement,string)[] {
            (Overview,Home,"Доступность сервисов"), (SystemTab,Local,"Сеть Windows"), (LogTab,History,"Журнал сеанса") })
        {
            bool active = button == selected;
            button.SetResourceReference(BackgroundProperty, active ? "Chip2" : "Card2");
            button.SetResourceReference(ForegroundProperty, active ? "Accent2" : "Ink2");
            panel.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            if (!active) continue;
            TitleText.Text = title;
            if (SystemParameters.ClientAreaAnimation)
                panel.BeginAnimation(OpacityProperty,new DoubleAnimation(.65,1,TimeSpan.FromMilliseconds(170)));
        }
    }

    private void ResizeChart(object sender, SizeChangedEventArgs e) => Draw();
    private void Draw()
    {
        Chart.Children.Clear();
        double width = Chart.ActualWidth - 10;
        if (width <= 0) return;
        var accent = (Brush)Resources["Accent2"];
        for(int y=8;y<=64;y+=28)
            Chart.Children.Add(new Line { X1=5, X2=width+5, Y1=y,Y2=y,Stroke=(Brush)Resources["Chip2"] });
        long max = Math.Max(1,samples.Max() ?? 1);
        double? prev = null;
        for(int i=0;i<samples.Count;i++)
        {
            double x=5+i*width/19;
            if(samples[i] is not long value) { prev=null; continue; }
            double y=64-56.0*value/max;
            if(prev.HasValue) Chart.Children.Add(new Line { X1=x-width/19,X2=x,Y1=prev.Value,Y2=y,Stroke=accent,StrokeThickness=2 });
            var dot=new Ellipse { Width=8,Height=8,Fill=accent,ToolTip=$"{value} мс" };
            Canvas.SetLeft(dot,x-4); Canvas.SetTop(dot,y-4);
            Chart.Children.Add(dot);
            prev=y;
        }
    }

    private void ShowSite(int i,string text,string color)
    {
        var row=new DockPanel { Margin=new Thickness(0,9,0,9) };
        var right=new TextBlock { Text=text };
        right.SetResourceReference(TextBlock.ForegroundProperty,color);
        DockPanel.SetDock(right,Dock.Right);
        row.Children.Add(right);
        row.Children.Add(new TextBlock { Text=Names[i], FontWeight=FontWeights.SemiBold });
        Sites.Children.Add(row);
    }

    public Dashboard()
    {
        InitializeComponent();
        page=Overview;
        Palette();
        for(int i=0;i<Names.Length;i++) ShowSite(i,"Нет данных","Muted2");
        Loaded += async (_, _) => await ReadLocal();
        Closed += (_, _) => lifetime.Cancel();
    }

    private static string ProcessState(string name)
    {
        var items = Process.GetProcessesByName(name);
        try { return items.Length == 0 ? "Не запущен" : $"Запущен ({items.Length})"; }
        finally { foreach (var item in items) item.Dispose(); }
    }

    private static string Read(Func<string> get)
    {
        try { return get(); }
        catch (Exception) { return "Нет данных"; }
    }

    private static string Proxy(bool pac)
    {
        using var settings = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings", false);
        if (settings == null) return "Нет данных";
        if (!pac) return settings.GetValue("ProxyEnable") is int enabled && enabled != 0 ? "Включён" : "Выключен";
        var value = settings.GetValue("AutoConfigURL", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
        if (string.IsNullOrWhiteSpace(value)) return "Не задан";
        return Uri.TryCreate(value, UriKind.Absolute, out var u) && u.Host == "127.0.0.1" &&
            u.AbsolutePath.Equals("/zaprethub.pac", StringComparison.OrdinalIgnoreCase) ? "PAC ZapretHub" : "Задан другой";
    }

    private static string Tunnel()
    {
        var active = NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up);
        return active.Any(n => n.NetworkInterfaceType is NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp ||
            new[] { "VPN", "WireGuard", "Wintun", "TAP-Windows", "HideMy.name" }.Any(t =>
                (n.Name + " " + n.Description).Contains(t, StringComparison.OrdinalIgnoreCase))) ? "Есть признаки VPN" : "Не выявлен";
    }

    private async void RefreshClick(object sender, RoutedEventArgs e) => await ReadLocal();

    private async Task ReadLocal()
    {
        Probe.IsEnabled = Refresh.IsEnabled = Copy.IsEnabled = false;
        Footer.Text = "Читаю локальные настройки…";

        var data = await Task.Run(() => new (string Label, string Value)[] {
            ("Служба zapret", Read(ServiceInfo.State)),
            ("Ядро winws2", Read(() => ProcessState("winws2"))),
            ("ZapretHub Desktop", Read(() => ProcessState("ZapretHub"))),
            ("Psiphon", Read(() => ProcessState("psiphon3"))),
            ("usque", Read(() => ProcessState("usque"))),
            ("Ручной прокси", Read(() => Proxy(false))),
            ("Сценарий PAC", Read(() => Proxy(true))),
            ("Сетевой адаптер", Read(Tunnel))
        });
        if (lifetime.IsCancellationRequested) return;
        Rows.Children.Clear();
        foreach (var (label, value) in data)
        {
            var row = new DockPanel { Margin = new Thickness(0,4,0,4) };
            var status = new TextBlock { Text = value };
            status.SetResourceReference(TextBlock.ForegroundProperty,value == "Нет данных" ? "Warn2" : "Accent2");
            DockPanel.SetDock(status, Dock.Right);
            row.Children.Add(status);
            row.Children.Add(new TextBlock { Text = label });
            Rows.Children.Add(row);
        }
        Hint.Text = data[6].Value == "PAC ZapretHub" && data[2].Value == "Не запущен"
            ? "Задан PAC ZapretHub, но процесс не найден. Проверьте автоматическую настройку прокси в Windows."
            : "Наличие VPN определяется приблизительно. Тест использует текущее подключение Windows, включая активный VPN.";
        Footer.Text = $"2.0 Preview   •   Локальная проверка {DateTime.Now:HH:mm:ss}";
        snapshot = Footer.Text + Environment.NewLine + string.Join(Environment.NewLine, data.Select(x => $"{x.Label}: {x.Value}"));
        Probe.IsEnabled = Refresh.IsEnabled = Copy.IsEnabled = true;
    }

    private async Task<(string Text,long? Ms,bool Ok)> Check(string host)
    {
        var timer = Stopwatch.StartNew();
        try
        {
            using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect=false, UseCookies=false })
                { Timeout=TimeSpan.FromSeconds(12) };
            using var response = await client.GetAsync("https://"+host+"/", HttpCompletionOption.ResponseHeadersRead,lifetime.Token);
            long ms=timer.ElapsedMilliseconds;
            return ($"HTTP {(int)response.StatusCode}   ·   {ms} мс",ms,response.IsSuccessStatusCode);
        }
        catch(OperationCanceledException) { return ("Тайм-аут",null,false); }
        catch(HttpRequestException ex) { return (ex.HttpRequestError switch {
            HttpRequestError.NameResolutionError => "Ошибка DNS",
            HttpRequestError.ConnectionError => "Ошибка подключения",
            HttpRequestError.SecureConnectionError => "Ошибка TLS",
            _ => "Ошибка HTTPS" },null,false); }
        catch(Exception) { return ("Нет данных",null,false); }
    }

    private async void ProbeClick(object sender, RoutedEventArgs e)
    {
        await ReadLocal();
        if(lifetime.IsCancellationRequested) return;
        Probe.IsEnabled=Refresh.IsEnabled=Copy.IsEnabled=false;
        Result.Text="Проверяю…";
        Sites.Children.Clear();
        var results=await Task.WhenAll(Hosts.Select(Check));
        if(lifetime.IsCancellationRequested) return;
        var mean=results.Average(r=>(double?)r.Ms);
        samples.Add(mean.HasValue ? (long)Math.Round(mean.Value) : null);
        if(samples.Count>20) samples.RemoveAt(0);
        Draw();
        Result.Text=$"{results.Count(r=>r.Ok)} из 5   ·   " + (samples.Last() is long ms ? $"{ms} мс" : "нет ответа");
        for(int i=0;i<results.Length;i++)
            ShowSite(i,results[i].Text, results[i].Ok ? "Accent2" : "Warn2");
        log.Insert(0,DateTime.Now.ToString("HH:mm:ss")+"   "+Result.Text+Environment.NewLine+
            string.Join(Environment.NewLine,results.Select((r,i)=>Names[i]+"   "+r.Text)));
        if(log.Count>20) log.RemoveAt(20);
        Events.Text=string.Join(Environment.NewLine+Environment.NewLine,log);
        Probe.IsEnabled=Refresh.IsEnabled=Copy.IsEnabled=true;
    }

    private void CopyReport(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(snapshot + Environment.NewLine + Events.Text);
            Footer.Text = "Отчёт скопирован в буфер обмена";
        }
        catch (ExternalException) { Footer.Text = "Буфер обмена занят. Повторите попытку."; }
    }
}

internal static class ServiceInfo
{
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManager(string? machine, string? database, uint access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenService(IntPtr manager, string name, uint access);
    [DllImport("advapi32.dll")]
    private static extern bool QueryServiceStatus(IntPtr service, [Out] uint[] status);
    [DllImport("advapi32.dll")]
    private static extern bool CloseServiceHandle(IntPtr handle);

    internal static string State()
    {
        var manager = OpenSCManager(null, null, 1); // SC_MANAGER_CONNECT
        if (manager == IntPtr.Zero) return "Нет данных";
        try
        {
            var service = OpenService(manager, "zapret", 4); // SERVICE_QUERY_STATUS
            if (service == IntPtr.Zero) return Marshal.GetLastWin32Error() == 1060 ? "Не установлена" : "Нет данных";
            try
            {
                var fields = new uint[7];
                return !QueryServiceStatus(service, fields) ? "Нет данных" : fields[1] switch
                {
                    1 => "Остановлена", 2 => "Запускается", 3 => "Останавливается",
                    4 => "Работает", 7 => "Приостановлена", _ => "Переходное состояние"
                };
            }
            finally { CloseServiceHandle(service); }
        }
        finally { CloseServiceHandle(manager); }
    }
}
