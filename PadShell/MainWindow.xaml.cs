using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using PadShell.Services;
using Vortice.XInput;

namespace PadShell;

/// <summary>Mod kuralları listesindeki bir satır.</summary>
public sealed record RuleItem(string Process, string Mode)
{
    /// <summary>Kural "Game" mi? (dashboard toggle'ı için)</summary>
    public bool IsGame => string.Equals(Mode, "Game", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Dashboard "Latest System Events" kartındaki bir satır.</summary>
public sealed record LogEntry(string Time, string Message, Brush Dot);

/// <summary>Oyunlar listesindeki bir satır (config'teki GameEntry + çıkarılan ikon/kapak).</summary>
public sealed record GameView(string Name, string ProcessName, string ExePath, ImageSource? Icon, ImageSource? Cover)
{
    /// <summary>Steam kapak görseli var mı? (yoksa kart exe ikonuna düşer)</summary>
    public bool HasCover => Cover != null;
}

public partial class MainWindow : Window
{
    private const int WM_HOTKEY = 0x0312;
    private const int HOTKEY_ID = 1;
    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_NOREPEAT = 0x4000;
    private const uint VK_G = 0x47;

    private static readonly Color DesktopColor = Color.FromRgb(0x22, 0xC5, 0x5E); // modern yeşil
    private static readonly Color GameColor = Color.FromRgb(0xF4, 0x3F, 0x5E);    // modern kırmızı
    private static readonly Brush DesktopBrush = new SolidColorBrush(DesktopColor);
    private static readonly Brush GameBrush = new SolidColorBrush(GameColor);
    private static readonly Brush AmberBrush = new SolidColorBrush(Color.FromRgb(0xF5, 0xA5, 0x23));

    private static readonly string[] RemapKeys = { "A", "B", "X", "Y", "LB", "RB" };

    // Radyal menü eylemleri (anahtar → dil etiketi anahtarı)
    private static readonly (string Key, string LabelKey)[] QuickItemDefs =
    {
        ("switch", "Qm_Switch"), ("taskview", "Qm_TaskView"), ("desktop", "Qm_Desktop"),
        ("keyboard", "Qm_Keyboard"), ("padshell", "Qm_PadShell"), ("sleep", "Qm_Sleep"),
        ("restart", "Qm_Restart"), ("shutdown", "Qm_Shutdown")
    };

    private ModeManager? _modeManager;
    private PlayStationReader? _psReader;
    private SteeringService? _steering;
    private VirtualPadService? _vpad;
    private HapticService? _haptic;
    private System.Windows.Threading.DispatcherTimer? _raceTimer;
    private Thread? _wheelThread;
    private volatile bool _wheelRun;
    private volatile bool _wheelMode;   // sanal kola direksiyon gönderiliyor mu
    private bool _wheelAutoStarted;     // oyun tarafından mı açıldı (öyleyse çıkışta kapat)
    private readonly System.Text.StringBuilder _imuLog = new();
    private volatile bool _recording;   // arka plan döngüsü okur, UI yazar
    private bool _tpPrev;               // touchpad kenar algılama (ortala kısayolu)
    private DateTime _recordStart;
    private string _editProfileKey = "";  // "" = varsayılan profil, aksi halde process adı
    private string _activeProcess = "";   // öndeki process (profil otomatik uygulaması için)
    private ControllerInputService? _controller;
    private VirtualMouseService? _virtualMouse;
    private UiaNavigationEngine? _navEngine;
    private NavigationCoordinator? _navigator;
    private WindowSwitchService? _windowSwitch;
    private ShortcutLayerService? _shortcutLayer;
    private GamepadKeyboardService? _keyboard;
    private System.Windows.Threading.DispatcherTimer? _batteryTimer;
    private bool _firstModeEvent = true;
    private PhysicalInputMonitor? _physicalInput;
    private ConfigManager? _config;
    private TrayIconService? _tray;
    private OverlayWindow? _overlay;
    private QuickMenuWindow? _quickMenu;
    private NavigationState? _navState;
    private HwndSource? _hwndSource;
    private bool _controllerConnected;
    private bool _psConnected;
    private bool _reallyExit;
    private bool _trayNoticeShown;

    // Ayarlar arayüzü
    private bool _uiReady; // init sırasında handler'ların tetiklenmesini önler
    private readonly ObservableCollection<RuleItem> _rules = new();
    private readonly ObservableCollection<string> _desktopFirst = new();
    private readonly ObservableCollection<GameView> _games = new();
    private readonly ObservableCollection<LogEntry> _events = new();
    private System.Windows.Data.ListCollectionView? _dashGamesView; // Game Library kartı (arama filtreli)
    private Dictionary<string, ComboBox>? _remapBoxes;

    public MainWindow()
    {
        InitializeComponent();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        // Global kısayol için pencere handle'ına ihtiyaç var, o yüzden burada kuruluyor
        _hwndSource = (HwndSource)PresentationSource.FromVisual(this)!;
        _hwndSource.AddHook(WndProc);

        if (!RegisterHotKey(_hwndSource.Handle, HOTKEY_ID, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, VK_G))
            Log("WARNING: Ctrl+Alt+G hotkey could not be registered (may be in use).");

        // Ağır servis kurulumunu pencere ÇİZİLDİKTEN sonraya ertele. Aynı anda hem
        // pencereyi çizip hem tüm servisleri kurmak WPF'in ilk çizimini atlatıp
        // pencereyi siyah bırakıyordu; bu ertelemeyle pencere önce görünür.
        Dispatcher.BeginInvoke(new Action(InitializeServices),
            System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void InitializeServices()
    {
        _config = new ConfigManager();
        L.Lang = string.Equals(_config.Config.Language, "tr", StringComparison.OrdinalIgnoreCase) ? "tr" : "en";
        App.ApplyTheme(_config.Config.Theme);
        Log($"Config: {_config.ConfigPath}");

        _modeManager = new ModeManager(_config);
        _modeManager.ModeChanged += OnModeChanged;

        // PlayStation kolu okuyucu: DS4/DualSense'i doğrudan HID'den okur
        // (DS4Windows'un "DualShock" çıkışında veya hiç aracı yokken de çalışır)
        _psReader = new PlayStationReader();
        _psReader.ConnectionChanged += connected => Dispatcher.Invoke(() =>
        {
            _psConnected = connected;
            Log(connected ? "PlayStation controller detected (direct HID)." : "PlayStation controller removed.");
            UpdateRemapLabels(); // tuş etiketleri bağlı kola göre (✕○□△ / ABXY)
            UpdateDashboard();
        });
        _psReader.Start();

        // Direksiyon motoru (DS4/DualSense ivmeölçeri → mutlak açı). Gösterge sadece
        // Racing sayfası açıkken güncellenir.
        _steering = new SteeringService();
        SteeringConfig sc = _config.Config.Steering;
        _steering.LockDegrees = sc.LockDegrees;
        _steering.DeadzoneDegrees = sc.DeadzoneDegrees;
        _steering.Expo = sc.Expo;
        _steering.Invert = sc.Invert;
        _steering.Smoothing = sc.Smoothing;
        _steering.AntiDeadzone = sc.AntiDeadzone;
        _steering.GravityLockGain = sc.GravityLock ? DefaultGravityGain : 0;
        // Kayıtlı ekseni SADECE gyro'dan ölçülmüşse kullan. Eski (yerçekimi düzlemi) yöntemiyle
        // bulunmuş eksenler kirli çıkıyordu → onları atıp yeniden ölçtürüyoruz.
        if (sc.AxisCalibrated && sc.AxisFromGyro)
        {
            _steering.SetAxis(sc.AxisX, sc.AxisY, sc.AxisZ);
        }
        else if (sc.AxisCalibrated)
        {
            Log("Old wheel axis discarded (measured with the outdated method) — recalibrate it.");
        }
        _steering.CalibrationDone += () => Dispatcher.InvokeAsync(OnCalibrationDone);

        _vpad = new VirtualPadService();

        // Dokunsal geri bildirim: merkezi HİSSETTİRİR (itemez — ERM motorlar yönlü tork veremez)
        _haptic = new HapticService
        {
            CenterFeedback = sc.HapticCenter,
            ForwardGameRumble = sc.HapticGameRumble,
            Strength = sc.HapticStrength
        };

        // Direksiyon, UI'dan bağımsız bir thread'de ~250 Hz hesaplanır: oyun oynarken
        // pencere gizli olsa da çalışsın ve gecikme düşük kalsın. UI yalnızca çizer.
        _wheelRun = true;
        _wheelThread = new Thread(WheelLoop) { IsBackground = true, Name = "PadShell.Wheel" };
        _wheelThread.Start();

        _raceTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(16) // ~60 Hz — sadece gösterge
        };
        _raceTimer.Tick += (_, _) => RaceTick();

        // Kontrolcü servisi: XInput + PS kolunu birleştirir, sanal fareyi besler
        _controller = new ControllerInputService(_psReader);
        _modeManager.ModeChanged += (_, me) => _controller.SetMode(me.Mode);

        _controller.ConnectionChanged += connected => Dispatcher.Invoke(() =>
        {
            _controllerConnected = connected;
            UpdateControllerLabel();
            Log(connected ? "Controller connected." : "Controller disconnected.");
            if (connected) Log("Battery: " + _controller!.GetBatteryDebug());
        });

        // Pil göstergesi: 30 sn'de bir tazele
        _batteryTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(30)
        };
        _batteryTimer.Tick += (_, _) => UpdateControllerLabel();
        _batteryTimer.Start();

        _controller.ModeToggleRequested += () => Dispatcher.Invoke(() =>
        {
            Log("Select+Start combo detected — toggling mode.");
            _modeManager.ToggleManual();
        });

        // Soft cursor durumu: navigasyon aktifken sanal fare A/B tıklamaz
        _navState = new NavigationState();
        NavigationState navState = _navState;

        _virtualMouse = new VirtualMouseService(navState, _config);
        _virtualMouse.Attach(_controller);

        // UIA navigasyon: overlay + motor + koordinatör
        _overlay = new OverlayWindow();
        _overlay.Show();

        _navEngine = new UiaNavigationEngine();
        _navigator = new NavigationCoordinator(_navEngine, _overlay, navState,
            msg => Dispatcher.InvokeAsync(() => Log(msg)));
        _navigator.Attach(_controller);

        // Alt-Tab: LB basılı = Alt, LB+RB = Tab, tek RB = son pencereye geç
        _windowSwitch = new WindowSwitchService(navState);
        _windowSwitch.Attach(_controller);

        // Select basılı = medya/sistem kısayol katmanı (ses, parça, oynat/duraklat...)
        _shortcutLayer = new ShortcutLayerService(navState);
        _shortcutLayer.Attach(_controller);

        // Radyal hızlı menü: PS basılı tut → aç; sol analog yön seç
        _quickMenu = new QuickMenuWindow(
            () => { Show(); WindowState = WindowState.Normal; Activate(); }, // PadShell'i göster
            () => _keyboard!.Open());                                        // sanal klavyeyi aç
        _quickMenu.CloseRequested += CloseQuickMenu;

        _controller.QuickMenuRequested += () => Dispatcher.Invoke(OpenQuickMenu);
        _controller.Tick += t =>
        {
            if (_navState.QuickMenuActive)
                Dispatcher.InvokeAsync(() => _quickMenu!.PointStick(t.LeftX, t.LeftY));
        };
        _controller.ButtonDown += b =>
        {
            if (!_navState.QuickMenuActive) return;
            Dispatcher.InvokeAsync(() =>
            {
                if (b == GamepadButtons.A) _quickMenu!.ActivateSelection();
                else if (b == GamepadButtons.B) CloseQuickMenu();
            });
        };
        // PS bırakılınca (bas-bırak modunda): seçili dilimi çalıştır ve kapat
        _controller.QuickMenuReleased += () => Dispatcher.InvokeAsync(() =>
        {
            if (_navState.QuickMenuActive && _config!.Config.QuickMenuHoldToShow)
                _quickMenu!.ActivateSelection();
        });

        // Sanal klavye: yazı alanı seçilince/odaklanınca açılır
        _keyboard = new GamepadKeyboardService(navState, Dispatcher, Log);
        _keyboard.Attach(_controller);
        _keyboard.FocusProbe = () => _navEngine.FocusedElementIsTextInput();
        _keyboard.IsPlayStationController = () => UsePlayStationSymbols(); // rozet sembolleri
        _keyboard.IsGuideHeld = () => _psReader!.GetReading().Guide;       // PS+R3 kombosu
        _keyboard.ToggleCombo = _config.Config.KeyboardToggleCombo;

        // Navigasyonla (A tuşu) bir yazı alanına girilince klavye açılır
        _navigator.EditActivated += () => _keyboard.Open();

        // Fiziksel fare tıklamalarını izle (sanal/enjekte olanlar sayılmaz)
        _physicalInput = new PhysicalInputMonitor();
        _physicalInput.Start();

        // Yazı alanına odaklanılınca klavye açılır — ama odaklanma az önce
        // FİZİKSEL fareyle tıklanarak yapıldıysa açılmaz (gerçek fare kullanan
        // kişinin önünde gerçek klavye de vardır).
        _navEngine.StartFocusTracking(isEdit =>
        {
            if (_modeManager!.CurrentMode == PadMode.Game) return;

            // Otomatik açma kapalıysa klavye sadece kombo ile (PS+R3) açılır
            if (!_config!.Config.AutoOpenKeyboard)
            {
                if (!isEdit) _keyboard!.CloseIfIdle();
                return;
            }

            // Sanal klavye SADECE kontrolcüyle çalışırken açılır. İki koşul birden:
            //  (1) son anda kontrolcü kullanıldı (pozitif kanıt) VE
            //  (2) son anda fiziksel fare/klavye kullanılmadı (negatif kanıt).
            // Böylece fiziksel fareyle bir yorum/arama kutusu açıldığında (kontrolcü
            // aktivitesi yok) sanal klavye dayatılmaz.
            if (isEdit && _controllerConnected &&
                _controller!.RecentlyActive && !_physicalInput!.AnyRecently(1500))
                _keyboard!.Open();
            else if (!isEdit)
                _keyboard!.CloseIfIdle(); // yazarken beliren öneriler kapatamaz
        });

        // Game Mode'da overlay + klavye gizlenir, navigasyon kapanır ve plan
        // kuralı gereği fare kancası tamamen kaldırılır (sıfır global hook)
        _modeManager.ModeChanged += (_, me) =>
        {
            if (me.Mode == PadMode.Game)
            {
                _navigator.Deactivate();
                _keyboard.Close();
                CloseQuickMenu();
                _physicalInput.Stop();
            }
            else
            {
                _physicalInput.Start();
            }
            _overlay.Dispatcher.InvokeAsync(() => _overlay.SetGameMode(me.Mode == PadMode.Game));

            // OSD: Desktop'a dönüşte ekranda göster (Game Mode'da overlay gizli)
            if (me.Mode == PadMode.Desktop && !_firstModeEvent)
                _overlay.Dispatcher.InvokeAsync(() => _overlay.ShowToast("DESKTOP MODE"));
            _firstModeEvent = false;
        };

        // Sistem tepsisi: durum ikonu + menü (kapatınca uygulama tepside yaşar)
        _tray = new TrayIconService();
        _tray.ShowWindowRequested += () =>
        {
            Show();
            WindowState = WindowState.Normal;
            Activate();
        };
        _tray.ExitRequested += () =>
        {
            _reallyExit = true;
            Close();
        };
        _tray.ForceToggleRequested += () => _modeManager!.ToggleManual();
        _tray.OpenConfigRequested += () =>
            Process.Start(new ProcessStartInfo(_config.ConfigPath) { UseShellExecute = true });
        _tray.ReloadConfigRequested += () =>
        {
            _config.Reload();
            L.Lang = string.Equals(_config.Config.Language, "tr", StringComparison.OrdinalIgnoreCase) ? "tr" : "en";
            App.ApplyTheme(_config.Config.Theme);
            _controller!.SetRemap(_config.Profile.ButtonRemap);
            InitSettingsUi();
            ApplyLanguage();
            Log("Config reloaded.");
        };
        _tray.EnabledChanged += enabled =>
        {
            _controller!.Enabled = enabled;
            if (!enabled)
            {
                _navigator!.Deactivate();
                _keyboard!.Close();
            }
            _tray!.UpdateState(_modeManager!.CurrentMode, enabled);
            _overlay!.Dispatcher.InvokeAsync(() =>
                _overlay.ShowToast(enabled ? "PadShell ✓" : "PadShell ✕"));
            Log(enabled ? "PadShell enabled." : "PadShell disabled (re-enable from tray menu).");
        };
        _tray.ProfileSelected += name => Dispatcher.Invoke(() => ActivateProfile(name));
        _modeManager.ModeChanged += (_, me) => _tray?.UpdateState(me.Mode, _controller!.Enabled);

        _modeManager.Start();
        _controller.SetMode(_modeManager.CurrentMode);
        _controller.SetRemap(_config.Profile.ButtonRemap);
        _controller.Start();

        InitSettingsUi();
        ApplyLanguage();

        // İlk görünüm Status → dashboard'un şeffaf zeminini uygula (SelectionChanged
        // ilk çizimde PanelStatus henüz null olduğundan atlanmış olabilir)
        if (ContentCard != null && NavList.SelectedIndex == 0)
        {
            ContentCard.Background = System.Windows.Media.Brushes.Transparent;
            ContentCard.Effect = null;
        }

        // İlk çalıştırma Steam uyarısı (çift input önlemi) — bir kez gösterilir
        if (_config.Config.ShowSteamWarningOnStartup &&
            Process.GetProcessesByName("steam").Length > 0)
        {
            _tray.ShowBalloon(L.T("Balloon_SteamT"), L.T("Balloon_Steam"));
            _config.Config.ShowSteamWarningOnStartup = false;
            _config.Save();
        }

        Log("PadShell ready — all modules active.");

        // İlk açılış tanıtımı: pencereyi Kullanım Kılavuzu sekmesinde göster + hoş geldin
        if (!_config.Config.WelcomeShown)
        {
            _config.Config.WelcomeShown = true;
            _config.Save();
            NavList.SelectedIndex = 1; // Kullanım Kılavuzu
            _tray.ShowBalloon(L.T("Welcome_Title"), L.T("Welcome_Msg"));
            return; // ilk açılışta gizleme — kullanıcı kontrolleri görsün
        }

        // Tepside gizli başla: ayar açıksa VEYA Windows açılışında (--minimized) başlatıldıysa.
        bool startedByWindows = Environment.GetCommandLineArgs()
            .Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        if (_config.Config.StartMinimized || startedByWindows) Hide();
    }

    private void OpenQuickMenu()
    {
        if (_navState!.QuickMenuActive) return;
        if (_navState.ShortcutLayerActive) return;
        // Game Mode'da da açılır (PS/Guide ile). Klavye açıksa kapat, üstüne menü gelsin.

        _keyboard?.Close();
        _navState.QuickMenuActive = true;
        _navigator!.Deactivate();
        _controller!.SetMenuMode(true); // Game Mode olsa bile analog/tuş event'leri aksın
        _quickMenu!.SetItems(_config!.Config.QuickMenuItems); // config + güncel dil
        _quickMenu.ShowMenu();
    }

    private void CloseQuickMenu()
    {
        if (_navState is null || !_navState.QuickMenuActive) return;
        _navState.QuickMenuActive = false;
        _controller?.SetMenuMode(false);
        _quickMenu!.HideMenu();
    }

    private void OnModeChanged(object? sender, ModeChangedEventArgs e)
    {
        // ModeManager UI thread'inde çalıştığı için doğrudan UI güncellenebilir
        bool game = e.Mode == PadMode.Game;
        ModeText.Text = game ? "GAME MODE" : "DESKTOP MODE";
        Brush modeBrush = game ? GameBrush : DesktopBrush;
        ModeDot.Fill = modeBrush;
        ModeText.Foreground = modeBrush;
        ModeDotGlow.Color = game ? GameColor : DesktopColor;
        ProcessText.Text = e.ProcessName.Length > 0
            ? $"{L.T("Active_Prefix")}{e.ProcessName}.exe"
            : L.T("No_Window");
        UpdateDashboard();

        // Oyun öne geldiyse onun direksiyon profilini uygula (F1 80°, başka oyun 150° gibi)
        _activeProcess = e.ProcessName;
        AutoApplySteeringProfile(e.ProcessName);
        UpdateProfileHint();

        Log($"[{e.Mode}] {e.ProcessName} — {e.Reason}");
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && wParam.ToInt32() == HOTKEY_ID)
        {
            _modeManager?.ToggleManual();
            handled = true;
        }
        return IntPtr.Zero;
    }

    private void Log(string message)
    {
        // En yeni olay üstte; sarı nokta = uyarı/kopma, yeşil = normal.
        bool warn = message.Contains("WARNING", StringComparison.OrdinalIgnoreCase)
                    || message.Contains("failed", StringComparison.OrdinalIgnoreCase)
                    || message.Contains("disconnect", StringComparison.OrdinalIgnoreCase)
                    || message.Contains("removed", StringComparison.OrdinalIgnoreCase)
                    || message.Contains("disabled", StringComparison.OrdinalIgnoreCase);
        _events.Insert(0, new LogEntry(DateTime.Now.ToString("HH:mm:ss"), message, warn ? AmberBrush : DesktopBrush));
        while (_events.Count > 60) _events.RemoveAt(_events.Count - 1);
    }

    // ===== Çerçevesiz pencere kontrolleri =====

    private void TitleBar_MouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) { ToggleMaximize(); return; }
        try { if (e.LeftButton == System.Windows.Input.MouseButtonState.Pressed) DragMove(); }
        catch { /* nadir COM hatası */ }
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e) => ToggleMaximize();

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void ToggleMaximize()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        if (MaxBtn != null) MaxBtn.Content = WindowState == WindowState.Maximized ? "" : "";
    }

    /// <summary>Sol menü öğesi içeriği: (opsiyonel Segoe MDL2 ikon) + metin.</summary>
    private static object MakeNav(string glyph, string text)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        if (!string.IsNullOrEmpty(glyph))
            sp.Children.Add(new TextBlock
            {
                Text = glyph,
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = 15,
                Width = 26,
                VerticalAlignment = VerticalAlignment.Center
            });
        sp.Children.Add(new TextBlock
        {
            Text = text, VerticalAlignment = VerticalAlignment.Center, FontSize = 13
        });
        return sp;
    }

    /// <summary>Kontrolcü satırını bağlantı + pil bilgisiyle günceller.</summary>
    private void UpdateControllerLabel()
    {
        string text = L.T(_controllerConnected ? "Ctrl_On" : "Ctrl_Off");
        if (_controllerConnected &&
            _controller?.GetWirelessBatteryLevel() is Vortice.XInput.BatteryLevel level)
        {
            text += $"  ·  🔋 {L.T("Batt_" + level)}";
        }
        ControllerText.Text = text;
        UpdateDashboard();
    }

    /// <summary>Dashboard kontrolcü kartını (durum, pil, mod) güncel değerlerle doldurur.</summary>
    private void UpdateDashboard()
    {
        if (DashCtrlStatus == null) return; // XAML henüz yüklenmedi

        bool conn = _controllerConnected || _psConnected;
        DashCtrlStatus.Text = GS(conn ? "connected" : "disconnected", conn ? "bağlı" : "bağlı değil");
        DashCtrlDot.Fill = conn ? DesktopBrush : (Brush)FindResource("SubtleTextBrush");

        // Pil çubuğu (XInput seviyesi varsa ondan, HID PS kolunda bilinmezse orta değer)
        double frac;
        Brush battColor = DesktopBrush;
        if (!conn) { frac = 0.15; battColor = (Brush)FindResource("SubtleTextBrush"); }
        else if (_controller?.GetWirelessBatteryLevel() is Vortice.XInput.BatteryLevel lvl)
        {
            frac = lvl switch
            {
                Vortice.XInput.BatteryLevel.Empty => 0.12,
                Vortice.XInput.BatteryLevel.Low => 0.35,
                Vortice.XInput.BatteryLevel.Medium => 0.65,
                _ => 1.0
            };
            if (lvl is Vortice.XInput.BatteryLevel.Empty or Vortice.XInput.BatteryLevel.Low) battColor = AmberBrush;
        }
        else { frac = 0.6; }
        DashBattFill.Width = Math.Max(5, 40 * frac);
        DashBattFill.Background = battColor;

        bool game = _modeManager?.CurrentMode == PadMode.Game;
        DashMode.Text = game ? "GAME" : "DESKTOP";
        DashMode.Foreground = game ? GameBrush : DesktopBrush;
    }

    #region Direksiyon (racing)

    /// <summary>
    /// Arka plan döngüsü (~250 Hz): IMU oku → mutlak açı hesapla → açıksa sanal kola bas.
    /// UI'dan bağımsız çalışır; oyun oynarken pencere gizli olsa bile direksiyon akar.
    /// </summary>
    private void WheelLoop()
    {
        while (_wheelRun)
        {
            try
            {
                if (_psReader != null && _steering != null)
                {
                    ImuReading imu = _psReader.GetImu();
                    _steering.Update(imu);

                    // TOUCHPAD = DİREKSİYONU ORTALA. Sürüş sırasında fareye uzanmak zorunda
                    // kalmayasın diye. Touchpad tıklaması X360'ta yoktur → oyuna gitmez,
                    // yani hiçbir tuşu çalmıyoruz.
                    bool tp = _psReader.TouchpadClick;
                    if (tp && !_tpPrev)
                    {
                        _steering.Recenter();
                        Dispatcher.InvokeAsync(() => Log("Steering recentered (touchpad)."));
                    }
                    _tpPrev = tp;

                    if (_wheelMode && _vpad is { Connected: true })
                    {
                        _vpad.Update(_psReader.GetReading(), _steering.OutputAsStick());

                        // Titreşim: merkez hissi + oyunun kendi titreşimi (yakalanıp aktarılıyor)
                        if (_haptic != null)
                        {
                            _haptic.Update(_steering.SteerDeg, _steering.LockDegrees,
                                           _vpad.GameWeak, _vpad.GameStrong);
                            _psReader.SetRumble(_haptic.OutWeak, _haptic.OutStrong);
                        }
                    }

                    // Ham IMU kaydı burada alınır (UI değil): türev alacağımız için
                    // yüksek örnekleme hızı şart.
                    if (_recording && imu.Valid) RecordSample(imu);
                }
            }
            catch { /* tek tur hatası döngüyü öldürmesin */ }

            Thread.Sleep(4);
        }
    }

    /// <summary>Racing sayfası açıkken ~60 Hz: sadece göstergeyi çizer (hesap thread'de).</summary>
    private void RaceTick()
    {
        if (_psReader == null || _steering == null || RaceAngleText == null) return;

        ImuReading imu = _psReader.GetImu();

        if (!_steering.HasSignal)
        {
            RaceStateText.Text = GS("No motion data — connect a DualShock 4 / DualSense.",
                                    "Hareket verisi yok — DualShock 4 / DualSense bağla.");
            RaceAngleText.Text = "—";
            WheelRotate.Angle = 0;
            OutLeft.Width = 0;
            OutRight.Width = 0;
            RaceOutText.Text = "0.00";
            RaceRawText.Text = "";
            return;
        }

        double steer = _steering.SteerDeg;
        WheelRotate.Angle = steer;
        RaceAngleText.Text = $"{steer:0.0}°";

        double o = _steering.Output;
        OutLeft.Width = o < 0 ? Math.Min(160, -o * 160) : 0;
        OutRight.Width = o > 0 ? Math.Min(160, o * 160) : 0;
        RaceOutText.Text = $"{o,6:+0.00;-0.00; 0.00}   (stick {_steering.OutputAsStick()})";

        UpdateCalibrationPanel();

        if (_recording)
            RaceStateText.Text = GS($"RECORDING… {(DateTime.Now - _recordStart).TotalSeconds:0}s / 20s",
                                    $"KAYIT… {(DateTime.Now - _recordStart).TotalSeconds:0}sn / 20sn");
        else if (_steering.WheelCalibrating)
            RaceStateText.Text = GS("Calibrating — follow the steps", "Kalibre ediliyor — adımları izle");
        else if (_steering.WheelCalibrated)
            RaceStateText.Text = GS("Calibrated · true 1:1 angle", "Kalibre · gerçek 1:1 açı");
        else
            RaceStateText.Text = GS("Not calibrated — press Calibrate",
                                    "Kalibre değil — Calibrate'e bas");

        RaceRawText.Text =
            $"gyro    x {imu.GyroX,7}   y {imu.GyroY,7}   z {imu.GyroZ,7}   ({_steering.GyroDegPerSec,6:0.0} °/s about wheel axis)\n" +
            $"accel   x {imu.AccelX,7}   y {imu.AccelY,7}   z {imu.AccelZ,7}\n" +
            $"off-axis tilt (swing) {_steering.SwingDeg,6:0.0}°  ← ignored by design; steering only uses the twist\n" +
            $"gyro zero-offset {_steering.GyroBiasDegSec,5:0.00} °/s  " +
            $"[{(_steering.GyroBiasReady ? "LEARNED" : "learning…")}]  " +
            $"pad {(_steering.PadStill ? "STILL — refining offset" : "moving")}  " +
            $"(mahony {_steering.MahonyIntegralDegSec:0.00} °/s)\n" +
            $"gravity lock {GravityLockText()}\n" +
            $"wheel {_steering.WheelAxisText}";
    }

    /// <summary>
    /// Yerçekimi kilidinin canlı durumu. "HOLDING" iken açı, gyro'dan bağımsız bir MUTLAK
    /// ölçüme (yerçekimine) çekiliyor → sıfır noktası kayamaz. Kolu eğdiğinde ya da masaya
    /// koyduğunda ölçüm kirlendiği için kendiliğinden bırakır.
    /// </summary>
    private string GravityLockText()
    {
        if (_steering == null) return "";
        if (_steering.GravityLocked)
            return $"HOLDING — gravity says {_steering.GravityAngleDeg,0:0.0}°, "
                 + $"gyro says {_steering.AngleDeg,0:0.0}°";
        double g = _steering.GravityAngleDeg;
        string reading = double.IsNaN(g) ? "no reading" : $"gravity says {g:0.0}°";
        return $"released — {_steering.GravityLockWhy}  [{reading}]";
    }

    // ---------- Oyuna özel direksiyon profilleri ----------

    /// <summary>Profil listesini kütüphaneden kurar. Özel profili olanlar ● ile işaretlenir.</summary>
    private void RefreshProfileCombo()
    {
        if (RaceProfileCombo == null || _config == null) return;

        string keep = _editProfileKey;
        RaceProfileCombo.Items.Clear();
        RaceProfileCombo.Items.Add(new ComboBoxItem
        {
            Content = GS("Default (all games)", "Varsayılan (tüm oyunlar)"),
            Tag = ""
        });

        foreach (GameEntry g in _config.Config.GameLibrary
                     .OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase))
        {
            bool custom = _config.Config.Steering.Games.ContainsKey(g.ProcessName);
            RaceProfileCombo.Items.Add(new ComboBoxItem
            {
                Content = (custom ? "● " : "") + g.Name,
                Tag = g.ProcessName
            });
        }

        int idx = 0;
        for (int i = 0; i < RaceProfileCombo.Items.Count; i++)
        {
            if ((string?)((ComboBoxItem)RaceProfileCombo.Items[i]).Tag == keep) { idx = i; break; }
        }
        RaceProfileCombo.SelectedIndex = idx; // RaceProfile_Changed'i tetikler → profili yükler
    }

    private void RaceProfile_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_config == null || RaceProfileCombo.SelectedItem is not ComboBoxItem item) return;

        _editProfileKey = item.Tag as string ?? "";
        SteeringProfile p = _editProfileKey.Length == 0
            ? _config.Config.Steering.DefaultProfile()
            : _config.Config.Steering.ProfileFor(_editProfileKey);

        LoadProfileIntoUi(p);
        ApplyProfileToService(p); // canlı önizleme: gösterge seçili profile göre davransın
        UpdateProfileHint();
    }

    private void LoadProfileIntoUi(SteeringProfile p)
    {
        bool wasReady = _uiReady;
        _uiReady = false; // slider'ları doldururken config'e geri yazma
        RaceLockSlider.Value = p.LockDegrees;
        RaceDeadSlider.Value = p.DeadzoneDegrees;
        RaceExpoSlider.Value = p.Expo * 100;
        RaceAdzSlider.Value = p.AntiDeadzone * 100;
        RaceInvertCheck.IsChecked = p.Invert;
        RaceAutoEnableCheck.IsChecked = p.AutoEnable;
        // "Bu oyunda otomatik aç" sadece bir OYUN profili seçiliyken anlamlı
        RaceAutoEnableCheck.IsEnabled = _editProfileKey.Length > 0;
        _uiReady = wasReady;
    }

    /// <summary>Seçili oyunun profili: oyun açılınca direksiyon modu kendiliğinden açılsın mı?</summary>
    private void RaceAutoEnable_Click(object sender, RoutedEventArgs e)
    {
        if (!_uiReady || _config == null) return;
        bool on = RaceAutoEnableCheck.IsChecked == true;
        UpdateEditedProfile(p => p.AutoEnable = on);
        _config.Save();
        Log(on
            ? $"Steering will turn on automatically in {_editProfileKey}."
            : $"Steering will no longer auto-start in {_editProfileKey}.");
    }

    private void ApplyProfileToService(SteeringProfile p)
    {
        if (_steering == null) return;
        _steering.LockDegrees = p.LockDegrees;
        _steering.DeadzoneDegrees = p.DeadzoneDegrees;
        _steering.Expo = p.Expo;
        _steering.Invert = p.Invert;
        _steering.AntiDeadzone = p.AntiDeadzone;
        _steering.Smoothing = p.Smoothing;
    }

    /// <summary>Bir slider/toggle değişti → düzenlenen profile yaz (yoksa varsayılandan doğur).</summary>
    private void UpdateEditedProfile(Action<SteeringProfile> set)
    {
        if (!_uiReady || _config == null) return;
        SteeringConfig sc = _config.Config.Steering;

        if (_editProfileKey.Length == 0)
        {
            SteeringProfile d = sc.DefaultProfile();
            set(d);
            sc.SetDefaultProfile(d);
        }
        else
        {
            if (!sc.Games.TryGetValue(_editProfileKey, out SteeringProfile? p))
            {
                p = sc.DefaultProfile();          // yeni oyun profili varsayılandan doğar
                sc.Games[_editProfileKey] = p;
            }
            set(p);
        }
        UpdateProfileHint();
    }

    /// <summary>
    /// Öne bir OYUN geldiğinde onun profilini uygular ve profili "otomatik aç" diyorsa
    /// direksiyon modunu başlatır. Oyundan çıkılınca otomatik açılmış modu kapatır.
    /// Masaüstü uygulamalarında profil DEĞİŞTİRİLMEZ — Racing sayfasında ayar yaparken
    /// seçtiğin profil ezilmesin diye.
    /// </summary>
    private void AutoApplySteeringProfile(string proc)
    {
        if (_steering == null || _config == null) return;

        bool isGame = proc.Length > 0 && _config.Config.GameLibrary.Any(
            g => string.Equals(g.ProcessName, proc, StringComparison.OrdinalIgnoreCase));

        if (!isGame)
        {
            // Oyundan çıkıldı → otomatik açılmış direksiyon modunu kapat (elle açılana dokunma)
            if (_wheelAutoStarted) SetSteeringMode(false, auto: true);
            return;
        }

        SteeringProfile p = _config.Config.Steering.ProfileFor(proc);
        ApplyProfileToService(p);
        bool custom = _config.Config.Steering.Games.ContainsKey(proc);
        Log($"Steering profile → {proc} ({(custom ? "custom" : "default")}, full lock {p.LockDegrees:0}°)");

        if (p.AutoEnable) SetSteeringMode(true, auto: true);
        else if (_wheelAutoStarted) SetSteeringMode(false, auto: true);
    }

    private void RaceProfileReset_Click(object sender, RoutedEventArgs e)
    {
        if (_config == null) return;
        SteeringConfig sc = _config.Config.Steering;

        if (_editProfileKey.Length == 0)
            sc.SetDefaultProfile(new SteeringProfile()); // fabrika ayarına dön
        else
            sc.Games.Remove(_editProfileKey);            // özel profili sil → varsayılana düşer
        _config.Save();

        SteeringProfile p = _editProfileKey.Length == 0
            ? sc.DefaultProfile()
            : sc.ProfileFor(_editProfileKey);
        LoadProfileIntoUi(p);
        ApplyProfileToService(p);
        RefreshProfileCombo();
    }

    private void UpdateProfileHint()
    {
        if (RaceProfileHint == null || _config == null) return;
        SteeringConfig sc = _config.Config.Steering;

        string txt;
        if (_editProfileKey.Length == 0)
        {
            txt = GS("Used by every game without its own profile.",
                     "Kendi profili olmayan tüm oyunlar bunu kullanır.");
        }
        else if (sc.Games.ContainsKey(_editProfileKey))
        {
            txt = GS($"Custom profile for {_editProfileKey} — applied automatically when it starts.",
                     $"{_editProfileKey} için özel profil — oyun açılınca otomatik uygulanır.");
        }
        else
        {
            txt = GS($"No profile yet for {_editProfileKey} — move any slider to create one.",
                     $"{_editProfileKey} için henüz profil yok — bir slider'ı oynat, oluşsun.");
        }

        if (_activeProcess.Length > 0)
            txt += GS($"   ▸ running now: {_activeProcess}", $"   ▸ şu an çalışan: {_activeProcess}");

        RaceProfileHint.Text = txt;
    }

    private void RaceInvert_Click(object sender, RoutedEventArgs e)
    {
        if (!_uiReady || _steering == null) return;
        bool inv = RaceInvertCheck.IsChecked == true;
        _steering.Invert = inv; // yalnız çıkışı etkiler
        UpdateEditedProfile(p => p.Invert = inv);
        _config!.Save();
    }

    private void RaceLock_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        double v = e.NewValue;
        if (RaceLockValue != null) RaceLockValue.Text = $"{(int)v}°";
        if (_steering != null) _steering.LockDegrees = v;
        UpdateEditedProfile(p => p.LockDegrees = v);
    }

    private void RaceDead_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        double v = e.NewValue;
        if (RaceDeadValue != null) RaceDeadValue.Text = $"{(int)v}°";
        if (_steering != null) _steering.DeadzoneDegrees = v;
        UpdateEditedProfile(p => p.DeadzoneDegrees = v);
    }

    private void RaceExpo_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        double v = e.NewValue / 100.0;
        if (RaceExpoValue != null) RaceExpoValue.Text = $"{(int)e.NewValue}%";
        if (_steering != null) _steering.Expo = v;
        UpdateEditedProfile(p => p.Expo = v);
    }

    /// <summary>Oyunun kendi ölü bölgesini telafi eder (F1'de sol stick ~0.10 altını yok sayıyor).</summary>
    private void RaceAdz_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        double v = e.NewValue / 100.0;
        if (RaceAdzValue != null) RaceAdzValue.Text = $"{(int)e.NewValue}%";
        if (_steering != null) _steering.AntiDeadzone = v;
        UpdateEditedProfile(p => p.AntiDeadzone = v);
    }

    /// <summary>Sanal Xbox kolunu aç/kapat — oyunun okuyacağı kol budur (elle).</summary>
    private void RaceWheelMode_Click(object sender, RoutedEventArgs e)
    {
        SetSteeringMode(RaceWheelModeCheck.IsChecked == true, auto: false);
    }

    /// <summary>
    /// Direksiyon modunu tek yerden aç/kapatır. auto=true ise oyun tarafından tetiklenmiştir;
    /// oyundan çıkınca yine otomatik kapatılır (elle açılanı kapatmayız).
    /// </summary>
    private void SetSteeringMode(bool on, bool auto)
    {
        if (_vpad == null) return;

        if (on)
        {
            if (_wheelMode) return;
            if (!_vpad.Start())
            {
                if (RaceWheelModeCheck != null) RaceWheelModeCheck.IsChecked = false;
                Log("Steering mode failed to start: " + _vpad.LastError);
                UpdateRaceOutputStatus();
                return;
            }
            _wheelMode = true;
            _wheelAutoStarted = auto;
            // Sanal kol XInput'ta görünür; PadShell kendi çıkışını okuyup fareyi
            // sürüklemesin diye masaüstü enjeksiyonunu duraklatıyoruz.
            if (_controller != null) _controller.Enabled = false;
            Log(auto ? "Steering mode ON (auto — game started)." : "Steering mode ON.");
        }
        else
        {
            if (!_wheelMode) return;
            _wheelMode = false;
            _wheelAutoStarted = false;
            _vpad.Stop();
            _haptic?.Reset();
            _psReader?.SetRumble(0, 0); // motorları sustur
            if (_controller != null) _controller.Enabled = true;
            Log(auto ? "Steering mode OFF (auto — left the game)." : "Steering mode OFF.");
        }

        if (RaceWheelModeCheck != null) RaceWheelModeCheck.IsChecked = _wheelMode;
        UpdateRaceOutputStatus();
    }

    // ---- Titreşim (dokunsal geri bildirim) ----

    private void RaceHapticCenter_Click(object sender, RoutedEventArgs e)
    {
        if (!_uiReady || _haptic == null || _config == null) return;
        _haptic.CenterFeedback = RaceHapticCenterCheck.IsChecked == true;
        _config.Config.Steering.HapticCenter = _haptic.CenterFeedback;
        _config.Save();
        if (!_haptic.CenterFeedback) _psReader?.SetRumble(0, 0);
    }

    private void RaceHapticGame_Click(object sender, RoutedEventArgs e)
    {
        if (!_uiReady || _haptic == null || _config == null) return;
        _haptic.ForwardGameRumble = RaceHapticGameCheck.IsChecked == true;
        _config.Config.Steering.HapticGameRumble = _haptic.ForwardGameRumble;
        _config.Save();
    }

    private void RaceHaptic_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        double v = e.NewValue / 100.0;
        if (RaceHapticValue != null) RaceHapticValue.Text = $"{(int)e.NewValue}%";
        if (_haptic != null) _haptic.Strength = v;
        if (_uiReady && _config != null) _config.Config.Steering.HapticStrength = v;
    }

    private void RacePass_Click(object sender, RoutedEventArgs e)
    {
        if (_vpad != null) _vpad.PassThrough = RacePassCheck.IsChecked == true;
        UpdateRaceOutputStatus();
    }

    private void UpdateRaceOutputStatus()
    {
        if (RaceOutputStatus == null || _vpad == null) return;

        if (!_vpad.Connected)
        {
            RaceOutputStatus.Text = string.IsNullOrEmpty(_vpad.LastError)
                ? GS("Off. Turn on to create a virtual Xbox pad the game reads — steering lands on its left stick X.",
                     "Kapalı. Aç: oyunun okuyacağı sanal bir Xbox kolu yaratılır — direksiyon onun sol stick X'ine biner.")
                : GS($"Failed: {_vpad.LastError}", $"Başarısız: {_vpad.LastError}");
            return;
        }

        RaceOutputStatus.Text = _vpad.PassThrough
            ? GS("ON — steering on left stick X, and all DS4 buttons/triggers passed through. In F1, use this 'Xbox 360 Controller'. (PadShell's desktop control is paused while this is on.)",
                 "AÇIK — sol stick X'te direksiyon, tüm DS4 buton/tetikleri de aktarılıyor. F1'de bu 'Xbox 360 Controller'ı seç. (Bu açıkken PadShell'in masaüstü kontrolü duraklar.)")
            : GS("ON — steering only. Buttons/triggers still come from your DS4 directly in the game.",
                 "AÇIK — sadece direksiyon. Buton/tetikler oyunda doğrudan DS4'ten gidiyor.");
    }

    /// <summary>Eksen bulununca config'e yazar — bir daha kalibrasyona gerek kalmaz.</summary>
    private void SaveSteeringAxis()
    {
        if (_steering == null || _config == null) return;
        (double x, double y, double z) = _steering.AxisVector;
        SteeringConfig sc = _config.Config.Steering;
        sc.AxisCalibrated = true;
        sc.AxisFromGyro = true; // yeni (gyro tabanlı) yöntemle ölçüldü
        sc.AxisX = x; sc.AxisY = y; sc.AxisZ = z;
        _config.Save();
        Log($"Wheel axis calibrated & saved: ({x:0.00}, {y:0.00}, {z:0.00})");
    }

    private void RaceRecenter_Click(object sender, RoutedEventArgs e)
    {
        _steering?.Recenter();
        Log("Steering recentered.");
    }

    /// <summary>
    /// Düzeltmenin hızı (1/sn). Gerçek kayıtla seçildi: 0.8, enjekte edilen 8°'lik birikmiş
    /// hatayı birkaç saniyede siliyor ama çevirirkenki açıyı bozmuyor (2.0 bozmaya başlıyordu).
    /// </summary>
    private const double DefaultGravityGain = 0.8;

    private void RaceGravLock_Changed(object sender, RoutedEventArgs e)
    {
        if (!_uiReady || _config == null || _steering == null) return;
        bool on = RaceGravLockCheck.IsChecked == true;
        _config.Config.Steering.GravityLock = on;
        _steering.GravityLockGain = on ? DefaultGravityGain : 0;
        _config.Save();
        Log(on ? "Gravity lock ON — zero point can no longer drift."
               : "Gravity lock OFF — angle is gyro-only (will drift over time).");
    }

    /// <summary>Rehberli kalibrasyonu başlatır (4 adım: bias → eksen → sıfır → kilit açısı).</summary>
    private void RaceCalibrateWheel_Click(object sender, RoutedEventArgs e)
    {
        _steering?.StartCalibration();
        Log("Calibration started — follow the on-screen steps.");
    }

    private void RaceCalCancel_Click(object sender, RoutedEventArgs e)
    {
        _steering?.CancelCalibration();
        if (RaceCalPanel != null) RaceCalPanel.Visibility = Visibility.Collapsed;
        Log("Calibration cancelled.");
    }

    /// <summary>Kalibrasyon panelini adıma göre günceller (RaceTick'ten, ~60 Hz).</summary>
    private void UpdateCalibrationPanel()
    {
        if (RaceCalPanel == null || _steering == null) return;

        CalStep step = _steering.Step;
        if (step == CalStep.None)
        {
            RaceCalPanel.Visibility = Visibility.Collapsed;
            return;
        }
        RaceCalPanel.Visibility = Visibility.Visible;

        (string title, string hint) = step switch
        {
            CalStep.Rest => (
                GS("Step 1 of 4 — put the pad down", "Adım 1/4 — kolu bırak"),
                GS("Lay the controller on a table and DON'T TOUCH IT. Measuring the gyro's zero-offset — this is what makes the angle drift on its own.",
                   "Kolu masaya koy ve DOKUNMA. Gyro'nun sıfır kaymasını ölçüyorum — açının kendi kendine kaymasının sebebi budur.")),

            CalStep.Sweep => (
                GS("Step 2 of 4 — sweep like a wheel", "Adım 2/4 — direksiyon gibi süpür"),
                GS("Hold it like a steering wheel and turn LEFT ↔ RIGHT, wide, several times. ONLY turn — do NOT tilt it forward/back. I'm measuring the axis you actually turn around; quality must reach 0.85.",
                   "Direksiyon gibi tut ve SAĞA ↔ SOLA geniş geniş, birkaç kez çevir. SADECE çevir — öne/arkaya EĞME. Gerçekte hangi eksen etrafında çevirdiğini ölçüyorum; kalite 0.85'e ulaşmalı.")),

            CalStep.Center => (
                GS("Step 3 of 4 — hold it straight", "Adım 3/4 — düz tut"),
                GS("Axis found. Now hold the pad in the STRAIGHT-AHEAD position and keep it still. This becomes your zero.",
                   "Eksen bulundu. Şimdi kolu DÜZ konumda tut ve sabit kal. Burası senin sıfır noktan olacak.")),

            CalStep.FullRight => (
                GS("Step 4 of 4 — turn fully RIGHT", "Adım 4/4 — SAĞA sonuna kadar çevir"),
                GS("Turn RIGHT as far as your wrists comfortably allow, and HOLD it there. That angle becomes 100% steering — and it also sets the direction, so you never touch Invert.",
                   "Bileğinin rahatça izin verdiği kadar SAĞA çevir ve orada TUT. O açı %100 direksiyon olacak — yönü de buradan buluyorum, Invert'e hiç dokunmayacaksın.")),

            CalStep.Done => (
                GS("Calibration complete ✓", "Kalibrasyon tamam ✓"),
                GS("Axis, zero, direction and full-lock angle are all measured and saved.",
                   "Eksen, sıfır, yön ve tam kilit açısı ölçülüp kaydedildi.")),

            _ => (
                GS("Calibration failed", "Kalibrasyon başarısız"),
                _steering.FailReason)
        };

        RaceCalStep.Text = title;
        RaceCalHint.Text = hint;
        RaceCalBar.Width = Math.Clamp(_steering.StepProgress, 0, 1) * 424; // panel iç genişliği

        RaceCalMeter.Text = step switch
        {
            CalStep.Sweep => GS(
                $"sweep quality {_steering.SweepQuality:0.00} / 0.85   (1.00 = perfectly single-axis)",
                $"süpürme kalitesi {_steering.SweepQuality:0.00} / 0.85   (1.00 = kusursuz tek eksen)"),
            CalStep.Rest => GS(
                $"gyro zero-offset {_steering.GyroBiasDegSec:0.00} °/s   pad {(_steering.PadStill ? "STILL" : "MOVING — let go!")}",
                $"gyro sıfır kayması {_steering.GyroBiasDegSec:0.00} °/s   kol {(_steering.PadStill ? "SABİT" : "HAREKETLİ — bırak!")}"),
            CalStep.FullRight => GS(
                $"angle {_steering.AngleDeg:+0;-0;0}°   hold it steady…",
                $"açı {_steering.AngleDeg:+0;-0;0}°   sabit tut…"),
            CalStep.Done => GS(
                $"full lock {_steering.SuggestedLockDeg:0}°   direction {(_steering.SuggestInvert ? "inverted" : "normal")}",
                $"tam kilit {_steering.SuggestedLockDeg:0}°   yön {(_steering.SuggestInvert ? "ters" : "normal")}"),
            _ => ""
        };

        RaceCalCancelBtn.Content = step is CalStep.Done or CalStep.Failed
            ? GS("Close", "Kapat")
            : GS("Cancel", "İptal");
    }

    /// <summary>Kalibrasyon bitti: eksen + yön + kilit açısını profile yaz ve kaydet.</summary>
    private void OnCalibrationDone()
    {
        if (_steering == null || _config == null) return;

        SaveSteeringAxis(); // eksen + AxisFromGyro

        bool inv = _steering.SuggestInvert;
        double lockDeg = _steering.SuggestedLockDeg;

        bool wasReady = _uiReady;
        _uiReady = true; // handler'lar profile yazsın
        RaceInvertCheck.IsChecked = inv;
        _steering.Invert = inv;
        UpdateEditedProfile(p => p.Invert = inv);
        RaceLockSlider.Value = lockDeg; // handler servisi + profili günceller
        _uiReady = wasReady;

        _config.Save();
        Log($"Calibration done — full lock {lockDeg:0}°, direction {(inv ? "inverted" : "normal")}.");
    }

    /// <summary>
    /// Ham IMU akışını 10 sn boyunca CSV'ye yazar. Bilinen bir hareket yapılırken
    /// kaydedilir; sonra çevrimdışı analizle eksenler/ilişkiler kesin olarak çıkarılır.
    /// </summary>
    private void RaceRecord_Click(object sender, RoutedEventArgs e)
    {
        lock (_imuLog)
        {
            _imuLog.Clear();
            // Ham sensör + UYGULAMANIN O ANDAKİ İÇ DURUMU. İkincisi şart: ham veriyi çevrimdışı
            // aynı koddan geçirip aynı sonucu alamadığımızda, farkın canlı döngüde olduğunu
            // (bayat örnek, dt, kilit durumu) ancak böyle görebiliyoruz.
            _imuLog.AppendLine("ms,gx,gy,gz,ax,ay,az,angle,gravAngle,gravLocked,still,bias,mahony,wheelMode,rumble");
        }
        _recordStart = DateTime.Now;
        _recording = true;
        Log("IMU recording started (20 s) — move the pad in ALL directions now.");
    }

    /// <summary>Arka plan döngüsünden çağrılır (~250 Hz) — türev alınacağı için yüksek hız şart.</summary>
    private void RecordSample(in ImuReading imu)
    {
        double ms = (DateTime.Now - _recordStart).TotalMilliseconds;

        SteeringService? st = _steering;
        lock (_imuLog)
        {
            _imuLog.AppendLine(string.Format(
                System.Globalization.CultureInfo.InvariantCulture,
                "{0:0.0},{1},{2},{3},{4},{5},{6},{7:0.00},{8:0.00},{9},{10},{11:0.000},{12:0.000},{13},{14}",
                ms, imu.GyroX, imu.GyroY, imu.GyroZ, imu.AccelX, imu.AccelY, imu.AccelZ,
                st?.AngleDeg ?? 0,
                st == null || double.IsNaN(st.GravityAngleDeg) ? -999 : st.GravityAngleDeg,
                st?.GravityLocked == true ? 1 : 0,
                st?.PadStill == true ? 1 : 0,
                st?.GyroBiasDegSec ?? 0,
                st?.MahonyIntegralDegSec ?? 0,
                _wheelMode ? 1 : 0,
                _haptic == null ? 0 : Math.Max(_haptic.OutWeak, _haptic.OutStrong)));
        }

        if (ms >= 20000)
        {
            _recording = false;
            Dispatcher.InvokeAsync(FinishRecording);
        }
    }

    private void FinishRecording()
    {
        _recording = false;
        string path = System.IO.Path.Combine(AppContext.BaseDirectory, "imu-log.csv");
        // Her kayıt aynı dosyaya yazılıyordu; yeni kayıt eskisini yok ediyordu. Karşılaştırma
        // yapabilmek için zaman damgalı bir kopya da bırak.
        string stamped = System.IO.Path.Combine(
            AppContext.BaseDirectory, $"imu-log-{DateTime.Now:yyyyMMdd-HHmmss}.csv");
        try
        {
            string text;
            lock (_imuLog) text = _imuLog.ToString();
            System.IO.File.WriteAllText(path, text);
            System.IO.File.WriteAllText(stamped, text);
            Log($"IMU recording saved: {path}  (+ {System.IO.Path.GetFileName(stamped)})");
        }
        catch (Exception ex)
        {
            Log("IMU recording failed: " + ex.Message);
        }
    }

    #endregion


    #region Ayarlar arayüzü

    /// <summary>Ayar kontrollerini config değerlerinden doldurur.</summary>
    private void InitSettingsUi()
    {
        PadShellConfig cfg = _config!.Config;
        ProfileSettings profile = _config.Profile;
        _uiReady = false;

        ConfigPathText.Text = $"{L.T("Lbl_ConfigFile")}{_config.ConfigPath}";
        try { AutoStartCheck.IsChecked = StartupManager.IsEnabled(); } catch { }
        StartMinimizedCheck.IsChecked = cfg.StartMinimized;
        QuickMenuHoldCheck.IsChecked = cfg.QuickMenuHoldToShow;
        AutoOpenKeyboardCheck.IsChecked = cfg.AutoOpenKeyboard;
        SymbolsCombo.SelectedIndex = cfg.ButtonSymbols switch { "Xbox" => 1, "PlayStation" => 2, _ => 0 };
        KbComboBox.SelectedIndex = cfg.KeyboardToggleCombo == "R3" ? 1 : 0;
        MouseSpeedSlider.Value = profile.MouseMaxSpeedPxPerSec;
        ScrollSpeedSlider.Value = profile.ScrollNotchesPerSec;
        MouseSpeedLabel.Text = ((int)profile.MouseMaxSpeedPxPerSec).ToString();
        ScrollSpeedLabel.Text = ((int)profile.ScrollNotchesPerSec).ToString();

        if (string.Equals(cfg.Theme, "Light", StringComparison.OrdinalIgnoreCase))
            ThemeLightRadio.IsChecked = true;
        else
            ThemeDarkRadio.IsChecked = true;

        LanguageCombo.SelectedIndex = L.Lang == "tr" ? 1 : 0;

        DesktopFirstList.ItemsSource = _desktopFirst;
        GamesList.ItemsSource = _games;
        DashEventsList.ItemsSource = _events;
        _dashGamesView ??= new System.Windows.Data.ListCollectionView(_games); // Game Library (arama filtreli)
        DashGamesGrid.ItemsSource = _dashGamesView;
        RefreshRules();
        RefreshGames();
        RefreshProfilesUi();

        _remapBoxes ??= new Dictionary<string, ComboBox>
        {
            ["A"] = RemapBoxA, ["B"] = RemapBoxB, ["X"] = RemapBoxX,
            ["Y"] = RemapBoxY, ["LB"] = RemapBoxLB, ["RB"] = RemapBoxRB
        };
        PopulateRemapCombos();
        UpdateRemapLabels();
        SyncDashSettings();
        RefreshProfileCombo();   // direksiyon profilleri + seçili profili slider'lara yükler

        // Titreşim ayarları
        SteeringConfig st = cfg.Steering;
        RaceHapticCenterCheck.IsChecked = st.HapticCenter;
        RaceHapticGameCheck.IsChecked = st.HapticGameRumble;
        RaceHapticSlider.Value = st.HapticStrength * 100;
        RaceGravLockCheck.IsChecked = st.GravityLock;

        _uiReady = true;
    }

    /// <summary>Tüm arayüz metinlerini aktif dile göre ayarlar.</summary>
    private void ApplyLanguage()
    {
        bool wasReady = _uiReady;
        _uiReady = false;

        Title = "PadShell";
        NavItemStatus.Content = MakeNav("", L.T("Nav_Status"));     // Home
        NavItemGames.Content = MakeNav("", L.T("Nav_Games"));       // Game
        NavItemControls.Content = MakeNav("", L.T("Nav_Controls")); // Help
        NavItemSettings.Content = MakeNav("", L.T("Nav_Settings")); // Settings
        NavItemRemap.Content = MakeNav("", L.T("Nav_Remap"));       // Keyboard
        NavItemRacing.Content = MakeNav("", GS("Racing", "Direksiyon")); // Car

        GamesTitleText.Text = L.T("Games_Title");
        GamesHintText.Text = L.T("Games_Hint");
        GameLaunchBtn.Content = L.T("Btn_Launch");
        GameChangeExeBtn.Content = L.T("Btn_ChangeExe");
        GameRemoveBtn.Content = L.T("Btn_RemoveSel");
        GameModeCheck.Content = GS("Game Mode", "Game Mode");
        GamesBrowseBtn.Content = L.T("Btn_Browse");
        GamesScanBtn.Content = L.T("Btn_ScanGames");
        GamesScanFolderBtn.Content = L.T("Btn_ScanFolder");

        // ---- Dashboard ----
        DashTitle.Text = GS("PadShell Dashboard", "PadShell Panosu");
        DashCtrlTitle.Text = GS("Controller Connected", "Kontrolcü Bağlı");
        DashBattLabel.Text = GS("Battery", "Pil");
        DashEventsTitle.Text = GS("Latest System Events", "Son Sistem Olayları");
        DashGamesTitle.Text = GS("Game Library", "Oyun Kütüphanesi");
        DashSearchPlaceholder.Text = GS("Search", "Ara");
        DashBrowseBtn.Content = GS("Browse .exe", "Gözat .exe");
        DashScanBtn.Content = GS("Scan", "Tara");
        DashScanFolderBtn.Content = GS("Scan folder", "Klasör tara");
        DashSettingsTitle.Text = GS("Settings", "Ayarlar");
        DashGenHeader.Text = GS("General", "Genel");
        DashSetAutoLabel.Text = GS("Start with Windows", "Windows ile başlat");
        DashSetMinLabel.Text = GS("Start minimized", "Küçültülmüş başlat");
        DashSetKbLabel.Text = GS("Auto-open keyboard", "Klavyeyi otomatik aç");
        DashSetMouseLabel.Text = GS("Mouse", "Fare");
        DashSetScrollLabel.Text = GS("Scroll speed", "Kaydırma hızı");
        DashRadialHeader.Text = GS("Radial menu", "Radyal menü");
        DashRadialHoldLabel.Text = GS("Hold to open", "Basılı tutarak aç");
        UpdateControllerLabel();
        UpdateDashboard();

        SecProfileHeader.Text = L.T("Sec_Profile");
        ProfileHintText.Text = L.T("Profile_Hint");
        ProfileNewBtn.Content = L.T("Btn_New");
        ProfileDeleteBtn.Content = L.T("Btn_Delete");

        SecGeneralHeader.Text = L.T("Sec_General");
        AutoStartCheck.Content = L.T("Chk_AutoStart");
        StartMinimizedCheck.Content = L.T("Chk_StartMin");
        QuickMenuHoldCheck.Content = L.T("Chk_QuickHold");

        SecKeyboardHeader.Text = L.T("Sec_Keyboard");
        AutoOpenKeyboardCheck.Content = L.T("Chk_AutoKb");
        KbComboLabel.Text = L.T("Lbl_KbCombo");

        SecQuickMenuHeader.Text = L.T("Sec_QuickMenu");
        QuickMenuHintText.Text = L.T("QuickMenu_Hint");
        BuildQuickItemsUi();

        SecAppearanceHeader.Text = L.T("Sec_Appearance");
        SymbolsLabel.Text = L.T("Lbl_Symbols");
        ThemeDarkRadio.Content = L.T("Theme_Dark");
        ThemeLightRadio.Content = L.T("Theme_Light");
        LanguageLabel.Text = L.T("Lbl_Language");

        SecMouseHeader.Text = L.T("Sec_Mouse");
        CursorSpeedLabel.Text = L.T("Lbl_CursorSpeed");
        ScrollSpeedCaption.Text = L.T("Lbl_ScrollSpeed");

        SecFilesHeader.Text = L.T("Sec_Files");
        ConfigPathText.Text = $"{L.T("Lbl_ConfigFile")}{_config!.ConfigPath}";
        OpenFolderBtn.Content = L.T("Btn_OpenFolder");

        DesktopTitleText.Text = L.T("DeskList_Title");
        DesktopHintText.Text = L.T("DeskList_Hint");
        DesktopAddBtn.Content = L.T("Btn_Add");
        DesktopRemoveBtn.Content = L.T("Btn_RemoveSel");

        RemapTitleText.Text = L.T("Remap_Title");
        RemapHintText.Text = L.T("Remap_Hint");
        RemapResetBtn.Content = L.T("Btn_ResetDefault");
        PopulateRemapCombos(); // seçenek etiketleri dile göre yenilenir

        // ---- Direksiyon (Racing) ----
        RaceTitleText.Text = GS("Motion steering (controller gyro)", "Hareketle direksiyon (kol gyro'su)");
        RaceHintText.Text = GS(
            "Press CALIBRATE and follow the 4 steps — it measures the gyro's zero-offset, the axis you actually turn around, your straight-ahead, and how far your wrists comfortably reach (that becomes 100% steering). It also works out the direction, so you never touch Invert. The angle is absolute: no drift, no auto-recenter, no 90° limit, and tilting the pad doesn't affect it. Each game keeps its own profile.",
            "KALİBRE ET'e bas ve 4 adımı izle — gyro'nun sıfır kaymasını, gerçekte hangi eksen etrafında çevirdiğini, düz konumunu ve bileğinin rahatça ne kadar döndüğünü (bu %100 direksiyon olur) ölçer. Yönü de kendi bulur, Invert'e dokunmazsın. Açı mutlaktır: drift yok, kendiliğinden ortalanmaz, 90° sınırı yok, kolu eğmek etkilemez. Her oyunun kendi profili olur.");
        RaceOutLabel.Text = GS("Stick output", "Stick çıkışı");
        RaceProfileLabel.Text = GS("Profile", "Profil");
        RaceProfileResetBtn.Content = GS("Reset", "Sıfırla");
        RaceAutoEnableCheck.Content = GS("Turn steering on automatically in this game",
                                         "Bu oyun açılınca direksiyonu otomatik aç");
        RaceAxisLabel.Text = GS("Direction", "Yön");
        RaceInvertCheck.Content = GS("Invert", "Ters çevir");
        RaceLockLabel.Text = GS("Full lock", "Tam kilit");
        RaceDeadLabel.Text = GS("Deadzone", "Ölü bölge");
        RaceExpoLabel.Text = GS("Expo", "Expo");
        RaceAdzLabel.Text = GS("Anti-deadzone", "Ölü bölge telafisi");
        RaceCalibWheelBtn.Content = GS("Calibrate", "Kalibre et");
        RaceRecenterBtn.Content = GS("Recenter", "Ortala");
        RaceGravLockLabel.Text = GS("Gravity lock (stops zero drift)",
                                    "Yerçekimi kilidi (sıfır kaymasını engeller)");
        RaceGravLockHint.Text = GS(
            "While you are only turning the wheel, gravity gives the true angle — so any drift the gyro built up is erased. Turns itself off when you tilt or set the pad down. Touchpad = instant recenter.",
            "Sadece direksiyonu çevirdiğin sürece gerçek açıyı yerçekimi verir — gyro'nun biriktirdiği kayma silinir. Kolu eğince veya masaya koyunca kendiliğinden kapanır. Touchpad = anında ortala.");
        RaceRecordBtn.Content = GS("Record 20s", "20 sn kaydet");
        RaceOutputTitle.Text = GS("Send to game", "Oyuna gönder");
        RaceWheelModeLabel.Text = GS("Steering mode (virtual Xbox pad)",
                                     "Direksiyon modu (sanal Xbox kolu)");
        RacePassLabel.Text = GS("Also pass through buttons / triggers", "Buton / tetikleri de aktar");

        RaceHapticTitle.Text = GS("Vibration", "Titreşim");
        RaceHapticNote.Text = GS(
            "The pad's motors CANNOT push the wheel back to centre — they are eccentric-mass motors, so their force is a spinning vector that averages to exactly zero (and it's ~300× too weak anyway). For real self-centring you need a mechanical spring. What vibration CAN do is let you FEEL the centre.",
            "Kolun motorları direksiyonu merkeze İTEMEZ — eksantrik kütleli motorlar, ürettikleri kuvvet dönen bir vektördür ve ortalaması tam sıfırdır (zaten ~300 kat da zayıf). Gerçek geri dönüş için mekanik yay gerekir. Titreşimin yapabileceği şey merkezi HİSSETTİRMEKTİR.");
        RaceHapticCenterLabel.Text = GS("Feel the centre (grows with angle, detent at 0, buzz at full lock)",
                                        "Merkez hissi (açıyla artar, 0'da tıkırtı, kilitte uyarı)");
        RaceHapticGameLabel.Text = GS("Pass the game's rumble to the pad (kerbs, lock-ups)",
                                      "Oyunun titreşimini kola aktar (kerb, fren kilitlenmesi)");
        RaceHapticStrengthLabel.Text = GS("Strength", "Şiddet");

        RaceRawTitle.Text = GS("Raw sensors", "Ham sensörler");
        UpdateRaceOutputStatus();

        _tray?.ApplyLanguage();

        _uiReady = wasReady;
    }

    private void PopulateRemapCombos()
    {
        if (_remapBoxes == null) return;
        Dictionary<string, string> remap = _config!.Profile.ButtonRemap;

        foreach ((string key, ComboBox box) in _remapBoxes)
        {
            box.Items.Clear();
            foreach (string optKey in RemapKeys)
                box.Items.Add(new ComboBoxItem { Content = L.T("Opt_" + optKey), Tag = optKey });

            string target = remap.TryGetValue(key, out string? t) ? t : key;
            int index = Array.FindIndex(RemapKeys,
                k => string.Equals(k, target, StringComparison.OrdinalIgnoreCase));
            box.SelectedIndex = index >= 0 ? index : Array.IndexOf(RemapKeys, key);
        }
    }

    private void RefreshRules()
    {
        _rules.Clear();
        foreach (KeyValuePair<string, string> kv in
                 _config!.Config.ProcessModeOverrides.OrderBy(k => k.Key))
        {
            _rules.Add(new RuleItem(kv.Key, kv.Value));
        }

        _desktopFirst.Clear();
        foreach (string p in _config.Config.DesktopFirstProcesses.OrderBy(x => x))
            _desktopFirst.Add(p);
    }

    private void RefreshProfilesUi()
    {
        ProfileCombo.Items.Clear();
        foreach (string name in _config!.Config.Profiles.Keys.OrderBy(x => x))
            ProfileCombo.Items.Add(name);
        ProfileCombo.SelectedItem = _config.Config.Profiles.Keys
            .FirstOrDefault(k => string.Equals(k, _config.Config.ActiveProfile, StringComparison.OrdinalIgnoreCase));

        _tray?.SetProfiles(_config.Config.Profiles.Keys.OrderBy(x => x), _config.Config.ActiveProfile);
    }

    /// <summary>Profili değiştirir ve bağlı her şeyi (hızlar, remap, titreşim) uygular.</summary>
    private void ActivateProfile(string name)
    {
        if (!_config!.Config.Profiles.ContainsKey(name)) return;
        if (string.Equals(_config.Config.ActiveProfile, name, StringComparison.OrdinalIgnoreCase)) return;

        _config.Config.ActiveProfile = name;
        _config.Save();
        _controller?.SetRemap(_config.Profile.ButtonRemap);

        bool wasReady = _uiReady;
        _uiReady = false;
        ProfileSettings p = _config.Profile;
        MouseSpeedSlider.Value = p.MouseMaxSpeedPxPerSec;
        ScrollSpeedSlider.Value = p.ScrollNotchesPerSec;
        PopulateRemapCombos();
        RefreshProfilesUi();
        _uiReady = wasReady;

        _overlay?.Dispatcher.InvokeAsync(() => _overlay.ShowToast($"⚙ {name}"));
        Log($"Profile switched: {name}");
    }

    private void NavList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PanelStatus == null) return; // InitializeComponent sırasında tetiklenir

        int i = NavList.SelectedIndex;
        PanelStatus.Visibility = i == 0 ? Visibility.Visible : Visibility.Collapsed;
        PanelGames.Visibility = i == 1 ? Visibility.Visible : Visibility.Collapsed;
        PanelControls.Visibility = i == 2 ? Visibility.Visible : Visibility.Collapsed;
        PanelSettings.Visibility = i == 3 ? Visibility.Visible : Visibility.Collapsed;
        PanelRemap.Visibility = i == 4 ? Visibility.Visible : Visibility.Collapsed;
        PanelRacing.Visibility = i == 5 ? Visibility.Visible : Visibility.Collapsed;

        // Dashboard'da içerik kartını şeffaflaştır → kartlar koyu zeminde yüzer
        if (ContentCard != null)
        {
            bool dash = i == 0;
            ContentCard.Background = dash ? System.Windows.Media.Brushes.Transparent : (Brush)FindResource("CardBrush");
            ContentCard.Effect = dash ? null : ContentCardShadow;
        }

        // Direksiyon göstergesi sadece o sayfa açıkken dönsün (boşa CPU yakmasın)
        if (i == 5)
        {
            RefreshProfileCombo(); // yeni taranan oyunlar da listede çıksın
            _steering?.Reset();
            _raceTimer?.Start();
        }
        else { _raceTimer?.Stop(); }

        if (PageTitle != null)
            PageTitle.Text = i switch
            {
                0 => "", 1 => L.T("Nav_Games"), 2 => L.T("Nav_Controls"),
                3 => L.T("Nav_Settings"), 4 => L.T("Nav_Remap"),
                5 => GS("Racing", "Direksiyon"), _ => ""
            };

        if (i == 0) // dashboard güncel
        {
            RefreshGames(); RefreshRules(); UpdateDashboard(); SyncDashSettings();
        }
        if (i == 1) RefreshGames();         // kütüphane güncel
        if (i == 2) BuildControlsGuide();   // kola göre semboller güncel
    }

    private void ProfileCombo_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady || ProfileCombo.SelectedItem is not string name) return;
        ActivateProfile(name);
    }

    private void ProfileNew_Click(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;

        int n = 2;
        string name;
        do { name = $"Profile {n++}"; }
        while (_config!.Config.Profiles.ContainsKey(name));

        _config.Config.Profiles[name] = _config.Profile.Clone();
        _config.Config.ActiveProfile = name;
        _config.Save();
        RefreshProfilesUi();
        Log($"Profile created: {name}");
    }

    private void ProfileDelete_Click(object sender, RoutedEventArgs e)
    {
        if (!_uiReady || _config!.Config.Profiles.Count <= 1) return;

        string removed = _config.Config.ActiveProfile;
        _config.Config.Profiles.Remove(removed);
        _config.Config.ActiveProfile = _config.Config.Profiles.Keys.First();
        _config.Save();
        _controller?.SetRemap(_config.Profile.ButtonRemap);

        bool wasReady = _uiReady;
        _uiReady = false;
        ProfileSettings p = _config.Profile;
        MouseSpeedSlider.Value = p.MouseMaxSpeedPxPerSec;
        ScrollSpeedSlider.Value = p.ScrollNotchesPerSec;
        PopulateRemapCombos();
        RefreshProfilesUi();
        _uiReady = wasReady;

        Log($"Profile deleted: {removed}");
    }

    private void AutoStart_Click(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;
        try
        {
            StartupManager.SetEnabled(AutoStartCheck.IsChecked == true);
            Log(AutoStartCheck.IsChecked == true ? "Auto-start enabled." : "Auto-start disabled.");
        }
        catch (Exception ex)
        {
            Log("Auto-start could not be set: " + ex.Message);
        }
    }

    private void StartMinimized_Click(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;
        _config!.Config.StartMinimized = StartMinimizedCheck.IsChecked == true;
        _config.Save();
    }

    private void QuickMenuHold_Click(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;
        _config!.Config.QuickMenuHoldToShow = QuickMenuHoldCheck.IsChecked == true;
        _config.Save();
    }

    /// <summary>Radyal menü öğe listesini (aç/kapat kutuları) aktif dilde kurar.</summary>
    private void BuildQuickItemsUi()
    {
        if (QuickItemsPanel == null) return;
        QuickItemsPanel.Children.Clear();

        foreach ((string key, string labelKey) in QuickItemDefs)
        {
            var cb = new CheckBox
            {
                Content = L.T(labelKey).Replace("\n", " "),
                Tag = key,
                Margin = new Thickness(0, 3, 0, 3),
                IsChecked = _config!.Config.QuickMenuItems.Contains(key, StringComparer.OrdinalIgnoreCase)
            };
            cb.Click += QuickItem_Click;
            QuickItemsPanel.Children.Add(cb);
        }
    }

    private void QuickItem_Click(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;

        // Sabit sırayı koru (QuickItemDefs), sadece işaretli olanları al
        var selected = new List<string>();
        foreach ((string key, _) in QuickItemDefs)
        {
            CheckBox? cb = QuickItemsPanel.Children.OfType<CheckBox>()
                .FirstOrDefault(c => (string)c.Tag == key);
            if (cb?.IsChecked == true) selected.Add(key);
        }
        _config!.Config.QuickMenuItems = selected;
        _config.Save();
    }

    private void AutoOpenKeyboard_Click(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;
        _config!.Config.AutoOpenKeyboard = AutoOpenKeyboardCheck.IsChecked == true;
        _config.Save();
    }

    private void Symbols_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady) return;
        _config!.Config.ButtonSymbols = SymbolsCombo.SelectedIndex switch { 1 => "Xbox", 2 => "PlayStation", _ => "Auto" };
        _config.Save();
        UpdateRemapLabels();
    }

    private void KbCombo_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady) return;
        string combo = KbComboBox.SelectedIndex == 1 ? "R3" : "PS+R3";
        _config!.Config.KeyboardToggleCombo = combo;
        _config.Save();
        if (_keyboard != null) _keyboard.ToggleCombo = combo;
    }

    private void Theme_Changed(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;
        string theme = ThemeLightRadio.IsChecked == true ? "Light" : "Dark";
        App.ApplyTheme(theme);
        _config!.Config.Theme = theme;
        _config.Save();
    }

    private void Language_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady) return;
        string lang = (LanguageCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "en";
        L.Lang = lang;
        _config!.Config.Language = lang;
        _config.Save();
        ApplyLanguage();
    }

    private void MouseSpeed_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (MouseSpeedLabel != null)
            MouseSpeedLabel.Text = ((int)e.NewValue).ToString();
        if (_uiReady) _config!.Profile.MouseMaxSpeedPxPerSec = e.NewValue;
    }

    private void ScrollSpeed_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (ScrollSpeedLabel != null)
            ScrollSpeedLabel.Text = ((int)e.NewValue).ToString();
        if (_uiReady) _config!.Profile.ScrollNotchesPerSec = e.NewValue;
    }

    private void Slider_Committed(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_uiReady) _config?.Save();
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        Process.Start(new ProcessStartInfo(AppContext.BaseDirectory) { UseShellExecute = true });
    }

    private void RefreshGames()
    {
        _games.Clear();
        foreach (GameEntry g in _config!.Config.GameLibrary.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase))
        {
            // Kapak yolu boş/kayıpsa AppId'den yeniden çöz (eski taramalarda kapak dolar)
            string cover = g.CoverPath;
            if ((cover.Length == 0 || !System.IO.File.Exists(cover)) && g.AppId.Length > 0)
                cover = GameScanner.ResolveSteamCover(g.AppId) ?? "";
            _games.Add(new GameView(g.Name, g.ProcessName, g.ExePath,
                TryGetIcon(g.ExePath), TryLoadCover(cover)));
        }
        if (GamesCountText != null)
            GamesCountText.Text = string.Format(L.T("Games_Count"), _games.Count);
    }

    /// <summary>Dikey Steam kapağını dosyadan yükler ve küçültür (yoksa/hatada null).</summary>
    private static ImageSource? TryLoadCover(string path)
    {
        try
        {
            if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path)) return null;
            var bmp = new System.Windows.Media.Imaging.BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            bmp.CreateOptions = System.Windows.Media.Imaging.BitmapCreateOptions.IgnoreImageCache;
            bmp.UriSource = new Uri(path);
            bmp.DecodePixelWidth = 320; // ızgara için yeterli, belleği düşük tutar
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Seçili oyunun modu (Game/Desktop) — App Rules kartından buraya taşındı.</summary>
    private void GamesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (GameModeCheck == null || _config == null) return;
        if (GamesList.SelectedItem is not GameView g)
        {
            GameModeCheck.IsEnabled = false;
            GameModeCheck.IsChecked = false;
            return;
        }
        GameModeCheck.IsEnabled = true;
        bool game = _config.Config.ProcessModeOverrides.TryGetValue(g.ProcessName, out string? m)
                    && string.Equals(m, "Game", StringComparison.OrdinalIgnoreCase);
        bool wasReady = _uiReady;
        _uiReady = false;
        GameModeCheck.IsChecked = game;
        _uiReady = wasReady;
    }

    private void GameMode_Click(object sender, RoutedEventArgs e)
    {
        if (!_uiReady || _config == null) return;
        if (GamesList.SelectedItem is not GameView g) return;

        bool game = GameModeCheck.IsChecked == true;
        _config.Config.ProcessModeOverrides[g.ProcessName] = game ? "Game" : "Desktop";
        _config.Save();
        RefreshRules();
        Log($"{g.ProcessName} → {(game ? "Game" : "Desktop")} mode");
    }

    /// <summary>Oyunun exe'sinden gömülü ikonunu WPF görüntüsü olarak çıkarır (yoksa null).</summary>
    private static ImageSource? TryGetIcon(string exePath)
    {
        try
        {
            if (!System.IO.File.Exists(exePath)) return null;
            using System.Drawing.Icon? ico = System.Drawing.Icon.ExtractAssociatedIcon(exePath);
            if (ico == null) return null;
            ImageSource src = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(
                ico.Handle, System.Windows.Int32Rect.Empty,
                System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
            src.Freeze(); // UI thread dışından da güvenli kullanım
            return src;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Seçili oyunu başlatır (açılınca Game kuralı sayesinde Game Mode'a geçer).</summary>
    private void GameLaunch_Click(object sender, RoutedEventArgs e)
    {
        if (GamesList.SelectedItem is GameView g) LaunchGame(g);
    }

    /// <summary>Kapak kartındaki "Play" butonu — seçimden bağımsız o oyunu başlatır.</summary>
    private void GameCardPlay_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is GameView g) LaunchGame(g);
    }

    /// <summary>Dashboard'daki Oyun Kütüphanesi kartında çift tık.</summary>
    private void DashGameLaunch_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (DashGamesGrid.SelectedItem is GameView g) LaunchGame(g);
    }

    /// <summary>Dashboard Oyun Kütüphanesi arama kutusu — kapak ızgarasını filtreler.</summary>
    private void DashSearch_Changed(object sender, TextChangedEventArgs e)
    {
        if (_dashGamesView == null) return;
        string term = DashSearchBox.Text.Trim();
        if (DashSearchPlaceholder != null)
            DashSearchPlaceholder.Visibility = term.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        _dashGamesView.Filter = term.Length == 0
            ? null
            : o => o is GameView g && g.Name.Contains(term, StringComparison.OrdinalIgnoreCase);
    }

    private void LaunchGame(GameView g)
    {
        if (!System.IO.File.Exists(g.ExePath))
        {
            Log($"Launch failed: file not found — {g.ExePath}");
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(g.ExePath)
            {
                UseShellExecute = true,
                WorkingDirectory = System.IO.Path.GetDirectoryName(g.ExePath) ?? ""
            });
            Log($"Launching: {g.Name}");
        }
        catch (Exception ex)
        {
            Log($"Launch failed: {ex.Message}");
        }
    }

    private void GameRemove_Click(object sender, RoutedEventArgs e)
    {
        if (GamesList.SelectedItem is not GameView g) return;
        _config!.Config.GameLibrary.RemoveAll(
            x => string.Equals(x.ProcessName, g.ProcessName, StringComparison.OrdinalIgnoreCase));
        _config.Save();
        RefreshGames();
    }

    /// <summary>Seçili oyunun exe'sini elle değiştirir (yanlış tespit edilen oyunlar için).</summary>
    private void GameChangeExe_Click(object sender, RoutedEventArgs e)
    {
        if (GamesList.SelectedItem is not GameView g) return;

        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "Programs (*.exe)|*.exe",
            Title = L.T("Btn_ChangeExe"),
            InitialDirectory = System.IO.File.Exists(g.ExePath)
                ? System.IO.Path.GetDirectoryName(g.ExePath) : null
        };
        if (dlg.ShowDialog() != true) return;

        string newExe = dlg.FileName;
        string newProc = System.IO.Path.GetFileNameWithoutExtension(newExe);
        if (newProc.Length == 0) return;

        GameEntry? entry = _config!.Config.GameLibrary.FirstOrDefault(
            x => string.Equals(x.ProcessName, g.ProcessName, StringComparison.OrdinalIgnoreCase));
        if (entry == null) return;

        // Eski mod kuralını kaldır, exe/process'i güncelle, yeni kuralı yaz
        _config.Config.ProcessModeOverrides.Remove(entry.ProcessName);
        entry.ExePath = newExe;
        entry.ProcessName = newProc;
        _config.Config.ProcessModeOverrides[newProc] = "Game";
        _config.Save();
        RefreshRules();
        RefreshGames();
        Log($"Game exe changed: {entry.Name} → {newProc}");
    }

    /// <summary>
    /// Taranan oyunları hem Game kuralına hem de başlatılabilir kütüphaneye ekler.
    /// Aynı isimli eski kayıt farklı bir exe'ye bağlıysa (yanlış tespit) düzeltir.
    /// Var olan kayıtların Steam appid/kapak bilgisini de tazeler.
    /// </summary>
    private int RegisterGames(List<GameInfo> found)
    {
        int added = 0;
        foreach (GameInfo g in found)
        {
            // Aynı isimli ama farklı exe'ye bağlı eski (yanlış) kaydı temizle
            GameEntry? old = _config!.Config.GameLibrary.FirstOrDefault(
                x => string.Equals(x.Name, g.Name, StringComparison.OrdinalIgnoreCase) &&
                     !string.Equals(x.ProcessName, g.ProcessName, StringComparison.OrdinalIgnoreCase));
            if (old != null)
            {
                _config.Config.GameLibrary.Remove(old);
                _config.Config.ProcessModeOverrides.Remove(old.ProcessName);
            }

            if (!_config.Config.ProcessModeOverrides.ContainsKey(g.ProcessName))
            {
                _config.Config.ProcessModeOverrides[g.ProcessName] = "Game";
                added++;
            }

            string cover = GameScanner.ResolveSteamCover(g.AppId) ?? "";
            GameEntry? entry = _config.Config.GameLibrary.FirstOrDefault(
                x => string.Equals(x.ProcessName, g.ProcessName, StringComparison.OrdinalIgnoreCase));
            if (entry == null)
            {
                _config.Config.GameLibrary.Add(new GameEntry
                {
                    Name = g.Name, ProcessName = g.ProcessName, ExePath = g.ExePath,
                    AppId = g.AppId, CoverPath = cover
                });
            }
            else
            {
                // Var olan kayda kapak bilgisini tazele (kapaksız eski kayıtlar dolar)
                if (g.AppId.Length > 0) entry.AppId = g.AppId;
                if (cover.Length > 0) entry.CoverPath = cover;
            }
        }
        _config!.Save();
        return added;
    }

    /// <summary>Dosya seçiciyle bir .exe seç → o process için Game kuralı ekle.</summary>
    private void BrowseExe_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "Programs (*.exe)|*.exe",
            Title = L.T("Btn_Browse")
        };
        if (dlg.ShowDialog() != true) return;

        string name = System.IO.Path.GetFileNameWithoutExtension(dlg.FileName);
        if (name.Length == 0) return;

        RegisterGames(new List<GameInfo> { new(name, name, dlg.FileName) });
        RefreshRules();
        RefreshGames();
        Log($"Rule added: {name} → Game");
    }

    /// <summary>Tarama butonları hem Oyunlar sayfasında hem dashboard kartında var — ikisini de yönet.</summary>
    private void SetScanUi(bool busy, string status)
    {
        GamesScanBtn.IsEnabled = !busy;
        GamesScanFolderBtn.IsEnabled = !busy;
        DashScanBtn.IsEnabled = !busy;
        DashScanFolderBtn.IsEnabled = !busy;
        GamesScanStatus.Text = status;
        DashScanStatus.Text = status;
    }

    /// <summary>Steam/Epic kütüphanelerini tarayıp bulunan oyunları Game kuralına ekler.</summary>
    private async void ScanGames_Click(object sender, RoutedEventArgs e)
    {
        SetScanUi(busy: true, L.T("Scan_Running"));

        List<GameInfo> found = await Task.Run(GameScanner.Scan);

        int added = RegisterGames(found);
        RefreshRules();
        RefreshGames();

        SetScanUi(busy: false, string.Format(L.T("Scan_Done"), found.Count, added));
        Log($"Game scan: {found.Count} found, {added} newly added.");
    }

    /// <summary>Bir klasör seç → her alt klasörün ana exe'sini oyun olarak ekle (crackli oyunlar için).</summary>
    private async void ScanFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new System.Windows.Forms.FolderBrowserDialog { Description = L.T("Btn_ScanFolder") };
        if (dlg.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
        string folder = dlg.SelectedPath;

        SetScanUi(busy: true, L.T("Scan_Running"));

        List<GameInfo> found = await Task.Run(() => GameScanner.ScanFolder(folder));

        int added = RegisterGames(found);
        RefreshRules();
        RefreshGames();

        SetScanUi(busy: false, string.Format(L.T("Scan_Done"), found.Count, added));
        Log($"Folder scan ({folder}): {found.Count} found, {added} newly added.");
    }

    // ---- Dashboard hızlı ayarlar (ana Ayarlar sayfasıyla senkron tutulur) ----

    private void SyncDashSettings()
    {
        if (DashSetAutoStart == null) return;
        bool wasReady = _uiReady;
        _uiReady = false;
        try { DashSetAutoStart.IsChecked = StartupManager.IsEnabled(); } catch { }
        DashSetStartMin.IsChecked = _config!.Config.StartMinimized;
        DashSetAutoKb.IsChecked = _config.Config.AutoOpenKeyboard;
        DashSetRadialHold.IsChecked = _config.Config.QuickMenuHoldToShow;
        DashSetMouse.Value = _config.Profile.MouseMaxSpeedPxPerSec;
        DashSetScroll.Value = _config.Profile.ScrollNotchesPerSec;
        _uiReady = wasReady;
    }

    private void DashAutoStart_Click(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;
        try { StartupManager.SetEnabled(DashSetAutoStart.IsChecked == true); }
        catch (Exception ex) { Log("Auto-start: " + ex.Message); }
        AutoStartCheck.IsChecked = DashSetAutoStart.IsChecked;
        Log(DashSetAutoStart.IsChecked == true ? "Auto-start enabled." : "Auto-start disabled.");
    }

    private void DashStartMin_Click(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;
        _config!.Config.StartMinimized = DashSetStartMin.IsChecked == true;
        _config.Save();
        StartMinimizedCheck.IsChecked = DashSetStartMin.IsChecked;
    }

    private void DashAutoKb_Click(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;
        _config!.Config.AutoOpenKeyboard = DashSetAutoKb.IsChecked == true;
        _config.Save();
        AutoOpenKeyboardCheck.IsChecked = DashSetAutoKb.IsChecked;
    }

    private void DashRadialHold_Click(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;
        _config!.Config.QuickMenuHoldToShow = DashSetRadialHold.IsChecked == true;
        _config.Save();
        QuickMenuHoldCheck.IsChecked = DashSetRadialHold.IsChecked;
    }

    private void DashMouse_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_uiReady) return;
        _config!.Profile.MouseMaxSpeedPxPerSec = e.NewValue;
        if (MouseSpeedSlider != null) MouseSpeedSlider.Value = e.NewValue;
    }

    private void DashScroll_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_uiReady) return;
        _config!.Profile.ScrollNotchesPerSec = e.NewValue;
        if (ScrollSpeedSlider != null) ScrollSpeedSlider.Value = e.NewValue;
    }

    private void DesktopFirstAdd_Click(object sender, RoutedEventArgs e)
    {
        string name = DesktopFirstBox.Text.Trim();
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        if (name.Length == 0) return;

        if (!_config!.Config.DesktopFirstProcesses.Any(
                p => string.Equals(p, name, StringComparison.OrdinalIgnoreCase)))
        {
            _config.Config.DesktopFirstProcesses.Add(name);
            _config.Save();
        }
        DesktopFirstBox.Clear();
        RefreshRules();
    }

    private void DesktopFirstRemove_Click(object sender, RoutedEventArgs e)
    {
        if (DesktopFirstList.SelectedItem is not string name) return;
        _config!.Config.DesktopFirstProcesses.RemoveAll(
            p => string.Equals(p, name, StringComparison.OrdinalIgnoreCase));
        _config.Save();
        RefreshRules();
    }

    private void Remap_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady || _remapBoxes == null) return;

        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach ((string key, ComboBox box) in _remapBoxes)
        {
            if ((box.SelectedItem as ComboBoxItem)?.Tag is string target &&
                !string.Equals(target, key, StringComparison.OrdinalIgnoreCase))
            {
                map[key] = target;
            }
        }

        _config!.Profile.ButtonRemap = map;
        _config.Save();
        _controller?.SetRemap(map);
    }

    private void RemapReset_Click(object sender, RoutedEventArgs e)
    {
        if (_remapBoxes == null) return;

        var empty = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        _config!.Profile.ButtonRemap = empty;
        _config.Save();
        _controller?.SetRemap(empty);

        bool wasReady = _uiReady;
        _uiReady = false;
        PopulateRemapCombos();
        _uiReady = wasReady;
    }

    #endregion

    #region Tuş etiketleri (kola göre sembol)

    // PlayStation yüz tuşu renkleri (kendi renkleriyle)
    private static readonly Brush PsCrossBrush = new SolidColorBrush(Color.FromRgb(0x6A, 0x82, 0xD8));
    private static readonly Brush PsCircleBrush = new SolidColorBrush(Color.FromRgb(0xD1, 0x4A, 0x5F));
    private static readonly Brush PsSquareBrush = new SolidColorBrush(Color.FromRgb(0xC4, 0x52, 0xA0));
    private static readonly Brush PsTriangleBrush = new SolidColorBrush(Color.FromRgb(0x2F, 0xA9, 0x8A));

    /// <summary>Sembol tercihi: config "Xbox"/"PlayStation" zorlar, "Auto" bağlı kola bakar.</summary>
    private bool UsePlayStationSymbols()
    {
        string mode = _config?.Config.ButtonSymbols ?? "Auto";
        if (string.Equals(mode, "PlayStation", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(mode, "Xbox", StringComparison.OrdinalIgnoreCase)) return false;
        return _psConnected;
    }

    /// <summary>
    /// Button Mapping satır etiketlerini sembol tercihine göre ayarlar:
    /// PlayStation → ✕ ○ □ △ (kendi renkleriyle) + L1/R1, Xbox → A/B/X/Y + LB/RB.
    /// </summary>
    private void UpdateRemapLabels()
    {
        if (RemapLabelA == null) return;
        bool isPlayStation = UsePlayStationSymbols();

        Brush def = (Brush)FindResource("TextBrush");
        SetRemapLabel(RemapLabelA, isPlayStation ? "✕" : "A", isPlayStation ? PsCrossBrush : def);
        SetRemapLabel(RemapLabelB, isPlayStation ? "○" : "B", isPlayStation ? PsCircleBrush : def);
        SetRemapLabel(RemapLabelX, isPlayStation ? "□" : "X", isPlayStation ? PsSquareBrush : def);
        SetRemapLabel(RemapLabelY, isPlayStation ? "△" : "Y", isPlayStation ? PsTriangleBrush : def);
        SetRemapLabel(RemapLabelLB, isPlayStation ? "L1" : "LB", def);
        SetRemapLabel(RemapLabelRB, isPlayStation ? "R1" : "RB", def);
    }

    private static void SetRemapLabel(TextBlock tb, string text, Brush color)
    {
        tb.Text = text;
        tb.Foreground = color;
    }

    #endregion

    #region Kullanım kılavuzu

    private string GS(string en, string tr) => L.Lang == "tr" ? tr : en;

    /// <summary>Kullanım Kılavuzu sekmesini bağlı kola göre butonlarla doldurur.</summary>
    private void BuildControlsGuide()
    {
        if (GuidePanel == null) return;
        GuidePanel.Children.Clear();
        bool ps = UsePlayStationSymbols();

        GuideTitle(GS("How to use PadShell", "PadShell nasıl kullanılır"));
        GuideNote(GS(
            "Every button and its job is listed below. Symbols follow your connected controller.",
            "Aşağıda her butonun görevi var. Semboller bağlı kolunuza göre gösterilir."));

        GuideSection(GS("Navigation (desktop)", "Gezinme (masaüstü)"));
        GuideRow(ps, new[] { "DPad" }, GS("Move between clickable items", "Tıklanabilir öğeler arasında gez"));
        GuideRow(ps, new[] { "A" }, GS("Select / click the highlighted item", "Seçili öğeyi seç / tıkla"));
        GuideRow(ps, new[] { "B" }, GS("Back (Escape)", "Geri (Escape)"));
        GuideRow(ps, new[] { "Y" }, GS("Rescan the current window", "Pencereyi yeniden tara"));

        GuideSection(GS("Mouse", "Fare"));
        GuideRow(ps, new[] { "LS" }, GS("Move the cursor", "İmleci hareket ettir"));
        GuideRow(ps, new[] { "LT" }, GS("Hold: precise (slow) cursor", "Basılı tut: hassas (yavaş) imleç"));
        GuideRow(ps, new[] { "RT" }, GS("Hold: fast cursor", "Basılı tut: hızlı imleç"));
        GuideRow(ps, new[] { "RS" }, GS("Scroll up/down and sideways", "Yukarı/aşağı ve yana kaydır"));
        GuideRow(ps, new[] { "L3" }, GS("Double click", "Çift tık"));

        GuideSection(GS("Windows", "Pencereler"));
        GuideRow(ps, new[] { "LB", "RB" }, GS("Hold LB, tap RB: Alt-Tab between windows", "LB basılı tut, RB'ye bas: pencereler arası Alt-Tab"));
        GuideRow(ps, new[] { "RB" }, GS("Alone: jump to last window", "Tek başına: son pencereye geç"));

        GuideSection(GS("Virtual keyboard", "Sanal klavye"));
        GuideRow(ps, ToggleTokens(), GS("Open / close the keyboard", "Klavyeyi aç / kapat"));
        GuideRow(ps, new[] { "A" }, GS("Type the selected key", "Seçili tuşu yaz"));
        GuideRow(ps, new[] { "B" }, GS("Backspace", "Sil (backspace)"));
        GuideRow(ps, new[] { "X" }, GS("Space", "Boşluk"));
        GuideRow(ps, new[] { "Start" }, GS("Enter", "Enter"));
        GuideRow(ps, new[] { "LT" }, GS("Uppercase (shift)", "Büyük harf"));
        GuideRow(ps, new[] { "RT" }, GS("Symbols / numbers page", "Sembol / sayı sayfası"));

        GuideSection(GS("Media & system (hold Select)", "Medya ve sistem (Select basılı)"));
        GuideRow(ps, new[] { "Select", "LT" }, GS("Volume down (hold to repeat)", "Sesi azalt (basılı tut)"));
        GuideRow(ps, new[] { "Select", "RT" }, GS("Volume up (hold to repeat)", "Sesi artır (basılı tut)"));
        GuideRow(ps, new[] { "Select", "LB" }, GS("Previous track", "Önceki parça"));
        GuideRow(ps, new[] { "Select", "RB" }, GS("Next track", "Sonraki parça"));
        GuideRow(ps, new[] { "Select", "A" }, GS("Play / pause", "Oynat / duraklat"));
        GuideRow(ps, new[] { "Select", "B" }, GS("Mute", "Sessize al"));
        GuideRow(ps, new[] { "Select", "X" }, GS("Show desktop", "Masaüstünü göster"));
        GuideRow(ps, new[] { "Select", "Y" }, GS("Task view", "Görev görünümü"));

        GuideSection(GS("Quick menu (radial)", "Hızlı menü (radyal)"));
        GuideRow(ps, new[] { "Start" }, GS("Hold: open radial menu (release to pick, or B to cancel)", "Basılı tut: radyal menü (bırakınca seç, B iptal)"));
        GuideRow(ps, new[] { "PS" }, GS("Hold: radial menu — works inside games too", "Basılı tut: radyal menü — oyun içinde de çalışır"));
        GuideNote(GS("Menu has: Switch window, Task view, Desktop, PadShell, Sleep, Restart, Shut down.",
                     "Menüde: Pencere değiştir, Görev görünümü, Masaüstü, PadShell, Uyku, Yeniden başlat, Kapat."));

        GuideSection(GS("Mode switch", "Mod değiştirme"));
        GuideRow(ps, new[] { "Select", "Start" }, GS("Hold 1s: toggle Desktop / Game mode", "1 sn basılı tut: Desktop / Game modu"));
    }

    private string[] ToggleTokens() =>
        _config?.Config.KeyboardToggleCombo == "R3" ? new[] { "R3" } : new[] { "PS", "R3" };

    private void GuideTitle(string text) =>
        GuidePanel.Children.Add(new TextBlock
        {
            Text = text, FontSize = 18, FontWeight = FontWeights.Bold,
            Foreground = (Brush)FindResource("TextBrush")
        });

    private void GuideNote(string text) =>
        GuidePanel.Children.Add(new TextBlock
        {
            Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 4),
            Foreground = (Brush)FindResource("SubtleTextBrush")
        });

    private void GuideSection(string title) =>
        GuidePanel.Children.Add(new TextBlock
        {
            Text = title, FontSize = 15, FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 16, 0, 6),
            Foreground = (Brush)FindResource("AccentBrush")
        });

    private void GuideRow(bool ps, string[] tokens, string desc)
    {
        var grid = new Grid { Margin = new Thickness(0, 3, 0, 3) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(160) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var badges = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        for (int k = 0; k < tokens.Length; k++)
        {
            if (k > 0)
                badges.Children.Add(new TextBlock
                {
                    Text = "+", VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(4, 0, 4, 0),
                    Foreground = (Brush)FindResource("SubtleTextBrush")
                });
            badges.Children.Add(TokenBadge(tokens[k], ps));
        }
        Grid.SetColumn(badges, 0);
        grid.Children.Add(badges);

        var text = new TextBlock
        {
            Text = desc, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)FindResource("TextBrush")
        };
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        GuidePanel.Children.Add(grid);
    }

    /// <summary>Bir kontrolcü tuşunu rozet olarak çizer (yüz tuşları kola göre renkli sembol).</summary>
    private UIElement TokenBadge(string token, bool ps)
    {
        (string text, Brush? faceColor) = token switch
        {
            "A" => (ps ? "✕" : "A", ps ? PsCrossBrush : null),
            "B" => (ps ? "○" : "B", ps ? PsCircleBrush : null),
            "X" => (ps ? "□" : "X", ps ? PsSquareBrush : null),
            "Y" => (ps ? "△" : "Y", ps ? PsTriangleBrush : null),
            "LB" => (ps ? "L1" : "LB", (Brush?)null),
            "RB" => (ps ? "R1" : "RB", null),
            "LT" => (ps ? "L2" : "LT", null),
            "RT" => (ps ? "R2" : "RT", null),
            "L3" => ("L3", null),
            "R3" => ("R3", null),
            "LS" => (GS("Left stick", "Sol analog"), null),
            "RS" => (GS("Right stick", "Sağ analog"), null),
            "DPad" => ("D-pad", null),
            "Select" => (ps ? "Create" : "View", null),
            "Start" => (ps ? "Options" : "Menu", null),
            "Share" => (ps ? "Create" : "Share", null),
            "PS" => ("PS", null),
            _ => (token, null)
        };

        var label = new TextBlock
        {
            Text = text,
            FontFamily = new FontFamily("Segoe UI Symbol"),
            FontWeight = FontWeights.Bold,
            FontSize = 12,
            Foreground = faceColor ?? (Brush)FindResource("TextBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center
        };

        Brush bg;
        Brush border;
        if (faceColor is SolidColorBrush scb)
        {
            bg = new SolidColorBrush(Color.FromArgb(0x24, scb.Color.R, scb.Color.G, scb.Color.B));
            border = faceColor;
        }
        else
        {
            bg = (Brush)FindResource("ControlBgBrush");
            border = (Brush)FindResource("ControlBorderBrush");
        }

        return new Border
        {
            Background = bg,
            BorderBrush = border,
            BorderThickness = new Thickness(1.4),
            CornerRadius = new CornerRadius(6),
            MinWidth = 26,
            Height = 24,
            Padding = new Thickness(7, 0, 7, 0),
            Child = label
        };
    }

    #endregion

    protected override void OnClosing(CancelEventArgs e)
    {
        // Pencereyi kapatmak uygulamayı öldürmez — tepsiye çekilir.
        // Gerçek çıkış: tepsi menüsü → Exit.
        if (!_reallyExit)
        {
            e.Cancel = true;
            Hide();
            if (!_trayNoticeShown)
            {
                _trayNoticeShown = true;
                _tray?.ShowBalloon("PadShell", L.T("Balloon_Bg"));
            }
            return;
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_hwndSource != null)
            UnregisterHotKey(_hwndSource.Handle, HOTKEY_ID);

        _wheelRun = false;
        _wheelThread?.Join(200);
        _vpad?.Dispose();

        _controller?.Dispose();
        _psReader?.Dispose();
        _modeManager?.Dispose();
        _navEngine?.Dispose();
        _physicalInput?.Dispose();
        _tray?.Dispose();
        _overlay?.Close();
        _quickMenu?.Close();
        base.OnClosed(e);
    }

    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
