using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;
using ZapretHub.Models;
using ZapretHub.Services;
using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;
using MessageBox = System.Windows.MessageBox;
using SaveFileDialog = Microsoft.Win32.SaveFileDialog;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;

namespace ZapretHub;

public partial class MainWindow : Window
{
    private HubSettings _settings;
    private WinForms.NotifyIcon? _trayIcon;
    private readonly Dictionary<ActiveMode, Drawing.Icon> _trayIcons = new();
    private bool _exiting;
    private ActiveMode _currentMode = ActiveMode.Off;
    private string _loadedListFile = "";
    private bool _isInitialized;
    private bool _advancedDataLoaded;
    private UpdateCheckResult? _lastUpdateCheck;
    private AppUpdateCheckResult? _lastAppUpdateCheck;
    private readonly TorService _torService = new();
    private List<DetectedGameRow> _detectedGames = new();
    private bool _kickAutoStartAttempted;
    private bool _kickAutoStartInFlight;
    private bool _gameTunnelAutoAttempted;
    private bool _gameTunnelAutoInFlight;
    private CancellationTokenSource? _dnsRefreshCts;
    private readonly Action _exitRequestedHandler;
    private readonly Action<string> _kickStatusHandler;
    private readonly Action<string> _gameTunnelStatusHandler;
    private readonly Action<int, string> _torBootstrapHandler;
    private readonly Action<string> _torLogHandler;
    private readonly SessionEndingCancelEventHandler _sessionEndingHandler;

    private static readonly Dictionary<uint, SolidColorBrush> BrushCache = new();
    private static SolidColorBrush GetFrozenBrush(byte r, byte g, byte b)
    {
        var key = ((uint)r << 16) | ((uint)g << 8) | b;
        if (BrushCache.TryGetValue(key, out var brush)) return brush;
        brush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
        brush.Freeze();
        BrushCache[key] = brush;
        return brush;
    }

    private static SolidColorBrush GetFrozenBrush(string hex)
    {
        var c = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex);
        return GetFrozenBrush(c.R, c.G, c.B);
    }

    public MainWindow()
    {
        InitializeComponent();
        _settings = ConfigService.Load();

        InitTrayIcon();
        LoadInitialUi();
        _exitRequestedHandler = () => Dispatcher.BeginInvoke(ExitApp);
        _kickStatusHandler = status => Dispatcher.BeginInvoke(() =>
        {
            if (_exiting) return;
            if (TxtKickBypassStatus != null) TxtKickBypassStatus.Text = status;
            if (_settings.SimpleMode) UpdateGeoOverview();
        });
        App.ShowWindowRequested += ShowFromTray;
        App.ExitRequested += _exitRequestedHandler;
        _sessionEndingHandler = (_, _) => ExitApp();
        System.Windows.Application.Current.SessionEnding += _sessionEndingHandler;
        _torBootstrapHandler = (pct, text) => Dispatcher.BeginInvoke(() =>
        {
            if (_exiting) return;
            BarTorBootstrap.Value = pct;
            TxtTorStatus.Text = text;
            if (_settings.SimpleMode && _torService.IsRunning)
            {
                TxtSimpleSubline.Text = pct >= 100
                    ? $"Резервный канал активен (прокси 127.0.0.1:{_settings.TorHttpPort})"
                    : $"Подключаю резервный канал ({pct}%)...";
            }
        });
        _torLogHandler = line => Dispatcher.BeginInvoke(() =>
        {
            if (_exiting) return;
            if (line.Contains("Bootstrapped", StringComparison.OrdinalIgnoreCase) || line.Contains("[err]", StringComparison.OrdinalIgnoreCase) || line.Contains("[warn]", StringComparison.OrdinalIgnoreCase))
                TxtTorStatus.Text = line;
        });
        _torService.BootstrapChanged += _torBootstrapHandler;
        _torService.LogReceived += _torLogHandler;
        _gameTunnelStatusHandler = status => Dispatcher.BeginInvoke(() =>
        {
            if (_exiting) return;
            UpdateGameTunnelUi(status);
        });
        KickGeoBypassService.StatusChanged += _kickStatusHandler;
        GameTunnelService.StatusChanged += _gameTunnelStatusHandler;
        _isInitialized = true;

        Loaded += async (_, _) =>
        {
            try
            {
                if (_settings.StartMinimized || App.StartMinimizedArg)
                    Hide();

                _ = RefreshAutostartUiAsync();
                ApplyUiMode(_settings.SimpleMode, save: false);
                if (_settings.SimpleMode)
                {
                    await RefreshSimpleAsync(runProbes: true);
                }
                else
                {
                    await RefreshAllAsync();
                    _advancedDataLoaded = true;
                    var stAdv = ZapretServiceManager.GetStatus(_settings.ZapretDir);
                    var zapOnAdv = stAdv.ServiceState.Equals("Running", StringComparison.OrdinalIgnoreCase) || stAdv.Winws2Pid.HasValue;
                    if (zapOnAdv && _settings.AutoKickGeoBypass && !KickGeoBypassService.IsRunning && !PsiphonService.IsRunning && !_torService.IsRunning &&
                        !_kickAutoStartAttempted && !_kickAutoStartInFlight && !string.IsNullOrEmpty(PsiphonService.FindPsiphonExe(_settings.PsiphonPath)))
                    {
                        _ = AutoEnsureKickBypassAsync();
                    }
                }
                if (_settings.AutoCheckZapretUpdates && HasCore)
                {
                    _ = CheckUpdatesBackgroundAsync(allowAutoInstall: _settings.AutoUpdateZapretCore);
                }
                if (_settings.AutoCheckAppUpdates)
                {
                    _ = CheckAppUpdatesBackgroundAsync();
                }
                if (_settings.AutoGameUdpTunnel && !GameTunnelService.IsRunning)
                {
                    _ = EnsureAutoGameTunnelIfGamesFoundAsync();
                }
            }
            catch (Exception ex)
            {
                Log($"Ошибка инициализации: {ex.Message}");
            }
        };
    }

    private async Task RefreshAutostartUiAsync()
    {
        try
        {
            var autostartOn = await InstallService.IsAutostartEnabledAsync();
            if (_exiting) return;
            ChkAutostart.IsChecked = autostartOn;
            ChkSimpleAutostart.IsChecked = autostartOn;
        }
        catch { }
    }

    private void LoadInitialUi()
    {
        TxtSidebarFoot.Text = $"v{NetworkHelpers.AppVersionString} • .NET 10 WPF";
        ChkMinToTray.IsChecked = _settings.MinimizeToTray;
        ChkStartMin.IsChecked = _settings.StartMinimized;
        var isInstalled = InstallService.IsInstalled;
        BtnSimpleInstall.Visibility = isInstalled ? Visibility.Collapsed : Visibility.Visible;
        TxtSimpleInstallSep.Visibility = isInstalled ? Visibility.Collapsed : Visibility.Visible;
        BtnAdvInstallPc.Visibility = isInstalled ? Visibility.Collapsed : Visibility.Visible;
        BtnAdvUninstallPc.Visibility = isInstalled ? Visibility.Visible : Visibility.Collapsed;
        ChkHubAutoCheck.IsChecked = _settings.AutoCheckZapretUpdates;
        ChkHubAutoInstall.IsChecked = _settings.AutoUpdateZapretCore;
        ChkAppAutoCheck.IsChecked = _settings.AutoCheckAppUpdates;
        TxtAppUpdateInfo.Text = $"Текущая версия: v{AppUpdaterService.GetCurrentVersion()} • Последняя на GitHub: не проверялась";
        TxtZapretDir.Text = _settings.ZapretDir;
        TxtCustomVpnPath.Text = _settings.CustomVpnPath;
        TxtProxyCorePath.Text = _settings.ProxyCorePath;
        TxtLocalProxyPort.Text = _settings.LocalProxyPort.ToString();
        ChkHybridSysProxy.IsChecked = _settings.EnableSystemProxyInHybrid;
        TxtProxyDomains.Text = string.Join("\r\n", _settings.ProxyDomains);
        PwdProxyUri.Password = DpapiSecretStore.LoadProxyUri();
        SelectComboItem(CmbTorTransport, _settings.TorTransport);
        TxtTorSocksPort.Text = _settings.TorSocksPort.ToString();
        TxtTorHttpPort.Text = _settings.TorHttpPort.ToString();
        ChkTorSysProxy.IsChecked = _settings.TorSetSystemProxy;
        ChkAutoKickBypass.IsChecked = _settings.AutoKickGeoBypass;
        ChkAutoPromoteKick.IsChecked = _settings.AutoPromoteGeoOnKick;
        ChkChainWarpPsiphon.IsChecked = _settings.ChainPsiphonViaWarpProxy;
        SelectComboTag(CmbPsiphonRegion, _settings.PsiphonEgressRegion);
        ChkAutoGameTunnel.IsChecked = _settings.AutoGameUdpTunnel;
        UpdateGameTunnelUi(GameTunnelService.LastStatus);
        TxtGeoBypassDomains.Text = string.Join("\r\n", _settings.GeoBypassDomains);
        TxtKickBypassStatus.Text = KickGeoBypassService.LastStatus;
        TxtTorBridges.Text = TorService.LoadCustomBridgesText();
        var psiphonExe = PsiphonService.FindPsiphonExe(_settings.PsiphonPath);
        TxtPsiphonPath.Text = psiphonExe;
        TxtPsiphonStatus.Text = string.IsNullOrEmpty(psiphonExe)
            ? "Psiphon не найден (положите psiphon3.exe в core\\)"
            : $"Psiphon встроен и готов: {psiphonExe}";
        SelectComboItem(CmbWarpMode, _settings.WarpMode);
        SelectComboItem(CmbWarpProtocol, _settings.WarpProtocol);
        SelectComboItem(CmbWarpMasque, _settings.WarpMasqueOption);
        TxtWarpProxyPort.Text = _settings.WarpProxyPort.ToString();
        TxtMirrorUrl.Text = _settings.ZapretUpdateMirrorUrl;
        var torExe = TorService.FindTorExe();
        TxtTorPathStatus.Text = string.IsNullOrEmpty(torExe)
            ? "Tor: не найден (положите Tor Expert Bundle в папку tor\\)"
            : $"Tor найден: {torExe}";

        UpdateCoreControls();
    }

    private bool HasCore => ConfigService.HasZapretCore(_settings.ZapretDir);

    private void UpdateCoreControls()
    {
        var available = HasCore;
        BtnChooseCore.Visibility = available ? Visibility.Collapsed : Visibility.Visible;
        TxtHeaderSub.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        TxtZapretDir.Text = available ? _settings.ZapretDir : "Выберите папку с файлом bin\\winws2.exe";
        BtnSimpleFix.Content = available ? "Автонастройка соединения" : "Скачать zapret2 с GitHub ↗";
        PageLists.IsEnabled = PageStrategies.IsEnabled = CoreSettings.IsEnabled = available;
        BtnUpdateIpsetOnline.IsEnabled = available;
        if (!available)
        {
            CmbListFile.ItemsSource = null;
            ClearListEditor();
        }
        else if (PageLists.Visibility == Visibility.Visible && CmbListFile.ItemsSource == null)
        {
            // Opening the list editor is the first point at which list I/O is needed.
            CmbListFile.ItemsSource = ListsService.EditableFiles;
            CmbListFile.SelectedIndex = 0;
        }
    }

    private void InitTrayIcon()
    {
        _trayIcons[ActiveMode.Off] = CreateDotIcon(Drawing.Color.FromArgb(148, 163, 184));
        _trayIcons[ActiveMode.ZapretOnly] = CreateDotIcon(Drawing.Color.FromArgb(16, 185, 129));
        _trayIcons[ActiveMode.Hybrid] = CreateDotIcon(Drawing.Color.FromArgb(168, 85, 247));
        _trayIcons[ActiveMode.FullVpn] = CreateDotIcon(Drawing.Color.FromArgb(56, 189, 248));

        _trayIcon = new WinForms.NotifyIcon
        {
            Icon = _trayIcons[ActiveMode.Off],
            Text = "ZapretHub",
            Visible = true
        };

        async Task RunTrayActionAsync(Func<Task> action)
        {
            try { await Dispatcher.InvokeAsync(action).Task.Unwrap(); }
            catch (Exception ex) { _ = Dispatcher.BeginInvoke(() => Log($"Ошибка действия трея: {ex.Message}")); }
        }

        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("Открыть ZapretHub", null, (_, _) => ShowFromTray());
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Режим: Только zapret2", null, async (_, _) => await RunTrayActionAsync(() => SwitchToZapretOnlyAsync()));
        menu.Items.Add("Режим: Гибрид (DPI + Proxy)", null, async (_, _) => await RunTrayActionAsync(SwitchToHybridAsync));
        menu.Items.Add("Режим: Полный VPN (WARP)", null, async (_, _) => await RunTrayActionAsync(SwitchToFullVpnAsync));
        menu.Items.Add("🆘 Каскад спасения", null, (_, _) =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (_exiting) return;
                ShowFromTray();
                ApplyUiMode(false);
                NavRescue.IsChecked = true;
                if (BtnRunCascade.IsEnabled)
                    BtnRunCascade_Click(this, new RoutedEventArgs());
            });
        });
        menu.Items.Add("Выключить обход", null, async (_, _) => await RunTrayActionAsync(SwitchToOffAsync));
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Выход", null, (_, _) => ExitApp());

        _trayIcon.ContextMenuStrip = menu;
        _trayIcon.DoubleClick += (_, _) => ShowFromTray();
    }

    private void ShowFromTray()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_exiting) return;
            Show();
            WindowState = WindowState.Normal;
            Activate();
        });
    }

    private void ExitApp()
    {
        if (_exiting) return;
        _exiting = true;
        try
        {
            App.ShowWindowRequested -= ShowFromTray;
            App.ExitRequested -= _exitRequestedHandler;
            System.Windows.Application.Current.SessionEnding -= _sessionEndingHandler;
            _torService.BootstrapChanged -= _torBootstrapHandler;
            _torService.LogReceived -= _torLogHandler;
            KickGeoBypassService.StatusChanged -= _kickStatusHandler;
            GameTunnelService.StatusChanged -= _gameTunnelStatusHandler;

            var cts = Interlocked.Exchange(ref _dnsRefreshCts, null);
            try { cts?.Cancel(); } catch { }

            try { VpnHybridService.StopHybridProxy(_settings.EnableSystemProxyInHybrid); } catch { }
            try { _torService.Dispose(); } catch { }
            try { GameTunnelService.Stop(); } catch { }
            try { KickGeoBypassService.Stop(); } catch { }
            try { PsiphonCoreService.Stop(); } catch { }
            try { UsqueService.Stop(); } catch { }
            try { PsiphonService.Stop(); } catch { }

            if (_trayIcon != null)
            {
                try { _trayIcon.Visible = false; } catch { }
                try { _trayIcon.ContextMenuStrip?.Dispose(); } catch { }
                try { _trayIcon.Dispose(); } catch { }
                _trayIcon = null;
            }
            foreach (var ic in _trayIcons.Values)
            {
                try { ic.Dispose(); } catch { }
            }
            _trayIcons.Clear();
        }
        finally
        {
            System.Windows.Application.Current.Shutdown();
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyDarkTitleBar();
    }

    private void ApplyDarkTitleBar()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            int dark = 1;
            DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int)); // DWMWA_USE_IMMERSIVE_DARK_MODE
            int captionColor = 0x00170F0B; // #0B0F17 in BGR
            DwmSetWindowAttribute(hwnd, 35, ref captionColor, sizeof(int)); // DWMWA_CAPTION_COLOR
            int textColor = 0x00F9F5F1; // #F1F5F9 in BGR
            DwmSetWindowAttribute(hwnd, 36, ref textColor, sizeof(int)); // DWMWA_TEXT_COLOR
        }
        catch { }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private static void TrimMemory()
    {
        // Non-blocking Gen2 optimization only when hidden in tray (avoids pagefile thrashing and UI freezes).
        try { GC.Collect(2, GCCollectionMode.Optimized, blocking: false); } catch { }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_exiting && _settings.MinimizeToTray)
        {
            e.Cancel = true;
            Hide();
            TrimMemory();
            TxtFooterLog.Text = "Свёрнуто в трей.";
            TxtFooterTime.Text = DateTime.Now.ToString("HH:mm:ss");
            return;
        }
        if (!_exiting)
        {
            e.Cancel = true;
            ExitApp();
            return;
        }
        base.OnClosing(e);
    }

    private void UpdateTrayColor(ActiveMode mode, string tooltip)
    {
        var color = mode switch
        {
            ActiveMode.ZapretOnly => Drawing.Color.FromArgb(16, 185, 129),
            ActiveMode.Hybrid => Drawing.Color.FromArgb(168, 85, 247),
            ActiveMode.FullVpn => Drawing.Color.FromArgb(56, 189, 248),
            _ => Drawing.Color.FromArgb(148, 163, 184)
        };

        if (_trayIcon != null)
        {
            if (_trayIcons.TryGetValue(mode, out var ic))
                _trayIcon.Icon = ic;
            _trayIcon.Text = tooltip.Length > 63 ? tooltip[..63] : tooltip;
        }

        LogoDot.Fill = GetFrozenBrush(color.R, color.G, color.B);
    }

    private void ApplyUiMode(bool simple, bool save = true)
    {
        _settings.SimpleMode = simple;
        if (save) ConfigService.Save(_settings);

        if (simple)
        {
            AdvancedRoot.Visibility = Visibility.Collapsed;
            SimpleRoot.Visibility = Visibility.Visible;
            ResizeMode = ResizeMode.CanMinimize;
            MinWidth = 450;
            MinHeight = 700;
            Width = 460;
            Height = 720;
            Title = "ZapretHub";
        }
        else
        {
            SimpleRoot.Visibility = Visibility.Collapsed;
            AdvancedRoot.Visibility = Visibility.Visible;
            ResizeMode = ResizeMode.CanResize;
            MinWidth = 960;
            MinHeight = 620;
            Width = 1160;
            Height = 760;
            Title = "ZapretHub — Расширенное управление";
        }

        // Keep window cleanly on screen
        var wa = SystemParameters.WorkArea;
        Left = Math.Max(wa.Left, wa.Left + (wa.Width - Width) / 2);
        Top = Math.Max(wa.Top, wa.Top + (wa.Height - Height) / 2);
    }

    private async void BtnToggleAdvanced_Click(object sender, RoutedEventArgs e)
    {
        ApplyUiMode(false);
        if (!_advancedDataLoaded)
        {
            await RefreshAllAsync();
            _advancedDataLoaded = true;
        }
    }

    private async void BtnToggleSimple_Click(object sender, RoutedEventArgs e)
    {
        ApplyUiMode(true);
        await RefreshSimpleAsync(runProbes: false);
    }

    private void SetSimplePowerVisual(string state, string label, string headline, string subline)
    {
        var (ringFill, ringStroke) = state switch
        {
            "on" => ("#0D3326", "#10B981"),
            "backup" => ("#26173B", "#A855F7"),
            "busy" => ("#33260F", "#F59E0B"),
            _ => ("#162033", "#334155")
        };
        PowerGlowRing.Fill = GetFrozenBrush(ringFill);
        PowerGlowRing.Stroke = GetFrozenBrush(ringStroke);
        BtnSimplePower.Tag = state;
        BtnSimplePower.Foreground = GetFrozenBrush(state is "off" or "setup" ? "#92C9FF" : ringStroke);
        TxtSimplePowerLabel.Text = state switch
        {
            "on" or "backup" => "Отключить",
            "off" => "Включить",
            _ => label
        };
        TxtSimpleHeadline.Text = headline;
        TxtSimpleSubline.Text = subline;
        System.Windows.Automation.AutomationProperties.SetName(BtnSimplePower, TxtSimplePowerLabel.Text);
    }

    private static void SetPill(System.Windows.Shapes.Ellipse dot, TextBlock txt, int ok, int total)
    {
        if (total == 0)
        {
            dot.Fill = GetFrozenBrush(100, 116, 139);
            txt.Text = "—";
            txt.Foreground = GetFrozenBrush(148, 163, 184);
            return;
        }
        if (ok == total)
        {
            dot.Fill = GetFrozenBrush(16, 185, 129);
            txt.Text = "Работает";
            txt.Foreground = GetFrozenBrush(110, 231, 183);
        }
        else if (ok > 0)
        {
            dot.Fill = GetFrozenBrush(245, 158, 11);
            txt.Text = $"{ok} из {total}";
            txt.Foreground = GetFrozenBrush(252, 211, 77);
        }
        else
        {
            dot.Fill = GetFrozenBrush(244, 63, 94);
            txt.Text = "Не отвечает";
            txt.Foreground = GetFrozenBrush(253, 164, 175);
        }
    }

    private async Task RefreshSimpleAsync(bool runProbes)
    {
        UpdateCoreControls();
        var st = ZapretServiceManager.GetStatus(_settings.ZapretDir);
        var zapretOn = st.ServiceState.Equals("Running", StringComparison.OrdinalIgnoreCase) || st.Winws2Pid.HasValue;
        if (HasCore && zapretOn && st.IsAdmin && (ZapretServiceManager.IsWinDivertStale(_settings.ZapretDir) || ZapretServiceManager.IsZapretServiceStale(_settings.ZapretDir)))
        {
            TxtSimpleFooter.Text = "Перепривязываю службы zapret и WinDivert к текущей папке...";
            var strat = (string.IsNullOrWhiteSpace(st.StrategyName) || st.StrategyName == "—") ? "general (EXP)" : st.StrategyName;
            var bat = Path.Combine(_settings.ZapretDir, strat + ".bat");
            if (!File.Exists(bat)) bat = Path.Combine(_settings.ZapretDir, "general (EXP).bat");
            if (File.Exists(bat))
            {
                await ZapretServiceManager.InstallOrReinstallServiceAsync(_settings.ZapretDir, bat);
                st = ZapretServiceManager.GetStatus(_settings.ZapretDir);
                zapretOn = st.ServiceState.Equals("Running", StringComparison.OrdinalIgnoreCase) || st.Winws2Pid.HasValue;
            }
        }
        var torOn = _torService.IsRunning;
        var psiphonOn = PsiphonService.IsRunning;
        var geoRegionOn = KickGeoBypassService.IsRunning && KickGeoBypassService.HasNonRuEgress;

        OverviewDpi.Text = zapretOn ? "Включён" : "Выключен";
        UpdateGeoOverview();
        OverviewGame.Text = GameTunnelService.IsRunning ? "Запущен" : "Выключен";
        if (geoRegionOn)
        {
            var loc = KickGeoBypassService.EgressLocation;
            SetSimplePowerVisual("backup", $"РЕГИОН: {loc}", $"Смена региона активна ({loc})", "Для выбранных сайтов");
            BtnSimpleBackup.Content = $"⏹  Выключить смену региона ({loc})";
            UpdateTrayColor(ActiveMode.Hybrid, $"ZapretHub: Смена региона ({loc})");
        }
        else if (psiphonOn)
        {
            SetSimplePowerVisual("backup", "РЕГИОН ВКЛ.", "Смена региона активна", "Клиент Psiphon запущен");
            BtnSimpleBackup.Content = "⏹  Выключить смену региона";
            UpdateTrayColor(ActiveMode.Hybrid, "ZapretHub: Psiphon (смена региона)");
        }
        else if (torOn)
        {
            SetSimplePowerVisual("backup", "РЕЗЕРВ ВКЛ.", "Резервный канал активен", $"Трафик защищён • прокси 127.0.0.1:{_settings.TorHttpPort}");
            BtnSimpleBackup.Content = "⏹  Выключить резервный канал";
            UpdateTrayColor(ActiveMode.Hybrid, "ZapretHub: Резервный канал Tor");
        }
        else if (zapretOn)
        {
            SetSimplePowerVisual("on", "РАБОТАЕТ", "Подключено", "Автоматический режим");
            BtnSimpleBackup.Content = "Смена региона";
            UpdateTrayColor(ActiveMode.ZapretOnly, "ZapretHub: Активен");
        }
        else
        {
            if (HasCore)
                SetSimplePowerVisual("off", "ВКЛЮЧИТЬ", "Не подключено", "Автоматический режим");
            else
                SetSimplePowerVisual("setup", "Выбрать папку", "Настройка zapret2",
                    @"Распакуйте архив и выберите папку с файлом bin\winws2.exe");
            BtnSimpleBackup.Content = "Смена региона";
            UpdateTrayColor(ActiveMode.Off, "ZapretHub: Выключено");
        }

        if (runProbes)
        {
            TxtStatusMedia.Text = "Проверка...";
            TxtStatusGames.Text = "Проверка...";
            TxtStatusSites.Text = "Проверка...";
            TxtSimpleFooter.Text = "Проверяю соединение...";
            var (mOk, mTot, gOk, gTot, sOk, sTot) = await DiagnosticsService.RunSimpleStatusProbesAsync();
            SetPill(DotMedia, TxtStatusMedia, mOk, mTot);
            SetPill(DotGames, TxtStatusGames, gOk, gTot);
            SetPill(DotSites, TxtStatusSites, sOk, sTot);
            TxtSimpleFooter.Text = (mTot > 0 && gTot > 0 && sTot > 0 && mOk == mTot && gOk == gTot && sOk == sTot)
                ? $"Проверки пройдены • обновлено в {DateTime.Now:HH:mm}"
                : $"Проверено в {DateTime.Now:HH:mm} • видео {mOk}/{mTot}, игры {gOk}/{gTot}, сайты {sOk}/{sTot}";
            if (HasCore) _ = ScanGamesForSimpleBannerAsync();
            if (zapretOn && _settings.AutoKickGeoBypass && !KickGeoBypassService.IsRunning && !psiphonOn && !torOn &&
                !_kickAutoStartAttempted && !_kickAutoStartInFlight && !string.IsNullOrEmpty(PsiphonService.FindPsiphonExe(_settings.PsiphonPath)))
            {
                _ = AutoEnsureKickBypassAsync();
            }
        }
    }

    private async Task AutoEnsureKickBypassAsync()
    {
        if (_kickAutoStartInFlight) return;
        _kickAutoStartAttempted = true;
        _kickAutoStartInFlight = true;
        try
        {
            var prog = new Progress<string>(msg =>
            {
                TxtKickBypassStatus.Text = msg;
                if (_settings.SimpleMode) TxtSimpleFooter.Text = msg;
            });
            var (ok, msg) = await KickGeoBypassService.StartAsync(
                _settings.PsiphonPath,
                prog,
                default,
                _settings.GeoBypassDomains,
                _settings.ChainPsiphonViaWarpProxy,
                _settings.WarpProxyPort,
                allowGuiPsiphon: false,
                autoPromoteOnKick: _settings.AutoPromoteGeoOnKick,
                egressRegion: _settings.PsiphonEgressRegion);
            if (_settings.SimpleMode)
            {
                UpdateGeoOverview();
                TxtSimpleFooter.Text = ok ? "Маршрутизация для выбранных сайтов включена" : msg;
            }
        }
        catch (Exception ex)
        {
            Log($"Smart Geo-Bypass ошибка: {ex.Message}");
        }
        finally
        {
            _kickAutoStartInFlight = false;
        }
    }

    private async Task ScanGamesForSimpleBannerAsync()
    {
        try
        {
            var games = await GameScannerService.ScanAndCheckGamesAsync(_settings.ZapretDir);
            _detectedGames = games;
            GridGames.ItemsSource = games;
            var problematic = games.Where(g => g.NeedsFix || g.NeedsDns || g.NeedsVpn).ToList();
            if (problematic.Count > 0)
            {
                var names = string.Join(", ", problematic.Take(3).Select(g => g.Name));
                if (problematic.Count > 3) names += $" и ещё {problematic.Count - 3}";
                var needVpnOnly = problematic.All(g => g.NeedsVpn && !g.NeedsFix && !g.NeedsDns);
                var needDnsOnly = problematic.All(g => g.NeedsDns);
                TxtSimpleGameBanner.Text = needVpnOnly
                    ? $"Игры ограничены по IP ({names}). Нажмите «Смена региона»."
                    : needDnsOnly
                        ? $"{names}: нужен защищённый DNS (DoH)"
                        : $"Нужен обход для игр: {names}";
                SimpleGameBanner.Visibility = Visibility.Visible;
            }
            else
            {
                SimpleGameBanner.Visibility = Visibility.Collapsed;
            }
        }
        catch { }
    }

    private async void BtnSimpleFixGames_Click(object sender, RoutedEventArgs e)
    {
        var toFix = _detectedGames.Where(g => g.NeedsFix || g.NeedsDns).ToList();
        if (toFix.Count == 0)
        {
            BtnSimpleBackup_Click(sender, e);
            return;
        }
        if (!EnsureAdminForAction()) return;
        BtnSimplePower.IsEnabled = false;
        BtnSimpleFix.IsEnabled = false;
        try
        {
            var prog = new Progress<string>(msg => TxtSimpleFooter.Text = msg);
            var (_, msg) = await GameScannerService.FixGamesAsync(_settings.ZapretDir, toFix, prog);
            TxtSimpleFooter.Text = msg;
            await RefreshSimpleAsync(runProbes: true);
        }
        finally
        {
            BtnSimplePower.IsEnabled = true;
            BtnSimpleFix.IsEnabled = true;
        }
    }

    private async void BtnSimplePower_Click(object sender, RoutedEventArgs e)
    {
        var st = ZapretServiceManager.GetStatus(_settings.ZapretDir);
        var zapretOn = st.ServiceState.Equals("Running", StringComparison.OrdinalIgnoreCase) || st.Winws2Pid.HasValue;
        var torOn = _torService.IsRunning;
        var psiphonOn = PsiphonService.IsRunning;

        if (!zapretOn && !torOn && !psiphonOn)
        {
            if (!HasCore)
            {
                await ChooseZapretDirAsync();
                return;
            }
            if (!EnsureAdminForAction()) return;
            BtnSimplePower.IsEnabled = false;
            BtnSimpleFix.IsEnabled = false;
            try
            {
                SetSimplePowerVisual("busy", "НАСТРОЙКА...", "Настраиваю подключение…", "DNS, стримы, игры и обход (пару секунд)");
                var prog = new Progress<string>(msg => TxtSimpleFooter.Text = msg);
                var (profileChanged, _) = await RescueCascadeService.EnsureGoldenProfileAsync(_settings.ZapretDir, prog);
                if (profileChanged ||
                    ZapretServiceManager.IsWinDivertStale(_settings.ZapretDir) ||
                    ZapretServiceManager.IsZapretServiceStale(_settings.ZapretDir))
                {
                    var exp = Path.Combine(_settings.ZapretDir, "general (EXP).bat");
                    if (File.Exists(exp))
                        await ZapretServiceManager.InstallOrReinstallServiceAsync(_settings.ZapretDir, exp);
                }
                _kickAutoStartAttempted = false;
                await SwitchToZapretOnlyAsync(refreshAfter: false);
                if (_settings.AutoKickGeoBypass)
                {
                    _kickAutoStartAttempted = true;
                    _kickAutoStartInFlight = true;
                    try
                    {
                        SetSimplePowerVisual("busy", "GEO...", "Подключаю Smart Geo-Bypass...", "Тихий WARP HTTP/2 (без открытия браузера)");
                        var (kickOk, kickMsg) = await KickGeoBypassService.StartAsync(
                            _settings.PsiphonPath,
                            prog,
                            default,
                            _settings.GeoBypassDomains,
                            _settings.ChainPsiphonViaWarpProxy,
                            _settings.WarpProxyPort,
                            allowGuiPsiphon: false,
                            autoPromoteOnKick: _settings.AutoPromoteGeoOnKick,
                            egressRegion: _settings.PsiphonEgressRegion);
                        if (!kickOk) Log(kickMsg);
                    }
                    finally { _kickAutoStartInFlight = false; }
                }
                if (_settings.AutoGameUdpTunnel && !GameTunnelService.IsRunning)
                {
                    _gameTunnelAutoAttempted = false;
                    _ = EnsureAutoGameTunnelIfGamesFoundAsync();
                }
                await RefreshSimpleAsync(runProbes: true);
            }
            finally
            {
                BtnSimplePower.IsEnabled = true;
                BtnSimpleFix.IsEnabled = true;
            }
        }
        else
        {
            if (zapretOn && !EnsureAdminForAction()) return;
            BtnSimplePower.IsEnabled = false;
            try
            {
                SetSimplePowerVisual("busy", "СТОП...", "Выключаю защиту...", "");
                _kickAutoStartAttempted = false;
                VpnHybridService.StopHybridProxy(_settings.EnableSystemProxyInHybrid);
                _torService.Stop();
                GameTunnelService.Stop();
                KickGeoBypassService.Stop();
                PsiphonCoreService.Stop();
                UsqueService.Stop();
                PsiphonService.Stop();
                if (zapretOn) await ZapretServiceManager.StopServiceAsync();
                await RefreshSimpleAsync(runProbes: false);
                TxtSimpleFooter.Text = "Не подключено.";
            }
            finally { BtnSimplePower.IsEnabled = true; }
        }
    }

    private async void BtnSimpleFix_Click(object sender, RoutedEventArgs e)
    {
        if (!HasCore)
        {
            try
            {
                using var browser = Process.Start(new ProcessStartInfo(
                    "https://github.com/Flowseal/zapret-discord-youtube/releases/latest") { UseShellExecute = true });
            }
            catch (Exception ex) { MessageBox.Show(ex.Message, "Скачать zapret2"); }
            return;
        }
        if (!EnsureAdminForAction()) return;
        BtnSimpleFix.IsEnabled = false;
        BtnSimplePower.IsEnabled = false;
        try
        {
            SetSimplePowerVisual("busy", "ЧИНИМ...", "Подбираю лучший режим...", "Не закрывайте окно (20–40 сек)");
            var prog = new Progress<string>(line =>
            {
                TxtSimpleFooter.Text = line;
                TxtFooterLog.Text = line;
            });
            var (_, summary) = await RescueCascadeService.RunCascadeAsync(
                _settings, _torService, true, true, true, _settings.TorTransport, TxtTorBridges.Text, prog);
            TxtSimpleFooter.Text = summary;
            await RefreshSimpleAsync(runProbes: true);
        }
        finally
        {
            BtnSimpleFix.IsEnabled = true;
            BtnSimplePower.IsEnabled = true;
        }
    }

    private async void BtnSimpleBackup_Click(object sender, RoutedEventArgs e)
    {
        if (KickGeoBypassService.IsRunning && KickGeoBypassService.HasNonRuEgress)
        {
            _kickAutoStartAttempted = true;
            KickGeoBypassService.Stop();
            TxtSimpleFooter.Text = "Смена региона (Psiphon) выключена.";
            await RefreshSimpleAsync(runProbes: false);
            return;
        }
        if (PsiphonService.IsRunning)
        {
            PsiphonService.Stop();
            TxtSimpleFooter.Text = "Psiphon выключен.";
            await RefreshSimpleAsync(runProbes: false);
            return;
        }
        if (_torService.IsRunning)
        {
            _torService.Stop();
            TxtSimpleFooter.Text = "Резервный канал Tor выключен.";
            await RefreshSimpleAsync(runProbes: false);
            return;
        }

        // Hidden Smart Split-PAC Psiphon (zero Psiphon window; games/YouTube/Twitch/.ru stay DIRECT)
        var psiphonExe = PsiphonService.FindPsiphonExe(_settings.PsiphonPath);
        if (!string.IsNullOrEmpty(psiphonExe))
        {
            if (!ConfirmDesktopClient()) return;
            BtnSimpleBackup.IsEnabled = false;
            _kickAutoStartInFlight = true;
            try
            {
                SetSimplePowerVisual("busy", "РЕГИОН...", "Подключаю смену региона...", "Запуск внешнего клиента");
                var prog = new Progress<string>(msg =>
                {
                    TxtSimpleFooter.Text = msg;
                    TxtKickBypassStatus.Text = msg;
                });
                var (ok, msg) = await KickGeoBypassService.StartAsync(
                    _settings.PsiphonPath,
                    prog,
                    default,
                    _settings.GeoBypassDomains,
                    _settings.ChainPsiphonViaWarpProxy,
                    _settings.WarpProxyPort,
                    allowGuiPsiphon: true,
                    autoPromoteOnKick: _settings.AutoPromoteGeoOnKick,
                    egressRegion: _settings.PsiphonEgressRegion);
                Log(msg);
                if (ok)
                {
                    await RefreshSimpleAsync(runProbes: false);
                    return;
                }
                if (string.IsNullOrEmpty(TorService.FindTorExe()))
                {
                    MessageBox.Show(msg, "Смена региона", MessageBoxButton.OK, MessageBoxImage.Warning);
                    await RefreshSimpleAsync(runProbes: false);
                    return;
                }
                Log($"Скрытый Psiphon не подключился ({msg}) — пробую Tor...");
            }
            catch (Exception ex)
            {
                Log($"Скрытый Psiphon ошибка ({ex.Message}) — пробую Tor...");
            }
            finally
            {
                _kickAutoStartInFlight = false;
                BtnSimpleBackup.IsEnabled = true;
            }
        }

        try
        {
            var msg = _torService.Start(_settings.TorTransport, _settings.TorSocksPort, _settings.TorHttpPort, TxtTorBridges.Text, setSystemHttpProxy: true);
            TxtSimpleFooter.Text = "Резервный канал Tor запускается (подождите 20–90 сек)...";
            Log(msg);
            await RefreshSimpleAsync(runProbes: false);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Смена региона", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void BtnSimpleRefresh_Click(object sender, RoutedEventArgs e)
    {
        if (!KickGeoBypassService.IsRunning) _kickAutoStartAttempted = false;
        await RefreshSimpleAsync(runProbes: true);
    }

    private static Drawing.Icon CreateDotIcon(Drawing.Color fill)
    {
        using var bmp = new Drawing.Bitmap(32, 32);
        using (var g = Drawing.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Drawing.Color.Transparent);
            using var bg = new Drawing.SolidBrush(Drawing.Color.FromArgb(20, 28, 43));
            g.FillEllipse(bg, 1, 1, 30, 30);
            using var pen = new Drawing.Pen(Drawing.Color.FromArgb(226, 232, 240), 2f);
            g.DrawEllipse(pen, 2, 2, 28, 28);
            using var brush = new Drawing.SolidBrush(fill);
            g.FillEllipse(brush, 7, 7, 18, 18);
        }
        var hIcon = bmp.GetHicon();
        try
        {
            using var tmp = Drawing.Icon.FromHandle(hIcon);
            return (Drawing.Icon)tmp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private void Log(string msg)
    {
        TxtFooterLog.Text = msg;
        TxtFooterTime.Text = DateTime.Now.ToString("HH:mm:ss");
        if (TxtSimpleFooter != null) TxtSimpleFooter.Text = msg;
    }

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        PageOverview.Visibility = NavOverview.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageStrategies.Visibility = NavStrategies.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageSettings.Visibility = NavSettings.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageLists.Visibility = NavLists.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageGames.Visibility = NavGames.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageDiagnostics.Visibility = NavDiagnostics.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageHybrid.Visibility = NavHybrid.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageRescue.Visibility = NavRescue.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

        TxtHeaderTitle.Text = sender switch
        {
            _ when sender == NavOverview => "Обзор системы",
            _ when sender == NavStrategies => "Стратегии и тесты",
            _ when sender == NavSettings => "Настройки zapret2",
            _ when sender == NavLists => "Списки и игры",
            _ when sender == NavGames => "Мои игры (автообнаружение)",
            _ when sender == NavDiagnostics => "Диагностика сети",
            _ when sender == NavHybrid => "Гибрид и VPN",
            _ when sender == NavRescue => "Спасение (Tor / Offline)",
            _ => "ZapretHub"
        };

        if (sender == NavLists)
            UpdateCoreControls();
        if (sender == NavDiagnostics)
            _ = RefreshDnsHealthUiAsync();
    }

    private async Task RefreshDnsHealthUiAsync()
    {
        using var cts = new CancellationTokenSource();
        var oldCts = Interlocked.Exchange(ref _dnsRefreshCts, cts);
        try { oldCts?.Cancel(); } catch { }

        try
        {
            TxtDnsHealthSummary.Text = "Проверяю перехват DNS и DoH (Xbox-DNS)...";
            var rep = await DnsGuardService.CheckDnsHealthAsync(cts.Token);
            if (cts.IsCancellationRequested || _exiting) return;
            var adapter = string.IsNullOrWhiteSpace(rep.ActiveAdapterName) ? "не найден" : rep.ActiveAdapterName;
            var curDns = rep.CurrentAdapterDns.Length > 0 ? string.Join(", ", rep.CurrentAdapterDns) : "авто/нет";
            TxtDnsHealthSummary.Text = $"{rep.Summary}  •  Адаптер: {adapter} ({curDns})";
            TxtDnsHealthSummary.Foreground = rep.NeedsXboxDohFix
                ? (System.Windows.Media.Brush)FindResource("WarningBrush")
                : (System.Windows.Media.Brush)FindResource("SuccessBrush");
            TxtDnsHealthDetail.Text = rep.Recommendation;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!cts.IsCancellationRequested && !_exiting)
                TxtDnsHealthSummary.Text = $"Ошибка проверки DNS: {ex.Message}";
        }
        finally
        {
            Interlocked.CompareExchange(ref _dnsRefreshCts, null, cts);
        }
    }

    private async Task RefreshAllAsync()
    {
        var dir = _settings.ZapretDir;
        var customVpn = _settings.CustomVpnPath;
        var modeTag = InstallService.IsInstalled ? "  •  Установлен" : (ConfigService.IsPortableMode ? "  •  Автономный режим" : "");
        TxtHeaderSub.Text = $"Папка zapret2: {dir}{modeTag}";
        UpdateCoreControls();

        // Offload disk/SCM/regex work and run WARP CLI queries concurrently off the UI thread
        var tLocal = Task.Run(() => (
            Status: ZapretServiceManager.GetStatus(dir),
            LocalVer: ZapretUpdaterService.GetLocalVersion(dir),
            Fakes: ZapretServiceManager.ListFakeFiles(dir),
            Strategies: ZapretServiceManager.ListStrategies(dir),
            Reports: DiagnosticsService.LoadTestReports(dir),
            Conflicts: DiagnosticsService.ScanConflicts(dir)
        ));
        var tVpns = VpnHybridService.DetectVpnClientsAsync(customVpn);
        var tWarpSettings = VpnHybridService.GetWarpSettingsSummaryAsync();
        await Task.WhenAll(tLocal, tVpns, tWarpSettings);

        var (st, localVer, fakes, strategies, reports, conflicts) = tLocal.Result;
        var vpns = tVpns.Result;
        var (wMode, wProto, wMasque) = tWarpSettings.Result;

        UpdateAdminBadge(st.IsAdmin);

        TxtSvcState.Text = st.ServiceState;
        TxtSvcState.Foreground = st.ServiceState.Equals("Running", StringComparison.OrdinalIgnoreCase)
            ? (System.Windows.Media.Brush)FindResource("SuccessBrush")
            : (System.Windows.Media.Brush)FindResource("WarningBrush");
        TxtWinwsPid.Text = st.Winws2Pid.HasValue ? $"winws2.exe PID: {st.Winws2Pid}" : "winws2.exe: не запущен";
        TxtStrategyName.Text = st.StrategyName;
        TxtWinDivert.Text = $"WinDivert: {st.WinDivertState}";
        TxtIpsetStat.Text = $"{st.IpsetMode} ({st.IpsetCount})";
        TxtGfStat.Text = $"GameFilter: {st.GameFilterMode}";
        TxtIpsetDetails.Text = $"Текущий режим: {st.IpsetMode} • записей: {st.IpsetCount}. Режим loaded безопаснее; any охватывает все внешние IP.";

        // Settings fields
        SelectComboItem(CmbGameFilterMode, st.GameFilterMode);
        TxtGfTcp.Text = st.GameFilterTcp;
        TxtGfUdp.Text = st.GameFilterUdp;
        SelectComboItem(CmbYoutubeWs, st.YoutubeWsMode);
        ChkZapretAutoUpdate.IsChecked = st.CheckUpdatesEnabled;
        TxtUpdateVersionInfo.Text = _lastUpdateCheck != null && string.IsNullOrEmpty(_lastUpdateCheck.Error)
            ? $"Локальная версия: {localVer} • Последняя на GitHub: {_lastUpdateCheck.LatestVersion}" + (_lastUpdateCheck.HasUpdate ? " (доступно обновление!)" : " (актуальна)")
            : $"Локальная версия: {localVer} • Последняя на GitHub: не проверялась";

        CmbFakeDiscord.ItemsSource = fakes;
        CmbFakeGame.ItemsSource = fakes;
        CmbFakeDiscord.SelectedItem = fakes.FirstOrDefault(f => f.BaseName.Equals(st.ActiveDiscordFake, StringComparison.OrdinalIgnoreCase));
        CmbFakeGame.SelectedItem = fakes.FirstOrDefault(f => f.BaseName.Equals(st.ActiveGameFake, StringComparison.OrdinalIgnoreCase));

        // Strategies & reports
        GridStrategies.ItemsSource = strategies;
        GridReports.ItemsSource = reports;
        if (reports.Count > 0 && GridReports.SelectedIndex < 0) GridReports.SelectedIndex = 0;

        // Lists overlaps
        RefreshOverlapBanner();

        // Conflicts
        GridConflicts.ItemsSource = conflicts;

        // VPN
        GridVpns.ItemsSource = vpns;
        var warp = vpns.FirstOrDefault(v => v.Id == "warp");
        var warpConnected = warp?.Status.Equals("Connected", StringComparison.OrdinalIgnoreCase) == true;
        TxtWarpCoexistInfo.Text = $"Статус: {warp?.Status ?? "—"} • Режим: {wMode} • Протокол: {wProto} • {wMasque}";
        var warpIsProxy = wMode.Equals("Proxy", StringComparison.OrdinalIgnoreCase) || wMode.Contains("Proxy", StringComparison.OrdinalIgnoreCase);
        var warpIsDoh = wMode.Equals("DnsOverHttps", StringComparison.OrdinalIgnoreCase) || wMode.Equals("DoH", StringComparison.OrdinalIgnoreCase) || wMode.Equals("DnsOverTls", StringComparison.OrdinalIgnoreCase);
        TxtVpnStat.Text = warpConnected
            ? (warpIsProxy ? $"WARP Proxy :{_settings.WarpProxyPort}" : (warpIsDoh ? "WARP DoH" : "WARP Full"))
            : "WARP откл.";
        TxtProxyStat.Text = VpnHybridService.IsProxyCoreRunning ? $"Split-прокси: :{_settings.LocalProxyPort}" : "Split-прокси: выкл.";
        TxtKickBypassStatus.Text = KickGeoBypassService.LastStatus;

        var zapretRunning = st.ServiceState.Equals("Running", StringComparison.OrdinalIgnoreCase) || st.Winws2Pid.HasValue;
        _currentMode = (zapretRunning, VpnHybridService.IsProxyCoreRunning, warpConnected, warpIsProxy, warpIsDoh) switch
        {
            (_, _, true, false, false) => ActiveMode.FullVpn,
            (true, true, _, _, _) => ActiveMode.Hybrid,
            (true, _, true, true, _) => ActiveMode.Hybrid,
            (true, false, _, _, _) => ActiveMode.ZapretOnly,
            _ => ActiveMode.Off
        };

        var tip = _currentMode switch
        {
            ActiveMode.ZapretOnly => $"ZapretHub: {st.StrategyName}",
            ActiveMode.Hybrid => $"ZapretHub: Гибрид ({st.StrategyName} + Proxy)",
            ActiveMode.FullVpn => "ZapretHub: Полный VPN",
            _ => "ZapretHub: Выключено"
        };
        UpdateTrayColor(_currentMode, tip);
        Log($"Статус обновлён: {tip}");
    }

    private void UpdateAdminBadge(bool isAdmin)
    {
        if (isAdmin)
        {
            AdminBadge.Background = GetFrozenBrush(14, 46, 36);
            AdminBadge.BorderBrush = GetFrozenBrush(16, 185, 129);
            TxtAdminBadge.Text = "Администратор";
            TxtAdminBadge.Foreground = GetFrozenBrush(110, 231, 183);
            BtnElevate.Visibility = Visibility.Collapsed;
        }
        else
        {
            AdminBadge.Background = GetFrozenBrush(43, 29, 36);
            AdminBadge.BorderBrush = GetFrozenBrush(159, 18, 57);
            TxtAdminBadge.Text = "Обычные права";
            TxtAdminBadge.Foreground = GetFrozenBrush(253, 164, 175);
            BtnElevate.Visibility = Visibility.Visible;
        }
    }

    private bool EnsureAdminForAction()
    {
        if (ZapretServiceManager.IsAdministrator()) return true;
        var res = MessageBox.Show(
            "Для управления службой Windows и WinDivert нужны права администратора.\nПерезапустить ZapretHub от имени администратора?",
            "Нужны права администратора",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (res == MessageBoxResult.Yes)
        {
            try
            {
                ZapretServiceManager.RelaunchAsAdmin();
                ExitApp();
            }
            catch (Exception ex) { MessageBox.Show(ex.Message, "Ошибка UAC"); }
        }
        return false;
    }

    private void RefreshOverlapBanner()
    {
        if (!HasCore)
        {
            OverlapBanner.Visibility = Visibility.Collapsed;
            return;
        }
        var overlaps = ListsService.FindHostlistOverlaps(_settings.ZapretDir);
        if (overlaps.Count > 0)
        {
            OverlapBanner.Visibility = Visibility.Visible;
            TxtOverlapBanner.Text = $"Конфликт списков: {string.Join(", ", overlaps)} присутствуют одновременно в list-general*.txt и list-exclude*.txt (исключение перекрывает включение!).";
        }
        else
        {
            OverlapBanner.Visibility = Visibility.Collapsed;
        }
    }

    private static void SelectComboItem(System.Windows.Controls.ComboBox cmb, string value)
    {
        foreach (var item in cmb.Items)
        {
            if (item is ComboBoxItem cbi && string.Equals(cbi.Content?.ToString(), value, StringComparison.OrdinalIgnoreCase))
            {
                cmb.SelectedItem = cbi;
                return;
            }
        }
    }

    private static void SelectComboTag(System.Windows.Controls.ComboBox cmb, string tagValue)
    {
        foreach (var item in cmb.Items)
        {
            if (item is ComboBoxItem cbi && string.Equals(cbi.Tag?.ToString() ?? "", tagValue ?? "", StringComparison.OrdinalIgnoreCase))
            {
                cmb.SelectedItem = cbi;
                return;
            }
        }
        if (cmb.Items.Count > 0) cmb.SelectedIndex = 0;
    }

    // === MODE SWITCHERS ===
    private async void BtnModeOff_Click(object sender, RoutedEventArgs e) => await SwitchToOffAsync();
    private async void BtnModeZapret_Click(object sender, RoutedEventArgs e) => await SwitchToZapretOnlyAsync();
    private async void BtnModeHybrid_Click(object sender, RoutedEventArgs e) => await SwitchToHybridAsync();
    private async void BtnModeVpn_Click(object sender, RoutedEventArgs e) => await SwitchToFullVpnAsync();

    private async Task SwitchToOffAsync()
    {
        if (!EnsureAdminForAction()) return;
        VpnHybridService.StopHybridProxy(_settings.EnableSystemProxyInHybrid);
        _torService.Stop();
        GameTunnelService.Stop();
        KickGeoBypassService.Stop();
        PsiphonCoreService.Stop();
        UsqueService.Stop();
        PsiphonService.Stop();
        await ZapretServiceManager.StopServiceAsync();
        await VpnHybridService.WarpDisconnectAsync();
        await RefreshAllAsync();
        Log("Режим «Выключено» активирован.");
    }

    private async Task SwitchToZapretOnlyAsync(bool refreshAfter = true)
    {
        if (!HasCore)
        {
            await ChooseZapretDirAsync();
            return;
        }
        if (!EnsureAdminForAction()) return;
        VpnHybridService.StopHybridProxy(_settings.EnableSystemProxyInHybrid);
        await VpnHybridService.WarpDisconnectAsync();
        var st = ZapretServiceManager.GetStatus(_settings.ZapretDir);
        var needsRebind = ZapretServiceManager.IsWinDivertStale(_settings.ZapretDir) || ZapretServiceManager.IsZapretServiceStale(_settings.ZapretDir);
        if (st.ServiceInstalled && !needsRebind)
            await ZapretServiceManager.StartServiceAsync();
        else
        {
            var exp = Path.Combine(_settings.ZapretDir, "general (EXP).bat");
            var fallback = ZapretServiceManager.ListStrategies(_settings.ZapretDir).FirstOrDefault()?.FullPath;
            var target = File.Exists(exp) ? exp : fallback;
            if (target != null) await ZapretServiceManager.InstallOrReinstallServiceAsync(_settings.ZapretDir, target);
        }
        if (refreshAfter)
            await RefreshAllAsync();
        Log("Режим «Только zapret2» активен.");
    }

    private async Task SwitchToHybridAsync()
    {
        if (!EnsureAdminForAction()) return;
        await VpnHybridService.WarpDisconnectAsync();
        await ZapretServiceManager.StartServiceAsync();

        var uri = DpapiSecretStore.LoadProxyUri();
        if (string.IsNullOrWhiteSpace(uri) || string.IsNullOrWhiteSpace(_settings.ProxyCorePath))
        {
            NavHybrid.IsChecked = true;
            Log("Для гибрида укажите URI прокси и путь к sing-box.exe во вкладке «Гибрид / VPN».");
            await RefreshAllAsync();
            return;
        }
        try
        {
            var msg = VpnHybridService.StartHybridProxy(_settings, uri);
            TxtProxyFeedback.Text = msg;
            Log(msg);
        }
        catch (Exception ex)
        {
            TxtProxyFeedback.Text = ex.Message;
            MessageBox.Show(ex.Message, "Гибридный прокси", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        await RefreshAllAsync();
    }

    private async Task SwitchToFullVpnAsync()
    {
        if (!EnsureAdminForAction()) return;
        VpnHybridService.StopHybridProxy(_settings.EnableSystemProxyInHybrid);
        _torService.Stop();
        GameTunnelService.Stop();
        KickGeoBypassService.Stop();
        PsiphonCoreService.Stop();
        UsqueService.Stop();
        PsiphonService.Stop();
        await ZapretServiceManager.StopServiceAsync();
        await VpnHybridService.SetWarpModeAsync("warp");
        var res = await VpnHybridService.WarpConnectAsync();
        Log($"Полный VPN: zapret2 остановлен. {res}");
        await RefreshAllAsync();
    }

    // === HEADER & OVERVIEW HANDLERS ===
    private void BtnElevate_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            ZapretServiceManager.RelaunchAsAdmin();
            ExitApp();
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Ошибка"); }
    }

    private async void BtnRefresh_Click(object sender, RoutedEventArgs e) => await RefreshAllAsync();

    private void ChkTrayOpt_Click(object sender, RoutedEventArgs e)
    {
        _settings.MinimizeToTray = ChkMinToTray.IsChecked == true;
        _settings.StartMinimized = ChkStartMin.IsChecked == true;
        ConfigService.Save(_settings);
    }

    private async void ChkAutostart_Click(object sender, RoutedEventArgs e)
    {
        var enabled = sender == ChkSimpleAutostart
            ? ChkSimpleAutostart.IsChecked == true
            : ChkAutostart.IsChecked == true;
        ChkAutostart.IsEnabled = false;
        ChkSimpleAutostart.IsEnabled = false;
        try
        {
            await InstallService.SetAutostartAsync(enabled);
            ChkAutostart.IsChecked = enabled;
            ChkSimpleAutostart.IsChecked = enabled;
            Log(enabled
                ? "Автозапуск с Windows включён (тихий старт в трей без UAC)."
                : "Автозапуск с Windows выключен.");
        }
        catch (Exception ex)
        {
            var actual = await InstallService.IsAutostartEnabledAsync();
            ChkAutostart.IsChecked = actual;
            ChkSimpleAutostart.IsChecked = actual;
            MessageBox.Show($"Не удалось изменить автозапуск: {ex.Message}", "Автозапуск", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            ChkAutostart.IsEnabled = true;
            ChkSimpleAutostart.IsEnabled = true;
        }
    }

    private async void BtnInstallPc_Click(object sender, RoutedEventArgs e)
    {
        if (InstallService.IsInstalled)
        {
            MessageBox.Show("Эта копия ZapretHub уже установлена в Program Files\\ZapretHub.", "Установка", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var autostart = sender == BtnAdvInstallPc
            ? ChkAutostart.IsChecked == true
            : ChkSimpleAutostart.IsChecked == true;
        var msgText =
            "Установить полноценную версию ZapretHub на ПК?\n\n" +
            $"• Папка: {InstallService.DefaultInstallDir}\n" +
            "• Настройки и ключи перенесутся в %LocalAppData%\\ZapretHub\\\n" +
            "• Создадутся ярлыки в меню «Пуск» и на Рабочем столе\n" +
            "• Добавится запись удаления в «Приложения и возможности»\n" +
            "• Службы zapret / WinDivert автоматически перепривяжутся\n" +
            $"• Автозапуск с Windows: {(autostart ? "включить" : "не включать")} (можно поменять в любой момент)\n\n" +
            "После установки запустится установленная копия, а portable-окно закроется.";
        if (MessageBox.Show(msgText, "Установка ZapretHub на ПК", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        if (!ZapretServiceManager.IsAdministrator())
        {
            try
            {
                InstallService.LaunchElevatedInstall(createDesktopShortcut: true, enableAutostart: autostart);
                ExitApp();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Не удалось запустить установку от имени администратора: {ex.Message}", "Установка", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            return;
        }

        BtnSimpleInstall.IsEnabled = false;
        BtnSimpleInstall.Content = "⏳ Устанавливаю...";
        BtnAdvInstallPc.IsEnabled = false;
        try
        {
            var prog = new Progress<string>(msg =>
            {
                TxtSimpleFooter.Text = msg;
                Log(msg);
            });
            var (ok, resMsg) = await InstallService.InstallFromCurrentAsync(createDesktopShortcut: true, enableAutostart: autostart, prog);
            if (ok)
            {
                ExitApp();
            }
            else
            {
                MessageBox.Show(resMsg, "Ошибка установки", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        finally
        {
            BtnSimpleInstall.Content = "⬇ Установить на ПК";
            BtnSimpleInstall.IsEnabled = true;
            BtnAdvInstallPc.IsEnabled = true;
        }
    }

    private void UpdateGeoOverview()
    {
        var running = KickGeoBypassService.IsRunning;
        var location = running ? KickGeoBypassService.EgressLocation : "";
        OverviewGeo.Text = running
            ? (string.IsNullOrWhiteSpace(location) ? "Подключение…" : location)
            : PsiphonService.IsRunning ? "Psiphon" : "Выключена";
    }

    private bool ConfirmDesktopClient() =>
        MessageBox.Show(this, "Разрешить запуск Psiphon? Внешний клиент может открыть вкладку браузера.",
            "Запуск Psiphon", MessageBoxButton.YesNo, MessageBoxImage.Question,
            MessageBoxResult.No) == MessageBoxResult.Yes;

    private void UpdateGameTunnelUi(string status)
    {
        var running = GameTunnelService.IsRunning;
        OverviewGame.Text = running ? "Запущен" : "Выключен";
        if (TxtGameTunnelStatus != null)
            TxtGameTunnelStatus.Text = $"Статус: {status}";
        if (BtnAdvGameTunnel != null)
            BtnAdvGameTunnel.Content = running ? "⏹ Остановить туннель" : "🎮 Включить туннель";

    }

    private async Task EnsureAutoGameTunnelIfGamesFoundAsync()
    {
        if (_gameTunnelAutoAttempted || _gameTunnelAutoInFlight || GameTunnelService.IsRunning) return;
        _gameTunnelAutoAttempted = true;
        _gameTunnelAutoInFlight = true;
        try
        {
            var games = await Task.Run(GameTunnelService.FindGamesRequiringTunnel);
            if (games.Count == 0)
            {
                Log("Игровой туннель AWS/EA не запускался: Fortnite/Battlefield/Apex на ПК не обнаружены.");
                return;
            }

            var gameList = string.Join(", ", games.Take(3));
            if (!ZapretServiceManager.IsAdministrator())
            {
                var hint = $"Найдены {gameList} — запустите от админа для игрового туннеля AWS/EA.";
                Log(hint);
                if (TxtGameTunnelStatus != null) TxtGameTunnelStatus.Text = $"Статус: {hint}";
                return;
            }

            if (GameTunnelService.IsCloudflareWarpTunActive())
            {
                Log($"Найдены {gameList}, но активен системный Cloudflare WARP TUN — автозапуск игрового туннеля пропущен.");
                return;
            }

            var prog = new Progress<string>(m =>
            {
                if (TxtGameTunnelStatus != null) TxtGameTunnelStatus.Text = $"Статус: {m}";
                if (_settings.SimpleMode) TxtSimpleFooter.Text = m;
            });
            var (ok, msg) = await GameTunnelService.StartAsync(_settings.ZapretDir, _settings.GameTunnelExtraCidrs, prog);
            Log(ok
                ? $"Игровой туннель AWS/EA автозапущен ({gameList}): {msg}"
                : $"Автозапуск игрового туннеля AWS/EA ({gameList}): {msg}");
            UpdateGameTunnelUi(GameTunnelService.LastStatus);
        }
        catch (Exception ex)
        {
            Log($"Игровой туннель AWS/EA ошибка: {ex.Message}");
        }
        finally
        {
            _gameTunnelAutoInFlight = false;
        }
    }

    private async void BtnGameTunnel_Click(object sender, RoutedEventArgs e)
    {
        if (GameTunnelService.IsRunning)
        {
            BtnAdvGameTunnel.IsEnabled = false;
            try
            {
                await Task.Run(GameTunnelService.Stop);
                TxtSimpleFooter.Text = "Игровой туннель остановлен.";
                Log("Игровой туннель AWS/EA остановлен, маршруты удалены.");
            }
            finally
            {
                BtnAdvGameTunnel.IsEnabled = true;
                UpdateGameTunnelUi(GameTunnelService.LastStatus);
            }
            return;
        }

        if (!EnsureAdminForAction()) return;

        BtnAdvGameTunnel.IsEnabled = false;
        try
        {
            var prog = new Progress<string>(m =>
            {
                TxtSimpleFooter.Text = m;
                if (TxtGameTunnelStatus != null) TxtGameTunnelStatus.Text = $"Статус: {m}";
            });
            var (ok, msg) = await GameTunnelService.StartAsync(_settings.ZapretDir, _settings.GameTunnelExtraCidrs, prog);
            TxtSimpleFooter.Text = msg;
            Log(msg);
            if (!ok)
                MessageBox.Show(msg, "Игровой туннель (AWS/EA)", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            BtnAdvGameTunnel.IsEnabled = true;
            UpdateGameTunnelUi(GameTunnelService.LastStatus);
        }
    }

    private void ChkAutoGameTunnel_Click(object sender, RoutedEventArgs e)
    {
        _settings.AutoGameUdpTunnel = ChkAutoGameTunnel.IsChecked == true;
        ConfigService.Save(_settings);
    }

    private void BtnOpenGameIpset_Click(object sender, RoutedEventArgs e)
    {
        var path = GameTunnelService.FindIpsetGamePath(_settings.ZapretDir);
        if (!File.Exists(path))
        {
            MessageBox.Show($"Файл не найден: {path}", "ipset-game-eu.txt", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        try
        {
            using var p = Process.Start(new ProcessStartInfo("notepad.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Открытие файла"); }
    }

    private void BtnUninstallPc_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            InstallService.LaunchElevatedUninstall(quiet: false);
            ExitApp();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Не удалось запустить удаление: {ex.Message}", "Удаление ZapretHub", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void BtnSvcStart_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureAdminForAction()) return;
        var (_, log) = await ZapretServiceManager.StartServiceAsync();
        Log(log);
        await RefreshAllAsync();
    }

    private async void BtnSvcStop_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureAdminForAction()) return;
        var (_, log) = await ZapretServiceManager.StopServiceAsync();
        Log(log);
        await RefreshAllAsync();
    }

    private async void BtnSvcReinstallCurrent_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureAdminForAction()) return;
        var st = ZapretServiceManager.GetStatus(_settings.ZapretDir);
        var bat = Path.Combine(_settings.ZapretDir, st.StrategyName + ".bat");
        if (!File.Exists(bat))
        {
            MessageBox.Show($"Файл текущей стратегии не найден: {bat}\nВыберите стратегию во вкладке «Стратегии и тесты».", "ZapretHub");
            return;
        }
        Log($"Переустанавливаю {st.StrategyName}...");
        var (ok, log) = await ZapretServiceManager.InstallOrReinstallServiceAsync(_settings.ZapretDir, bat);
        Log(ok ? $"Служба переустановлена и запущена ({st.StrategyName})." : $"Ошибка: {log}");
        await RefreshAllAsync();
    }

    private async void BtnSvcRemove_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureAdminForAction()) return;
        var confirm = MessageBox.Show("Удалить службы zapret и WinDivert?", "Подтверждение", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;
        var (_, log) = await ZapretServiceManager.RemoveServicesAsync();
        Log(log);
        await RefreshAllAsync();
    }

    private void BtnOpenZapretDir_Click(object sender, RoutedEventArgs e)
    {
        if (!Directory.Exists(_settings.ZapretDir)) return;
        try
        {
            using var p = Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_settings.ZapretDir}\"") { UseShellExecute = true });
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Открытие папки"); }
    }

    private async void BtnBrowseZapretDir_Click(object sender, RoutedEventArgs e) => await ChooseZapretDirAsync();

    private async Task ChooseZapretDirAsync()
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = @"Выберите папку zapret2 с файлом bin\winws2.exe",
            InitialDirectory = HasCore ? _settings.ZapretDir : ConfigService.AppBaseDir
        };
        if (dlg.ShowDialog(this) != true) return;
        if (!ConfigService.HasZapretCore(dlg.FolderName))
        {
            MessageBox.Show(this, @"В выбранной папке нет bin\winws2.exe. Укажите корневую папку распакованного zapret2.",
                "Папка zapret2", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        _settings.ZapretDir = dlg.FolderName;
        ConfigService.Save(_settings);
        _lastUpdateCheck = null;
        CmbListFile.ItemsSource = null;
        ClearListEditor();
        _advancedDataLoaded = false;
        if (_settings.SimpleMode) await RefreshSimpleAsync(runProbes: false);
        else await RefreshAllAsync();
        Log("Папка zapret2 выбрана.");
    }

    private async void BtnQuickProbe_Click(object sender, RoutedEventArgs e) => await RunProbesAsync();
    private async void BtnRunFullProbe_Click(object sender, RoutedEventArgs e) => await RunProbesAsync();

    private async Task RunProbesAsync()
    {
        Log("Проверяю цели (полный GET до 64 КБ для детекта TCP 16–20КБ)...");
        TxtQuickProbeSummary.Text = "Проверка...";
        var results = await DiagnosticsService.RunLiveProbesAsync(_settings.ZapretDir);
        GridOverviewProbe.ItemsSource = results;
        GridDiagProbe.ItemsSource = results;
        var okCount = results.Count(r => r.IsOk);
        var freeze = results.Count(r => r.Status.Contains("FREEZE"));
        TxtQuickProbeSummary.Text = $"OK: {okCount}/{results.Count}" + (freeze > 0 ? $" • Заморозок 16–20КБ: {freeze}" : "");
        Log($"Проверка завершена: OK {okCount} из {results.Count}.");
    }

    // === STRATEGIES & TESTS ===
    private async void BtnInstallSelectedStrategy_Click(object sender, RoutedEventArgs e)
    {
        if (GridStrategies.SelectedItem is not StrategyInfo info)
        {
            MessageBox.Show("Выберите стратегию в таблице.", "ZapretHub");
            return;
        }
        if (!EnsureAdminForAction()) return;
        Log($"Устанавливаю стратегию {info.DisplayName}...");
        var (ok, log) = await ZapretServiceManager.InstallOrReinstallServiceAsync(_settings.ZapretDir, info.FullPath);
        Log(ok ? $"Установлена и запущена стратегия: {info.DisplayName}" : $"Ошибка установки: {log}");
        await RefreshAllAsync();
    }

    private async void BtnRunOfficialTest_Click(object sender, RoutedEventArgs e)
    {
        var st = ZapretServiceManager.GetStatus(_settings.ZapretDir);
        if (st.ServiceInstalled)
        {
            var r = MessageBox.Show(
                "Скрипт test zapret.ps1 требует временно удалить службу zapret перед запуском.\nУдалить службу и открыть окно тестов?",
                "Запуск тестов DPI / Standard",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (r != MessageBoxResult.Yes) return;
            if (!EnsureAdminForAction()) return;
            await ZapretServiceManager.RemoveServicesAsync();
            await RefreshAllAsync();
        }
        try
        {
            DiagnosticsService.LaunchOfficialBenchmark(_settings.ZapretDir);
            Log("Окно test zapret.ps1 запущено. Не закрывайте его крестиком, чтобы ipset восстановился!");
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Ошибка запуска тестов"); }
    }

    private void GridReports_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (GridReports.SelectedItem is TestReportRow row)
        {
            GridReportAnalytics.ItemsSource = DiagnosticsService.ParseAnalytics(row.FullPath);
        }
    }

    private async void BtnApplyReportWinner_Click(object sender, RoutedEventArgs e)
    {
        if (GridReports.SelectedItem is not TestReportRow row || string.IsNullOrWhiteSpace(row.BestStrategy))
        {
            MessageBox.Show("Выберите отчёт с указанным победителем.", "ZapretHub");
            return;
        }
        var bat = Path.GetFullPath(Path.Combine(_settings.ZapretDir, row.BestStrategy.Trim()));
        if (!FileIo.IsPathInsideDirectory(bat, _settings.ZapretDir) || !File.Exists(bat))
        {
            MessageBox.Show($"Не найден или недопустим файл победителя: {row.BestStrategy}", "ZapretHub");
            return;
        }
        if (!EnsureAdminForAction()) return;
        var (ok, log) = await ZapretServiceManager.InstallOrReinstallServiceAsync(_settings.ZapretDir, bat);
        Log(ok ? $"Применён победитель: {row.BestStrategy}" : $"Ошибка: {log}");
        await RefreshAllAsync();
    }

    // === SETTINGS ===
    private async void BtnIpsetLoaded_Click(object sender, RoutedEventArgs e) => await SwitchIpsetAsync("loaded");
    private async void BtnIpsetAny_Click(object sender, RoutedEventArgs e) => await SwitchIpsetAsync("any");
    private async void BtnIpsetNone_Click(object sender, RoutedEventArgs e) => await SwitchIpsetAsync("none");

    private async Task<bool> TryAutoRestartZapretAsync()
    {
        if (!ZapretServiceManager.IsAdministrator()) return false;
        var st = ZapretServiceManager.GetStatus(_settings.ZapretDir);
        if (!st.ServiceInstalled) return false;
        var strat = (string.IsNullOrWhiteSpace(st.StrategyName) || st.StrategyName == "—") ? "general (EXP)" : st.StrategyName;
        var bat = Path.Combine(_settings.ZapretDir, strat + ".bat");
        if (!File.Exists(bat)) bat = Path.Combine(_settings.ZapretDir, "general (EXP).bat");
        if (!File.Exists(bat)) return false;
        var (ok, _) = await ZapretServiceManager.InstallOrReinstallServiceAsync(_settings.ZapretDir, bat);
        return ok;
    }

    private async Task SwitchIpsetAsync(string mode)
    {
        try
        {
            ListsService.SetIpsetMode(_settings.ZapretDir, mode);
            var restarted = await TryAutoRestartZapretAsync();
            Log(restarted
                ? $"IPSet Filter → '{mode}' применён, служба zapret2 перезапущена автоматически."
                : $"IPSet Filter переключён в режим '{mode}'. Переустановите/перезапустите службу, чтобы winws2 перечитал файл.");
            await RefreshAllAsync();
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "IPSet Filter"); }
    }

    private void BtnValidateIpset_Click(object sender, RoutedEventArgs e)
    {
        var (total, v4, v6, bad) = ListsService.ValidateIpset(_settings.ZapretDir);
        TxtIpLookupResult.Text = $"Проверка CIDR: всего {total}, IPv4: {v4}, IPv6: {v6}, ошибок: {bad}";
        Log(TxtIpLookupResult.Text);
    }

    private void BtnCheckIpInIpset_Click(object sender, RoutedEventArgs e)
    {
        TxtIpLookupResult.Text = ListsService.FindIpInIpset(_settings.ZapretDir, TxtIpLookup.Text) ?? "";
    }

    private async void BtnAddCidr_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            ListsService.AddCidrToIpset(_settings.ZapretDir, TxtIpLookup.Text);
            TxtIpLookupResult.Text = $"CIDR {TxtIpLookup.Text.Trim()} добавлен в ipset-all.txt.";
            await RefreshAllAsync();
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Добавление CIDR"); }
    }

    private async void BtnSaveGameFilter_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var mode = (CmbGameFilterMode.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "udp";
            ZapretServiceManager.SaveGameFilter(_settings.ZapretDir, mode, TxtGfTcp.Text, TxtGfUdp.Text);
            var restarted = await TryAutoRestartZapretAsync();
            Log(restarted
                ? $"GameFilter → '{mode}' сохранён и автоматически применён (служба перезапущена)."
                : "GameFilter сохранён. Переустановите службу для применения новых портов.");
            await RefreshAllAsync();
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "GameFilter"); }
    }

    private async void BtnSaveYoutubeWs_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var mode = (CmbYoutubeWs.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "ws-disorder";
            ZapretServiceManager.SaveYoutubeWsMode(_settings.ZapretDir, mode);
            var restarted = await TryAutoRestartZapretAsync();
            Log(restarted
                ? $"YouTube WS → '{mode}' сохранён и автоматически применён."
                : $"YouTube WS сохранён ({mode}). Переустановите службу для применения.");
            await RefreshAllAsync();
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "YouTube WS"); }
    }

    private async void BtnApplyDiscordFake_Click(object sender, RoutedEventArgs e)
    {
        if (CmbFakeDiscord.SelectedItem is not FakeFileOption f) return;
        ZapretServiceManager.ReplaceActiveFake(_settings.ZapretDir, "ACTIVE_DISCORD_UDP.bin", f.FullPath);
        Log($"ACTIVE_DISCORD_UDP.bin заменён на {f.BaseName}. Перезапустите службу.");
        await RefreshAllAsync();
    }

    private async void BtnApplyGameFake_Click(object sender, RoutedEventArgs e)
    {
        if (CmbFakeGame.SelectedItem is not FakeFileOption f) return;
        ZapretServiceManager.ReplaceActiveFake(_settings.ZapretDir, "ACTIVE_GAME_UDP.bin", f.FullPath);
        Log($"ACTIVE_GAME_UDP.bin заменён на {f.BaseName}. Перезапустите службу.");
        await RefreshAllAsync();
    }

    private void ChkZapretAutoUpdate_Click(object sender, RoutedEventArgs e)
    {
        ZapretServiceManager.SetCheckUpdatesEnabled(_settings.ZapretDir, ChkZapretAutoUpdate.IsChecked == true);
        Log("Настройка автопроверки обновлений zapret сохранена.");
    }

    private void ChkHubUpdateOpts_Click(object sender, RoutedEventArgs e)
    {
        _settings.AutoCheckZapretUpdates = ChkHubAutoCheck.IsChecked == true;
        _settings.AutoUpdateZapretCore = ChkHubAutoInstall.IsChecked == true;
        _settings.AutoCheckAppUpdates = ChkAppAutoCheck.IsChecked == true;
        ConfigService.Save(_settings);
    }

    private async Task CheckAppUpdatesBackgroundAsync()
    {
        try
        {
            var res = await AppUpdaterService.CheckForAppUpdateAsync();
            if (_exiting) return;
            _lastAppUpdateCheck = res;
            if (!string.IsNullOrEmpty(res.Error))
            {
                TxtAppUpdateStatus.Text = res.Error;
                return;
            }
            TxtAppUpdateInfo.Text = $"Текущая версия: v{res.LocalVersion} • Последняя на GitHub: v{res.LatestVersion}" + (res.HasUpdate ? " (доступно обновление!)" : " (актуальна)");
            if (res.HasUpdate)
            {
                TxtSimpleAppUpdateBanner.Text = $"Доступна новая версия ZapretHub v{res.LatestVersion}";
                SimpleAppUpdateBanner.Visibility = Visibility.Visible;
                TxtAppUpdateStatus.Text = $"Найдена новая версия ZapretHub v{res.LatestVersion}. Нажмите «Обновить ZapretHub (SHA-256)».";
                Log($"Доступно обновление ZapretHub: v{res.LocalVersion} → v{res.LatestVersion}");
            }
            else
            {
                SimpleAppUpdateBanner.Visibility = Visibility.Collapsed;
                TxtAppUpdateStatus.Text = $"Установлена актуальная версия ZapretHub (v{res.LocalVersion}).";
            }
        }
        catch { }
    }

    private async void BtnCheckAppUpdate_Click(object sender, RoutedEventArgs e)
    {
        BtnCheckAppUpdate.IsEnabled = false;
        try
        {
            TxtAppUpdateStatus.Text = "Проверяю последний релиз ALEHANDROid/ZapretHub...";
            var res = await AppUpdaterService.CheckForAppUpdateAsync();
            _lastAppUpdateCheck = res;
            if (!string.IsNullOrEmpty(res.Error))
            {
                TxtAppUpdateStatus.Text = res.Error;
                Log(res.Error);
                return;
            }
            TxtAppUpdateInfo.Text = $"Текущая версия: v{res.LocalVersion} • Последняя на GitHub: v{res.LatestVersion}" + (res.HasUpdate ? " (доступно обновление!)" : " (актуальна)");
            if (res.HasUpdate)
            {
                TxtSimpleAppUpdateBanner.Text = $"Доступна новая версия ZapretHub v{res.LatestVersion}";
                SimpleAppUpdateBanner.Visibility = Visibility.Visible;
                TxtAppUpdateStatus.Text = $"Доступна v{res.LatestVersion} ({res.ZipName}). SHA-256: {(string.IsNullOrEmpty(res.ZipSha256) ? "отсутствует" : "будет проверен")}.";
            }
            else
            {
                SimpleAppUpdateBanner.Visibility = Visibility.Collapsed;
                TxtAppUpdateStatus.Text = $"Установлена последняя версия ZapretHub (v{res.LocalVersion}).";
            }
            Log(TxtAppUpdateStatus.Text);
        }
        finally { BtnCheckAppUpdate.IsEnabled = true; }
    }

    private async void BtnAppUpdateInstall_Click(object sender, RoutedEventArgs e)
    {
        BtnInstallAppUpdate.IsEnabled = false;
        BtnSimpleAppUpdate.IsEnabled = false;
        try
        {
            var info = _lastAppUpdateCheck;
            if (info == null || !string.IsNullOrEmpty(info.Error) || string.IsNullOrEmpty(info.ZipUrl))
            {
                info = await AppUpdaterService.CheckForAppUpdateAsync();
                _lastAppUpdateCheck = info;
            }
            if (!string.IsNullOrEmpty(info.Error))
            {
                TxtAppUpdateStatus.Text = info.Error;
                MessageBox.Show(info.Error, "Обновление ZapretHub", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (!info.HasUpdate)
            {
                MessageBox.Show($"У вас уже установлена последняя версия ZapretHub (v{info.LocalVersion}).", "Обновление ZapretHub", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var confirm = MessageBox.Show(
                $"Обновить ZapretHub с v{info.LocalVersion} до v{info.LatestVersion}?\n\nАрхив будет скачан по HTTPS, проверен по SHA-256, после чего приложение перезапустится. Все настройки, data\\ и пользовательские списки сохранятся.",
                "Обновление ZapretHub",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes) return;

            if (InstallService.IsInstalled && !EnsureAdminForAction()) return;

            var prog = new Progress<string>(msg =>
            {
                TxtAppUpdateStatus.Text = msg;
                TxtSimpleFooter.Text = msg;
                Log(msg);
            });
            var (ok, msg) = await AppUpdaterService.DownloadAndLaunchSelfUpdateAsync(info, prog);
            TxtAppUpdateStatus.Text = msg;
            Log(msg);
            if (ok)
            {
                ExitApp();
            }
            else
            {
                MessageBox.Show(msg, "Обновление ZapretHub", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        finally
        {
            BtnInstallAppUpdate.IsEnabled = true;
            BtnSimpleAppUpdate.IsEnabled = true;
        }
    }

    private void BtnGoToUpdates_Click(object sender, RoutedEventArgs e)
    {
        NavSettings.IsChecked = true;
    }

    private async Task CheckUpdatesBackgroundAsync(bool allowAutoInstall)
    {
        try
        {
            var res = await ZapretUpdaterService.CheckForUpdatesAsync(_settings.ZapretDir, _settings.ZapretUpdateMirrorUrl);
            if (_exiting) return;
            _lastUpdateCheck = res;
            if (!string.IsNullOrEmpty(res.Error))
            {
                TxtUpdateStatus.Text = res.Error;
                return;
            }
            TxtUpdateVersionInfo.Text = $"Локальная версия: {res.LocalVersion} • Последняя на GitHub: {res.LatestVersion}" + (res.HasUpdate ? " (доступно обновление!)" : " (актуальна)");
            if (res.HasUpdate)
            {
                TxtUpdateStatus.Text = $"Найдена новая версия zapret2: {res.LatestVersion}. Нажмите «Обновить ядро zapret2».";
                Log($"Доступно обновление zapret2: {res.LocalVersion} → {res.LatestVersion}");
                if (allowAutoInstall && ZapretServiceManager.IsAdministrator())
                {
                    await PerformCoreUpdateAsync(res);
                }
            }
            else
            {
                TxtUpdateStatus.Text = $"Установлена актуальная версия zapret2 ({res.LocalVersion}).";
            }
        }
        catch { }
    }

    private async void BtnCheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        BtnCheckUpdates.IsEnabled = false;
        try
        {
            TxtUpdateStatus.Text = "Проверяю последний релиз Flowseal/zapret-discord-youtube...";
            var res = await ZapretUpdaterService.CheckForUpdatesAsync(_settings.ZapretDir, _settings.ZapretUpdateMirrorUrl);
            _lastUpdateCheck = res;
            if (!string.IsNullOrEmpty(res.Error))
            {
                TxtUpdateStatus.Text = res.Error;
                Log(res.Error);
                return;
            }
            TxtUpdateVersionInfo.Text = $"Локальная версия: {res.LocalVersion} • Последняя на GitHub: {res.LatestVersion}" + (res.HasUpdate ? " (доступно обновление!)" : " (актуальна)");
            TxtUpdateStatus.Text = res.HasUpdate
                ? $"Доступна версия {res.LatestVersion} ({res.ZipName}). SHA-256: {(string.IsNullOrEmpty(res.ZipSha256) ? "нет в API" : "будет проверен")}."
                : $"Установлена последняя версия ({res.LocalVersion}).";
            Log(TxtUpdateStatus.Text);
        }
        finally
        {
            BtnCheckUpdates.IsEnabled = true;
        }
    }

    private async void BtnUpdateCore_Click(object sender, RoutedEventArgs e)
    {
        BtnUpdateCore.IsEnabled = false;
        try
        {
            var info = _lastUpdateCheck;
            if (info == null || !string.IsNullOrEmpty(info.Error) || string.IsNullOrEmpty(info.ZipUrl))
            {
                info = await ZapretUpdaterService.CheckForUpdatesAsync(_settings.ZapretDir, _settings.ZapretUpdateMirrorUrl);
                _lastUpdateCheck = info;
            }
            if (!string.IsNullOrEmpty(info.Error))
            {
                TxtUpdateStatus.Text = info.Error;
                MessageBox.Show(info.Error, "Обновление ядра");
                return;
            }
            if (!info.HasUpdate)
            {
                var r = MessageBox.Show($"Уже установлена версия {info.LocalVersion} (последняя: {info.LatestVersion}). Переустановить/обновить файлы ядра принудительно?",
                    "Обновление zapret2", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (r != MessageBoxResult.Yes) return;
            }
            await PerformCoreUpdateAsync(info);
        }
        finally
        {
            BtnUpdateCore.IsEnabled = true;
        }
    }

    private async Task PerformCoreUpdateAsync(UpdateCheckResult info)
    {
        var st = ZapretServiceManager.GetStatus(_settings.ZapretDir);
        if (st.ServiceInstalled && !EnsureAdminForAction()) return;
        var prog = new Progress<string>(msg =>
        {
            TxtUpdateStatus.Text = msg;
            Log(msg);
        });
        var (ok, msg) = await ZapretUpdaterService.UpdateZapretCoreAsync(_settings.ZapretDir, info, prog);
        TxtUpdateStatus.Text = msg;
        Log(ok ? "Ядро zapret2 успешно обновлено." : msg);
        await RefreshAllAsync();
        if (!ok) MessageBox.Show(msg, "Обновление ядра", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private async void BtnUpdateIpsetOnline_Click(object sender, RoutedEventArgs e)
    {
        BtnUpdateIpsetOnline.IsEnabled = false;
        try
        {
            TxtUpdateStatus.Text = "Скачиваю и объединяю ipset-service.txt с пользовательскими CIDR...";
            var (ok, msg) = await ZapretUpdaterService.UpdateIpsetMergeAsync(_settings.ZapretDir);
            TxtUpdateStatus.Text = msg;
            Log(msg);
            await RefreshAllAsync();
            if (!ok) MessageBox.Show(msg, "Обновление IPSet", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            BtnUpdateIpsetOnline.IsEnabled = true;
        }
    }

    private void BtnSaveMirror_Click(object sender, RoutedEventArgs e)
    {
        _settings.ZapretUpdateMirrorUrl = TxtMirrorUrl.Text.Trim();
        ConfigService.Save(_settings);
        Log("Резервное зеркало обновлений сохранено.");
    }

    private async void BtnUpdateOfflineZip_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "Архив zapret2 (*.zip)|*.zip|Все файлы (*.*)|*.*" };
        if (dlg.ShowDialog() != true) return;
        var st = ZapretServiceManager.GetStatus(_settings.ZapretDir);
        if (st.ServiceInstalled && !EnsureAdminForAction()) return;
        var prog = new Progress<string>(msg =>
        {
            TxtUpdateStatus.Text = msg;
            Log(msg);
        });
        var (ok, msg) = await ZapretUpdaterService.UpdateZapretFromLocalZipAsync(_settings.ZapretDir, dlg.FileName, prog);
        TxtUpdateStatus.Text = msg;
        Log(ok ? "Оффлайн-обновление успешно завершено." : msg);
        await RefreshAllAsync();
        MessageBox.Show(msg, "Оффлайн-обновление", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    // === RESCUE / TOR / PSIPHON / SUBSCRIPTIONS ===
    private void SaveTorSettingsFromUi()
    {
        _settings.TorTransport = (CmbTorTransport.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "snowflake";
        if (int.TryParse(TxtTorSocksPort.Text.Trim(), out var sp) && sp is >= 1024 and <= 65535)
            _settings.TorSocksPort = sp;
        else
            Log($"Некорректный порт Tor SOCKS5 ({TxtTorSocksPort.Text}) — оставлено {_settings.TorSocksPort}.");
        if (int.TryParse(TxtTorHttpPort.Text.Trim(), out var hp) && (hp == 0 || hp is >= 1024 and <= 65535))
            _settings.TorHttpPort = hp;
        else
            Log($"Некорректный порт Tor HTTP ({TxtTorHttpPort.Text}) — оставлено {_settings.TorHttpPort}.");
        _settings.TorSetSystemProxy = ChkTorSysProxy.IsChecked == true;
        ConfigService.Save(_settings);
    }

    private async void BtnRunCascade_Click(object sender, RoutedEventArgs e)
    {
        BtnRunCascade.IsEnabled = false;
        try
        {
            SaveTorSettingsFromUi();
            TxtCascadeLog.Clear();
            var prog = new Progress<string>(line =>
            {
                if (TxtCascadeLog.Text.Length > 0) TxtCascadeLog.AppendText("\r\n");
                TxtCascadeLog.AppendText($"[{DateTime.Now:HH:mm:ss}] {line}");
                TxtCascadeLog.ScrollToEnd();
                Log(line);
            });
            var (_, summary) = await RescueCascadeService.RunCascadeAsync(
                _settings,
                _torService,
                ChkCascadeIpsetAny.IsChecked == true,
                ChkCascadeWarp.IsChecked == true,
                ChkCascadeTor.IsChecked == true,
                _settings.TorTransport,
                TxtTorBridges.Text,
                prog);
            if (TxtCascadeLog.Text.Length > 0) TxtCascadeLog.AppendText("\r\n");
            TxtCascadeLog.AppendText($"=== ИТОГ: {summary} ===");
            TxtCascadeLog.ScrollToEnd();
            Log(summary);
            await RefreshAllAsync();
        }
        finally
        {
            BtnRunCascade.IsEnabled = true;
        }
    }

    private void BtnTorStart_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            SaveTorSettingsFromUi();
            var msg = _torService.Start(_settings.TorTransport, _settings.TorSocksPort, _settings.TorHttpPort, TxtTorBridges.Text, _settings.TorSetSystemProxy);
            TxtTorStatus.Text = msg;
            Log(msg);
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Запуск Tor", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void BtnTorStop_Click(object sender, RoutedEventArgs e)
    {
        _torService.Stop();
        TxtTorStatus.Text = "Остановлен.";
        Log("Tor остановлен.");
    }

    private void BtnTorLoadBuiltinBridges_Click(object sender, RoutedEventArgs e)
    {
        var mode = (CmbTorTransport.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "snowflake";
        var list = TorService.LoadBuiltInBridges(mode);
        if (list.Count == 0)
        {
            MessageBox.Show($"Для режима '{mode}' в pt_config.json нет встроенных мостов (попробуйте snowflake, obfs4 или meek).", "Мосты Tor");
            return;
        }
        TxtTorBridges.Text = string.Join("\r\n", list);
        Log($"Загружено встроенных мостов ({mode}): {list.Count}");
    }

    private void BtnTorSaveBridges_Click(object sender, RoutedEventArgs e)
    {
        TorService.SaveCustomBridgesText(TxtTorBridges.Text);
        Log("Пользовательские мосты Tor сохранены в data\\tor-bridges.txt.");
    }

    private void BtnBrowsePsiphon_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "Psiphon (*.exe)|*.exe" };
        if (dlg.ShowDialog() == true)
        {
            TxtPsiphonPath.Text = dlg.FileName;
            _settings.PsiphonPath = dlg.FileName;
            ConfigService.Save(_settings);
        }
    }

    private void BtnPsiphonStart_Click(object sender, RoutedEventArgs e)
    {
        if (!ConfirmDesktopClient()) return;
        try
        {
            _settings.PsiphonPath = TxtPsiphonPath.Text.Trim();
            ConfigService.Save(_settings);
            var msg = PsiphonService.Launch(_settings.PsiphonPath);
            Log(msg);
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Psiphon"); }
    }

    private void BtnPsiphonStop_Click(object sender, RoutedEventArgs e)
    {
        PsiphonService.Stop();
        Log("Psiphon остановлен.");
    }

    private void ChkAutoKickBypass_Click(object sender, RoutedEventArgs e)
    {
        _settings.AutoKickGeoBypass = ChkAutoKickBypass.IsChecked == true;
        _settings.AutoPromoteGeoOnKick = ChkAutoPromoteKick.IsChecked == true;
        _settings.ChainPsiphonViaWarpProxy = ChkChainWarpPsiphon.IsChecked == true;
        ConfigService.Save(_settings);
        Log($"Smart Geo-Bypass: автозапуск={(_settings.AutoKickGeoBypass ? "вкл" : "выкл")}, авто-Psiphon для Kick={(_settings.AutoPromoteGeoOnKick ? "вкл" : "выкл")}, WARP→Psiphon={(_settings.ChainPsiphonViaWarpProxy ? "вкл" : "выкл")}.");
    }

    private void CmbPsiphonRegion_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isInitialized) return;
        _settings.PsiphonEgressRegion = (CmbPsiphonRegion.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "";
        ConfigService.Save(_settings);
        var label = string.IsNullOrEmpty(_settings.PsiphonEgressRegion) ? "Авто" : _settings.PsiphonEgressRegion;
        Log($"Регион Psiphon сохранён: {label} (применится при следующем подключении/смене региона).");
    }

    private void BtnSaveGeoBypassDomains_Click(object sender, RoutedEventArgs e)
    {
        var parsed = KickGeoBypassService.NormalizeDomains(
            TxtGeoBypassDomains.Text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries));
        _settings.GeoBypassDomains = parsed.ToList();
        TxtGeoBypassDomains.Text = string.Join("\r\n", parsed);
        ConfigService.Save(_settings);
        if (KickGeoBypassService.IsRunning)
        {
            KickGeoBypassService.UpdateDomainsLive(parsed);
            TxtKickBypassStatus.Text = $"Обновлено на лету: {parsed.Length} доменов ({KickGeoBypassService.EgressLocation})";
            Log(TxtKickBypassStatus.Text);
        }
        else
        {
            Log($"Сохранено доменов Smart Geo-Bypass: {parsed.Length}. Нажмите «▶ Включить».");
        }
    }

    private async void BtnKickStart_Click(object sender, RoutedEventArgs e)
    {
        if (!ConfirmDesktopClient()) return;
        _settings.ChainPsiphonViaWarpProxy = ChkChainWarpPsiphon.IsChecked == true;
        _settings.AutoPromoteGeoOnKick = ChkAutoPromoteKick.IsChecked == true;
        var parsed = KickGeoBypassService.NormalizeDomains(
            TxtGeoBypassDomains.Text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries));
        _settings.GeoBypassDomains = parsed.ToList();
        TxtGeoBypassDomains.Text = string.Join("\r\n", parsed);
        ConfigService.Save(_settings);
        var prog = new Progress<string>(msg =>
        {
            TxtKickBypassStatus.Text = msg;
            Log(msg);
        });
        var (ok, msg) = await KickGeoBypassService.StartAsync(
            _settings.PsiphonPath,
            prog,
            default,
            _settings.GeoBypassDomains,
            _settings.ChainPsiphonViaWarpProxy,
            _settings.WarpProxyPort,
            allowGuiPsiphon: true,
            autoPromoteOnKick: _settings.AutoPromoteGeoOnKick,
            egressRegion: _settings.PsiphonEgressRegion);
        TxtKickBypassStatus.Text = msg;
        Log(msg);
        if (!ok) MessageBox.Show(msg, "Smart Geo-Bypass", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void BtnKickStop_Click(object sender, RoutedEventArgs e)
    {
        _kickAutoStartAttempted = true;
        KickGeoBypassService.Stop();
        TxtKickBypassStatus.Text = "Остановлен";
        Log("Smart Geo-Bypass остановлен.");
    }

    private void BtnKickOpenExt_Click(object sender, RoutedEventArgs e)
    {
        var dir = KickGeoBypassService.ExtensionDir;
        if (!Directory.Exists(dir))
        {
            MessageBox.Show($"Папка расширения не найдена: {dir}", "Kick расширение");
            return;
        }
        try
        {
            using var p = Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Kick расширение"); }
    }

    private async void BtnLoadSub_Click(object sender, RoutedEventArgs e)
    {
        BtnLoadSub.IsEnabled = false;
        try
        {
            Log("Разбираю подписку и проверяю TCP-доступность узлов...");
            var rows = await SubscriptionService.LoadAndCheckAsync(TxtSubInput.Text);
            GridSubNodes.ItemsSource = rows;
            var ok = rows.Count(r => r.Reachable);
            Log($"Найдено узлов: {rows.Count}, доступно по TCP: {ok}.");
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Импорт подписки", MessageBoxButton.OK, MessageBoxImage.Warning); }
        finally { BtnLoadSub.IsEnabled = true; }
    }

    private void BtnUseSelectedSubNode_Click(object sender, RoutedEventArgs e)
    {
        if (GridSubNodes.SelectedItem is not SubscriptionNodeRow row)
        {
            MessageBox.Show("Выберите узел в таблице.", "Подписка");
            return;
        }
        DpapiSecretStore.SaveProxyUri(row.RawUri);
        PwdProxyUri.Password = row.RawUri;
        _settings.ProxyProfileName = $"{row.Protocol} {row.Endpoint} ({row.Security})";
        ConfigService.Save(_settings);
        NavHybrid.IsChecked = true;
        TxtProxyFeedback.Text = $"Узел сохранён (DPAPI): {_settings.ProxyProfileName}";
        Log(TxtProxyFeedback.Text);
    }

    private async void BtnEnableTimestamps_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureAdminForAction()) return;
        Log(await ZapretServiceManager.EnableTcpTimestampsAsync());
    }

    // === LISTS ===
    private void ClearListEditor()
    {
        _loadedListFile = "";
        TxtListEditor.Clear();
        TxtListEditor.IsReadOnly = true;
        BtnSaveListFile.IsEnabled = false;
    }

    private bool LoadSelectedList()
    {
        ClearListEditor();
        if (!HasCore || CmbListFile.SelectedItem is not string rel) return false;
        try
        {
            TxtListEditor.Text = ListsService.ReadRelativeFile(_settings.ZapretDir, rel);
            _loadedListFile = rel;
            TxtListEditor.IsReadOnly = false;
            BtnSaveListFile.IsEnabled = true;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Log($"Не удалось прочитать {rel}. {ex.Message}");
            return false;
        }
    }

    private void CmbListFile_SelectionChanged(object sender, SelectionChangedEventArgs e) => LoadSelectedList();

    private void BtnReloadListFile_Click(object sender, RoutedEventArgs e)
    {
        if (LoadSelectedList())
        {
            RefreshOverlapBanner();
            Log($"Перечитан файл {_loadedListFile}.");
        }
    }

    private void BtnSaveListFile_Click(object sender, RoutedEventArgs e)
    {
        if (!HasCore || string.IsNullOrEmpty(_loadedListFile)) return;
        try
        {
            ListsService.SaveRelativeFile(_settings.ZapretDir, _loadedListFile, TxtListEditor.Text);
            RefreshOverlapBanner();
            Log($"Сохранён {_loadedListFile}. Перезапустите службу для применения.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            MessageBox.Show(this, ex.Message, "Сохранение списка", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void BtnQuickAddDomain_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            ListsService.AddDomainToGeneralUser(_settings.ZapretDir, TxtQuickDomain.Text);
            if (_loadedListFile.EndsWith("list-general-user.txt", StringComparison.OrdinalIgnoreCase))
                TxtListEditor.Text = ListsService.ReadRelativeFile(_settings.ZapretDir, _loadedListFile);
            RefreshOverlapBanner();
            Log($"Домен {TxtQuickDomain.Text.Trim()} добавлен в list-general-user.txt.");
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Добавление домена"); }
    }

    private void BtnFixOverlaps_Click(object sender, RoutedEventArgs e)
    {
        var removed = ListsService.FixHostlistOverlaps(_settings.ZapretDir);
        RefreshOverlapBanner();
        if (!string.IsNullOrEmpty(_loadedListFile))
            TxtListEditor.Text = ListsService.ReadRelativeFile(_settings.ZapretDir, _loadedListFile);
        Log($"Удалено конфликтующих строк из list-exclude*.txt: {removed}.");
    }

    // === DIAGNOSTICS ===
    private async void BtnScanGames_Click(object sender, RoutedEventArgs e)
    {
        BtnScanGames.IsEnabled = false;
        try
        {
            TxtGamesSummary.Text = "Сканирую лаунчеры и проверяю доступность серверов...";
            Log("Ищу установленные игры и проверяю их на блокировки ТСПУ...");
            _detectedGames = await GameScannerService.ScanAndCheckGamesAsync(_settings.ZapretDir);
            GridGames.ItemsSource = _detectedGames;
            var problems = _detectedGames.Count(g => g.NeedsFix || g.NeedsDns || g.NeedsVpn);
            TxtGamesSummary.Text = $"Найдено игр/лаунчеров: {_detectedGames.Count} • Требуют внимания: {problems}";
            Log(TxtGamesSummary.Text);
            if (_detectedGames.Count > 0 && GridGames.SelectedIndex < 0) GridGames.SelectedIndex = 0;
            _ = RefreshDnsHealthUiAsync();
        }
        finally { BtnScanGames.IsEnabled = true; }
    }

    private void GridGames_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (GridGames.SelectedItem is not DetectedGameRow g) return;
        var domains = g.Signature?.Domains is { Length: > 0 } ? string.Join(", ", g.Signature.Domains) : "—";
        var ports = g.Signature?.PortsInfo ?? "GameFilter 1024–65535";
        var fails = g.FailedTargets.Count > 0 ? string.Join(", ", g.FailedTargets) : "нет";
        TxtGameDetails.Text = $"{g.Name} ({g.Launcher}) • Античит: {g.AntiCheat}\r\nПорты: {ports}\r\nДомены: {domains}\r\nПроблемные адреса: {fails}\r\nПлан исправления: {g.FixPlan}";
    }

    private async void BtnFixSelectedGame_Click(object sender, RoutedEventArgs e)
    {
        if (GridGames.SelectedItem is not DetectedGameRow g)
        {
            MessageBox.Show("Выберите игру в таблице.", "Мои игры");
            return;
        }
        if (g.NeedsVpn && !g.NeedsFix && !g.NeedsDns)
        {
            var r = MessageBox.Show($"Серверы «{g.Name}» не отвечают даже по TCP (вероятно IP-блок/геоблок).\nОткрыть вкладку «Спасение (Tor / Psiphon / WARP)»?", "Нужен резервный канал", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (r == MessageBoxResult.Yes) NavRescue.IsChecked = true;
            return;
        }
        var confirm = MessageBox.Show($"Применить обход для «{g.Name}»?\nДействие: {g.FixPlan}", "Подключить обход", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;
        if (!EnsureAdminForAction()) return;

        var (ok, msg) = await GameScannerService.FixGamesAsync(_settings.ZapretDir, new[] { g }, new Progress<string>(Log));
        Log(msg);
        await RefreshAllAsync();
        BtnScanGames_Click(sender, e);
        MessageBox.Show(msg, ok ? "Готово" : "Ошибка", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private async void BtnFixAllGames_Click(object sender, RoutedEventArgs e)
    {
        var toFix = _detectedGames.Where(g => g.NeedsFix || g.NeedsDns).ToList();
        if (toFix.Count == 0)
        {
            MessageBox.Show("Игр, требующих исправления zapret2, не найдено. Если игра всё равно не пускает — попробуйте резервный канал (Tor / Psiphon / WARP).", "Мои игры");
            return;
        }
        var names = string.Join(", ", toFix.Select(g => g.Name));
        if (MessageBox.Show($"Подключить обход для ({toFix.Count}): {names}?", "Исправить все игры", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        if (!EnsureAdminForAction()) return;

        var (ok, msg) = await GameScannerService.FixGamesAsync(_settings.ZapretDir, toFix, new Progress<string>(Log));
        Log(msg);
        await RefreshAllAsync();
        BtnScanGames_Click(sender, e);
        MessageBox.Show(msg, ok ? "Готово" : "Ошибка");
    }

    private void BtnOpenRescueFromGames_Click(object sender, RoutedEventArgs e)
    {
        NavRescue.IsChecked = true;
    }

    private void BtnScanConflicts_Click(object sender, RoutedEventArgs e)
    {
        GridConflicts.ItemsSource = DiagnosticsService.ScanConflicts(_settings.ZapretDir);
        Log("Сканирование конфликтов завершено.");
        _ = RefreshDnsHealthUiAsync();
    }

    private async void BtnCheckDns_Click(object sender, RoutedEventArgs e)
    {
        BtnCheckDns.IsEnabled = false;
        try
        {
            await RefreshDnsHealthUiAsync();
            Log(TxtDnsHealthSummary.Text);
        }
        finally { BtnCheckDns.IsEnabled = true; }
    }

    private async void BtnCopyAnonReport_Click(object sender, RoutedEventArgs e)
    {
        BtnCopyAnonReport.IsEnabled = false;
        BtnSimpleCopyReport.IsEnabled = false;
        try
        {
            Log("Собираю обезличенный отчёт диагностики...");
            var dir = _settings.ZapretDir;
            var probes = GridDiagProbe.ItemsSource as IEnumerable<ProbeResult> ?? GridOverviewProbe.ItemsSource as IEnumerable<ProbeResult>;
            var conflicts = GridConflicts.ItemsSource as IEnumerable<ConflictItem> ?? await Task.Run(() => DiagnosticsService.ScanConflicts(dir));
            var dns = await DnsGuardService.CheckDnsHealthAsync();
            var report = await Task.Run(() => DiagnosticsService.BuildAnonymizedReport(dir, dns, probes, _detectedGames, conflicts));
            System.Windows.Clipboard.SetText(report);
            Log("Обезличенный отчёт скопирован в буфер обмена (без IP, путей и ключей).");
            MessageBox.Show(
                "Обезличенный отчёт скопирован в буфер обмена!\nВставьте его в шаблон Issue на GitHub.",
                "Отчёт готов",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Не удалось скопировать отчёт: {ex.Message}", "Отчёт", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            BtnCopyAnonReport.IsEnabled = true;
            BtnSimpleCopyReport.IsEnabled = true;
        }
    }

    private void BtnReportIssue_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("https://github.com/ALEHANDROid/ZapretHub/issues/new/choose") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Не удалось открыть браузер: {ex.Message}", "Обратная связь", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void BtnOpenDiscussions_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("https://github.com/ALEHANDROid/ZapretHub/discussions") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Не удалось открыть браузер: {ex.Message}", "Отзывы и обсуждения", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void BtnEnableXboxDoh_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureAdminForAction()) return;
        BtnEnableXboxDoh.IsEnabled = false;
        try
        {
            TxtDnsHealthSummary.Text = "Настраиваю шифрованный Xbox-DNS DoH...";
            Log("Включаю Xbox-DNS DoH (111.88.96.54 / 111.88.96.55)...");
            var (ok, msg) = await DnsGuardService.EnableXboxDohAsync();
            Log(msg);
            await RefreshDnsHealthUiAsync();
            GridConflicts.ItemsSource = DiagnosticsService.ScanConflicts(_settings.ZapretDir);
            MessageBox.Show(msg, ok ? "Xbox-DNS DoH" : "Ошибка DNS", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        finally { BtnEnableXboxDoh.IsEnabled = true; }
    }

    private async void BtnRestoreDns_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureAdminForAction()) return;
        if (MessageBox.Show("Восстановить предыдущие настройки DNS (из резервной копии или авто/DHCP)?", "Откат DNS", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        BtnRestoreDns.IsEnabled = false;
        try
        {
            var (ok, msg) = await DnsGuardService.RestoreDnsAsync();
            Log(msg);
            await RefreshDnsHealthUiAsync();
            GridConflicts.ItemsSource = DiagnosticsService.ScanConflicts(_settings.ZapretDir);
            MessageBox.Show(msg, ok ? "DNS восстановлен" : "Ошибка DNS", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        finally { BtnRestoreDns.IsEnabled = true; }
    }

    // === HYBRID / VPN ===
    private async void BtnRefreshVpn_Click(object sender, RoutedEventArgs e) => await RefreshAllAsync();

    private async void BtnWarpConnect_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show("Для полного туннеля WARP служба zapret2 будет остановлена. Продолжить?\n(Для совместной работы с zapret2 используйте кнопку «WARP Proxy + zapret2».)", "Cloudflare WARP Full", MessageBoxButton.YesNo) != MessageBoxResult.Yes)
            return;
        if (!EnsureAdminForAction()) return;
        await ZapretServiceManager.StopServiceAsync();
        await VpnHybridService.SetWarpModeAsync("warp");
        Log(await VpnHybridService.WarpConnectAsync());
        await RefreshAllAsync();
    }

    private void SaveWarpSettingsFromUi()
    {
        _settings.WarpMode = (CmbWarpMode.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "proxy";
        _settings.WarpProtocol = (CmbWarpProtocol.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "MASQUE";
        _settings.WarpMasqueOption = (CmbWarpMasque.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "h3-with-h2-fallback";
        if (int.TryParse(TxtWarpProxyPort.Text.Trim(), out var wp) && wp is >= 1024 and <= 65535)
            _settings.WarpProxyPort = wp;
        else
            Log($"Некорректный порт WARP Proxy ({TxtWarpProxyPort.Text}) — оставлено {_settings.WarpProxyPort}.");
        ConfigService.Save(_settings);
    }

    private async void BtnWarpProxyCoexist_Click(object sender, RoutedEventArgs e)
    {
        SaveWarpSettingsFromUi();
        Log($"Запускаю Cloudflare WARP Proxy (127.0.0.1:{_settings.WarpProxyPort}, {_settings.WarpProtocol}/{_settings.WarpMasqueOption}) совместно с zapret2...");
        var res = await VpnHybridService.StartWarpProxyCoexistAsync(_settings.WarpProxyPort, _settings.WarpProtocol, _settings.WarpMasqueOption);
        Log(res);
        await Task.Delay(1200);
        await RefreshAllAsync();
    }

    private async void BtnWarpDohCoexist_Click(object sender, RoutedEventArgs e)
    {
        SaveWarpSettingsFromUi();
        Log("Включаю Cloudflare WARP DoH (только DNS, совместно с zapret2)...");
        var res = await VpnHybridService.EnableWarpDohCoexistAsync();
        Log(res);
        await Task.Delay(800);
        await RefreshAllAsync();
    }

    private async void BtnWarpApplySettings_Click(object sender, RoutedEventArgs e)
    {
        SaveWarpSettingsFromUi();
        var r1 = await VpnHybridService.SetWarpModeAsync(_settings.WarpMode);
        var r2 = await VpnHybridService.SetWarpProxyPortAsync(_settings.WarpProxyPort);
        var r3 = await VpnHybridService.SetWarpProtocolAsync(_settings.WarpProtocol);
        var r4 = _settings.WarpProtocol == "MASQUE" ? await VpnHybridService.SetWarpMasqueOptionAsync(_settings.WarpMasqueOption) : "";
        var notes = string.Join("; ", new[] { r1, r2, r3, r4 }.Where(s => !string.IsNullOrWhiteSpace(s)));
        Log($"WARP настроен ({_settings.WarpMode}/{_settings.WarpProtocol}/:{_settings.WarpProxyPort})" + (string.IsNullOrEmpty(notes) ? "" : $" → {notes}"));
        await RefreshAllAsync();
    }

    private void BtnUseWarpAsUpstream_Click(object sender, RoutedEventArgs e)
    {
        SaveWarpSettingsFromUi();
        var uri = $"socks5://127.0.0.1:{_settings.WarpProxyPort}#CloudflareWARP";
        PwdProxyUri.Password = uri;
        DpapiSecretStore.SaveProxyUri(uri);
        _settings.ProxyProfileName = $"SOCKS 127.0.0.1:{_settings.WarpProxyPort} (Cloudflare WARP)";
        ConfigService.Save(_settings);
        TxtProxyFeedback.Text = $"В Split-Proxy подставлен локальный Cloudflare WARP: {uri}";
        Log(TxtProxyFeedback.Text);
    }

    private async void BtnWarpDisconnect_Click(object sender, RoutedEventArgs e)
    {
        Log(await VpnHybridService.WarpDisconnectAsync());
        await RefreshAllAsync();
    }

    private void BtnLaunchAmnezia_Click(object sender, RoutedEventArgs e)
    {
        try { VpnHybridService.LaunchVpnClient("amnezia", _settings.CustomVpnPath); }
        catch (Exception ex) { MessageBox.Show(ex.Message, "AmneziaVPN"); }
    }

    private void BtnLaunchOpenVpn_Click(object sender, RoutedEventArgs e)
    {
        try { VpnHybridService.LaunchVpnClient("openvpn", _settings.CustomVpnPath); }
        catch (Exception ex) { MessageBox.Show(ex.Message, "OpenVPN Connect"); }
    }

    private void BtnBrowseCustomVpn_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "Программы (*.exe)|*.exe" };
        if (dlg.ShowDialog() == true)
        {
            TxtCustomVpnPath.Text = dlg.FileName;
            _settings.CustomVpnPath = dlg.FileName;
            ConfigService.Save(_settings);
        }
    }

    private void BtnBrowseProxyCore_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "sing-box / xray (*.exe)|*.exe|Все файлы (*.*)|*.*" };
        if (dlg.ShowDialog() == true)
        {
            TxtProxyCorePath.Text = dlg.FileName;
            _settings.ProxyCorePath = dlg.FileName;
            ConfigService.Save(_settings);
        }
    }

    private void SaveHybridSettingsFromUi()
    {
        _settings.CustomVpnPath = TxtCustomVpnPath.Text.Trim();
        _settings.ProxyCorePath = TxtProxyCorePath.Text.Trim();
        if (int.TryParse(TxtLocalProxyPort.Text.Trim(), out var port) && port is >= 1024 and <= 65535)
            _settings.LocalProxyPort = port;
        else
            Log($"Некорректный локальный порт прокси ({TxtLocalProxyPort.Text}) — оставлено {_settings.LocalProxyPort}.");
        _settings.EnableSystemProxyInHybrid = ChkHybridSysProxy.IsChecked == true;
        _settings.ProxyDomains = TxtProxyDomains.Text
            .Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
            .Select(d => d.Trim())
            .Where(d => !string.IsNullOrEmpty(d))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        ConfigService.Save(_settings);
    }

    private void BtnSaveProxyProfile_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            SaveHybridSettingsFromUi();
            var uri = PwdProxyUri.Password.Trim();
            if (!string.IsNullOrEmpty(uri))
            {
                var parsed = VpnHybridService.ParseProxyUri(uri);
                DpapiSecretStore.SaveProxyUri(uri);
                _settings.ProxyProfileName = parsed.RawSummary;
                ConfigService.Save(_settings);
                TxtProxyFeedback.Text = $"Профиль сохранён (DPAPI): {parsed.RawSummary}";
            }
            else
            {
                DpapiSecretStore.SaveProxyUri("");
                _settings.ProxyProfileName = "";
                ConfigService.Save(_settings);
                TxtProxyFeedback.Text = "Настройки гибрида сохранены (URI очищен).";
            }
            Log(TxtProxyFeedback.Text);
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Профиль прокси"); }
    }

    private async void BtnStartHybridProxy_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            SaveHybridSettingsFromUi();
            var uri = PwdProxyUri.Password.Trim();
            if (string.IsNullOrEmpty(uri)) uri = DpapiSecretStore.LoadProxyUri();
            var msg = VpnHybridService.StartHybridProxy(_settings, uri);
            TxtProxyFeedback.Text = msg;
            Log(msg);
            await RefreshAllAsync();
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Запуск гибридного прокси"); }
    }

    private async void BtnStopHybridProxy_Click(object sender, RoutedEventArgs e)
    {
        VpnHybridService.StopHybridProxy(_settings.EnableSystemProxyInHybrid);
        TxtProxyFeedback.Text = "Локальный прокси остановлен.";
        Log(TxtProxyFeedback.Text);
        await RefreshAllAsync();
    }

    private void BtnExportSingBoxJson_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            SaveHybridSettingsFromUi();
            var uri = PwdProxyUri.Password.Trim();
            if (string.IsNullOrEmpty(uri)) uri = DpapiSecretStore.LoadProxyUri();
            var parsed = VpnHybridService.ParseProxyUri(uri);
            var json = VpnHybridService.GenerateSingBoxSplitConfig(parsed, _settings.ProxyDomains, _settings.LocalProxyPort);
            var dlg = new SaveFileDialog { FileName = "sing-box-split.json", Filter = "JSON (*.json)|*.json" };
            if (dlg.ShowDialog() == true)
            {
                File.WriteAllText(dlg.FileName, json, new System.Text.UTF8Encoding(false));
                TxtProxyFeedback.Text = $"Экспортировано в {dlg.FileName}";
                Log(TxtProxyFeedback.Text);
            }
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Экспорт sing-box JSON"); }
    }
}
