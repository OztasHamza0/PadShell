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
public sealed record RuleItem(string Process, string Mode);

/// <summary>Oyunlar listesindeki bir satır (config'teki GameEntry + çıkarılan ikon).</summary>
public sealed record GameView(string Name, string ProcessName, string ExePath, ImageSource? Icon);

public partial class MainWindow : Window
{
    private const int WM_HOTKEY = 0x0312;
    private const int HOTKEY_ID = 1;
    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_NOREPEAT = 0x4000;
    private const uint VK_G = 0x47;

    private static readonly Brush DesktopBrush = new SolidColorBrush(Color.FromRgb(0x2E, 0x7D, 0x32)); // yeşil
    private static readonly Brush GameBrush = new SolidColorBrush(Color.FromRgb(0xB7, 0x1C, 0x1C));    // kırmızı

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
        });
        _psReader.Start();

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

        // İlk çalıştırma Steam uyarısı (çift input önlemi) — bir kez gösterilir
        if (_config.Config.ShowSteamWarningOnStartup &&
            Process.GetProcessesByName("steam").Length > 0)
        {
            _tray.ShowBalloon(L.T("Balloon_SteamT"), L.T("Balloon_Steam"));
            _config.Config.ShowSteamWarningOnStartup = false;
            _config.Save();
        }

        Log("PadShell ready — all modules active.");

        // Tepside gizli başlama tercihi (otomatik başlatmayla birlikte kullanışlı)
        if (_config.Config.StartMinimized) Hide();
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
        ModeBorder.Background = game ? GameBrush : DesktopBrush;
        ProcessText.Text = e.ProcessName.Length > 0
            ? $"{L.T("Active_Prefix")}{e.ProcessName}.exe"
            : L.T("No_Window");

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
        LogBox.AppendText($"{DateTime.Now:HH:mm:ss}  {message}\r\n");
        LogBox.ScrollToEnd();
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
    }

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

        RulesList.ItemsSource = _rules;
        DesktopFirstList.ItemsSource = _desktopFirst;
        GamesList.ItemsSource = _games;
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

        _uiReady = true;
    }

    /// <summary>Tüm arayüz metinlerini aktif dile göre ayarlar.</summary>
    private void ApplyLanguage()
    {
        bool wasReady = _uiReady;
        _uiReady = false;

        Title = "PadShell";
        NavItemStatus.Content = L.T("Nav_Status");
        NavItemGames.Content = L.T("Nav_Games");
        NavItemControls.Content = L.T("Nav_Controls");
        NavItemSettings.Content = L.T("Nav_Settings");
        NavItemRules.Content = L.T("Nav_Rules");
        NavItemRemap.Content = L.T("Nav_Remap");

        GamesTitleText.Text = L.T("Games_Title");
        GamesHintText.Text = L.T("Games_Hint");
        GamesColName.Header = L.T("Games_Col");
        GamesColExe.Header = L.T("Col_App");
        GameLaunchBtn.Content = L.T("Btn_Launch");
        GameRemoveBtn.Content = L.T("Btn_RemoveSel");

        StatusHintText.Text = L.T("Status_Hint");
        UpdateControllerLabel();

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

        RulesTitleText.Text = L.T("Rules_Title");
        RulesHintText.Text = L.T("Rules_Hint");
        RulesColApp.Header = L.T("Col_App");
        RulesColMode.Header = L.T("Col_Mode");
        RuleAddBtn.Content = L.T("Btn_Add");
        RuleRemoveBtn.Content = L.T("Btn_RemoveSel");
        BrowseExeBtn.Content = L.T("Btn_Browse");
        ScanGamesBtn.Content = L.T("Btn_ScanGames");
        ScanFolderBtn.Content = L.T("Btn_ScanFolder");
        DesktopTitleText.Text = L.T("DeskList_Title");
        DesktopHintText.Text = L.T("DeskList_Hint");
        DesktopAddBtn.Content = L.T("Btn_Add");
        DesktopRemoveBtn.Content = L.T("Btn_RemoveSel");

        RemapTitleText.Text = L.T("Remap_Title");
        RemapHintText.Text = L.T("Remap_Hint");
        RemapResetBtn.Content = L.T("Btn_ResetDefault");
        PopulateRemapCombos(); // seçenek etiketleri dile göre yenilenir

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
        PanelRules.Visibility = i == 4 ? Visibility.Visible : Visibility.Collapsed;
        PanelRemap.Visibility = i == 5 ? Visibility.Visible : Visibility.Collapsed;

        if (i == 1) RefreshGames();         // kütüphane güncel
        if (i == 2) BuildControlsGuide();   // kola göre semboller güncel
        if (i == 4) RefreshRules();         // Select+Start ile eklenen kurallar da görünsün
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

    private void RuleAdd_Click(object sender, RoutedEventArgs e)
    {
        string name = RuleProcessBox.Text.Trim();
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        if (name.Length == 0) return;

        string mode = ((ComboBoxItem)RuleModeBox.SelectedItem).Content.ToString()!;
        _config!.Config.ProcessModeOverrides[name] = mode;
        _config.Save();
        RuleProcessBox.Clear();
        RefreshRules();
    }

    private void RuleRemove_Click(object sender, RoutedEventArgs e)
    {
        if (RulesList.SelectedItem is not RuleItem item) return;
        _config!.Config.ProcessModeOverrides.Remove(item.Process);
        _config.Save();
        RefreshRules();
    }

    private void RefreshGames()
    {
        _games.Clear();
        foreach (GameEntry g in _config!.Config.GameLibrary.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase))
            _games.Add(new GameView(g.Name, g.ProcessName, g.ExePath, TryGetIcon(g.ExePath)));
        if (GamesCountText != null)
            GamesCountText.Text = string.Format(L.T("Games_Count"), _games.Count);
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
        if (GamesList.SelectedItem is not GameView g) return;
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

    /// <summary>Taranan oyunları hem Game kuralına hem de başlatılabilir kütüphaneye ekler.</summary>
    private int RegisterGames(List<GameInfo> found)
    {
        int added = 0;
        foreach (GameInfo g in found)
        {
            if (!_config!.Config.ProcessModeOverrides.ContainsKey(g.ProcessName))
            {
                _config.Config.ProcessModeOverrides[g.ProcessName] = "Game";
                added++;
            }
            if (!_config!.Config.GameLibrary.Any(
                    x => string.Equals(x.ProcessName, g.ProcessName, StringComparison.OrdinalIgnoreCase)))
            {
                _config.Config.GameLibrary.Add(new GameEntry
                {
                    Name = g.Name, ProcessName = g.ProcessName, ExePath = g.ExePath
                });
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

    /// <summary>Steam/Epic kütüphanelerini tarayıp bulunan oyunları Game kuralına ekler.</summary>
    private async void ScanGames_Click(object sender, RoutedEventArgs e)
    {
        ScanGamesBtn.IsEnabled = false;
        ScanStatusText.Text = L.T("Scan_Running");

        List<GameInfo> found = await Task.Run(GameScanner.Scan);

        int added = RegisterGames(found);
        RefreshRules();
        RefreshGames();

        ScanStatusText.Text = string.Format(L.T("Scan_Done"), found.Count, added);
        ScanGamesBtn.IsEnabled = true;
        Log($"Game scan: {found.Count} found, {added} newly added.");
    }

    /// <summary>Bir klasör seç → her alt klasörün ana exe'sini oyun olarak ekle (crackli oyunlar için).</summary>
    private async void ScanFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new System.Windows.Forms.FolderBrowserDialog { Description = L.T("Btn_ScanFolder") };
        if (dlg.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
        string folder = dlg.SelectedPath;

        ScanFolderBtn.IsEnabled = false;
        ScanStatusText.Text = L.T("Scan_Running");

        List<GameInfo> found = await Task.Run(() => GameScanner.ScanFolder(folder));

        int added = RegisterGames(found);
        RefreshRules();
        RefreshGames();

        ScanStatusText.Text = string.Format(L.T("Scan_Done"), found.Count, added);
        ScanFolderBtn.IsEnabled = true;
        Log($"Folder scan ({folder}): {found.Count} found, {added} newly added.");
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
