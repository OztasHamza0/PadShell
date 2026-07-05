using System.Diagnostics;
using System.Runtime.InteropServices;
using Vortice.XInput;

namespace PadShell.Services;

/// <summary>
/// Bir polling turundaki normalize edilmiş analog değerler:
/// stick'ler -1..1, tetikler (LT/RT) 0..1, artı geçen süre.
/// </summary>
public readonly record struct StickTick(
    double LeftX, double LeftY, double RightX, double RightY,
    double LeftTrigger, double RightTrigger, double DeltaSeconds);

/// <summary>
/// XInput kontrolcüsünü arka plan thread'inde okur.
///  - Desktop Mode: ~125 Hz aktif polling; buton ve stick event'leri yayınlanır.
///  - Game Mode: 10 Hz PASİF polling; hiçbir event yayınlanmaz, SADECE
///    Select(Back)+Start çıkış kombosu kontrol edilir. XInput broadcast API
///    olduğu için bu pasif okuma oyunu hiçbir şekilde etkilemez.
/// Tüm event'ler polling thread'inde fırlatılır — UI'a dokunan aboneler
/// Dispatcher ile marshal etmelidir.
/// </summary>
public sealed class ControllerInputService : IDisposable
{
    private const int DesktopPollMs = 8;        // ~125 Hz
    private const int GamePollMs = 100;         // 10 Hz — sadece kombo takibi
    private const int DisconnectedPollMs = 500; // kontrolcü yokken boşuna yüklenme
    private const int ComboHoldMs = 1000;       // Select+Start basılı tutma süresi

    // Resmi XINPUT_GAMEPAD_*_THUMB_DEADZONE değerleri
    private const short LeftDeadZone = 7849;
    private const short RightDeadZone = 8689;

    public event Action<GamepadButtons>? ButtonDown;
    public event Action<GamepadButtons>? ButtonUp;
    public event Action<StickTick>? Tick;
    public event Action? ModeToggleRequested;
    public event Action<bool>? ConnectionChanged;

    /// <summary>
    /// Game Mode'da PlayStation kolunda PS + Share basılınca yayınlanır — oyundan
    /// masaüstüne geçmek için (MainWindow bunu Alt-Tab'a çevirir). PS/Share butonları
    /// XInput'ta olmadığından bu sadece doğrudan HID okunan PS kollarında çalışır.
    /// </summary>
    /// <summary>
    /// Radyal hızlı menü açma isteği: PS/Guide butonu basılı tut (PlayStation kolu —
    /// Game Mode dahil her yerde çalışır).
    /// </summary>
    public event Action? QuickMenuRequested;

    /// <summary>PS/Guide butonu bırakıldı (bas-bırak modunda seçili işlemi çalıştırmak için).</summary>
    public event Action? QuickMenuReleased;

    // Kenar (basıldı/bırakıldı) algılaması yapılan butonlar
    private static readonly GamepadButtons[] ObservedButtons =
    {
        GamepadButtons.A, GamepadButtons.B, GamepadButtons.X, GamepadButtons.Y,
        GamepadButtons.DPadUp, GamepadButtons.DPadDown, GamepadButtons.DPadLeft, GamepadButtons.DPadRight,
        GamepadButtons.LeftShoulder, GamepadButtons.RightShoulder,
        GamepadButtons.Start, GamepadButtons.Back,
        GamepadButtons.LeftThumb, GamepadButtons.RightThumb
    };

    private readonly Thread _thread;
    private volatile bool _running = true;
    private volatile PadMode _mode = PadMode.Desktop;
    private volatile bool _enabled = true;

    /// <summary>
    /// Tepsi menüsündeki ana anahtar. Kapalıyken servis Game Mode'daymış gibi
    /// davranır: hiçbir event, hiçbir enjeksiyon, kombo dahil (tepsiden açılır).
    /// </summary>
    public bool Enabled
    {
        get => _enabled;
        set => _enabled = value;
    }

    private GamepadButtons _prevButtons;
    private bool _connected;
    private long _comboStartMs = -1;
    private bool _comboFired;
    private long _lastInputTick;

    // D-pad basılı tutunca otomatik tekrar (konsol menü hissi)
    private const int DpadRepeatDelayMs = 400;    // ilk tekrar için bekleme
    private const int DpadRepeatIntervalMs = 110; // sonraki tekrarlar arası
    private const GamepadButtons DpadMask =
        GamepadButtons.DPadUp | GamepadButtons.DPadDown |
        GamepadButtons.DPadLeft | GamepadButtons.DPadRight;
    private static readonly GamepadButtons[] DpadButtons =
    {
        GamepadButtons.DPadUp, GamepadButtons.DPadDown,
        GamepadButtons.DPadLeft, GamepadButtons.DPadRight
    };
    private GamepadButtons _heldDpad;
    private long _dpadSinceMs;
    private long _dpadLastRepeatMs;
    private long _guideHoldMs = -1; // PS/Guide basılı tutma başlangıcı (radyal menü)
    private bool _guideFired;       // Guide-hold tekrar tetiklenmesin
    private const int QuickMenuHoldMs = 450;

    private volatile bool _menuMode; // radyal menü açık → Game Mode olsa bile aktif dinle

    private const int RecentActivityWindowMs = 3000;

    /// <summary>
    /// Kontrolcü son birkaç saniye içinde kullanıldı mı? Sanal klavyenin
    /// "sadece kontrolcüyle etkileşimde otomatik açıl" kararı için —
    /// fiziksel fareyle çalışan kullanıcıya klavye dayatılmaz.
    /// </summary>
    public bool RecentlyActive =>
        Environment.TickCount64 - Interlocked.Read(ref _lastInputTick) < RecentActivityWindowMs;

    // PlayStation kolu okuyucu (opsiyonel): XInput'ta görünmeyen DS4/DualSense
    // kollarını doğrudan HID'den okur, aynı hatta birleştirilir.
    private PlayStationReader? _psReader;

    public ControllerInputService(PlayStationReader? psReader = null)
    {
        _psReader = psReader;
        _thread = new Thread(PollLoop) { IsBackground = true, Name = "PadShell.XInputPoll" };
    }

    public void Start() => _thread.Start();

    /// <summary>ModeManager.ModeChanged'e bağlanır; thread-safe.</summary>
    public void SetMode(PadMode mode) => _mode = mode;

    /// <summary>
    /// Radyal menü açıkken çağrılır: Game Mode olsa bile servis aktif dinler
    /// (analog yön + tuş event'leri akar), böylece menü oyun içinde de kullanılır.
    /// </summary>
    public void SetMenuMode(bool on) => _menuMode = on;

    // --- Tuş yeniden atama (fiziksel → davranış) ---

    private static readonly Dictionary<string, GamepadButtons> RemapNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["A"] = GamepadButtons.A,
        ["B"] = GamepadButtons.B,
        ["X"] = GamepadButtons.X,
        ["Y"] = GamepadButtons.Y,
        ["LB"] = GamepadButtons.LeftShoulder,
        ["RB"] = GamepadButtons.RightShoulder
    };

    private readonly record struct RemapPair(GamepadButtons From, GamepadButtons To);
    private volatile RemapPair[] _remap = Array.Empty<RemapPair>();

    /// <summary>
    /// Config'teki tuş atamalarını uygular ("A":"B" = fiziksel A, B gibi davranır).
    /// Bilinmeyen adlar ve kendine atamalar yok sayılır; thread-safe.
    /// Select+Start kombosu ham (remap'siz) tuşlardan okunur, değişmez.
    /// </summary>
    public void SetRemap(IReadOnlyDictionary<string, string> map)
    {
        var pairs = new List<RemapPair>();
        foreach (KeyValuePair<string, string> kv in map)
        {
            if (RemapNames.TryGetValue(kv.Key, out GamepadButtons from) &&
                RemapNames.TryGetValue(kv.Value, out GamepadButtons to) &&
                from != to)
            {
                pairs.Add(new RemapPair(from, to));
            }
        }
        _remap = pairs.ToArray();
    }

    private GamepadButtons ApplyRemap(GamepadButtons buttons)
    {
        RemapPair[] remap = _remap;
        if (remap.Length == 0) return buttons;

        GamepadButtons result = buttons;
        foreach (RemapPair p in remap) result &= ~p.From;                       // kaynak bitleri temizle
        foreach (RemapPair p in remap) if ((buttons & p.From) != 0) result |= p.To; // hedef bitleri bas
        return result;
    }

    // --- Çoklu kontrolcü (4 slota kadar, hepsi birleştirilir) ---

    private readonly record struct PadSnapshot(
        GamepadButtons Buttons, short LX, short LY, short RX, short RY, byte LT, byte RT);

    private int _connectedMask;   // bit i = XInput slot i bağlı
    private int _probeCountdown;  // bağlı olmayan slotları arada bir yoklama sayacı

    /// <summary>
    /// Bağlı tüm kontrolcüleri okur ve tek state'te birleştirir: butonlar OR'lanır,
    /// eksenlerde en büyük sapma kazanır. Boş slotları sorgulamak pahalı olduğu
    /// için yeni kol araması ~2 saniyede bir yapılır.
    /// </summary>
    private bool TryReadPads(out PadSnapshot snapshot)
    {
        GamepadButtons buttons = GamepadButtons.None;
        short lx = 0, ly = 0, rx = 0, ry = 0;
        byte lt = 0, rt = 0;
        bool any = false;

        bool probeAll = _connectedMask == 0 || --_probeCountdown <= 0;
        if (probeAll) _probeCountdown = 250;

        for (int i = 0; i < 4; i++)
        {
            bool known = (_connectedMask & (1 << i)) != 0;
            if (!known && !probeAll) continue;

            if (XInput.GetState((uint)i, out State s))
            {
                _connectedMask |= 1 << i;
                any = true;

                buttons |= s.Gamepad.Buttons;
                if (Math.Abs((int)s.Gamepad.LeftThumbX) > Math.Abs((int)lx)) lx = s.Gamepad.LeftThumbX;
                if (Math.Abs((int)s.Gamepad.LeftThumbY) > Math.Abs((int)ly)) ly = s.Gamepad.LeftThumbY;
                if (Math.Abs((int)s.Gamepad.RightThumbX) > Math.Abs((int)rx)) rx = s.Gamepad.RightThumbX;
                if (Math.Abs((int)s.Gamepad.RightThumbY) > Math.Abs((int)ry)) ry = s.Gamepad.RightThumbY;
                if (s.Gamepad.LeftTrigger > lt) lt = s.Gamepad.LeftTrigger;
                if (s.Gamepad.RightTrigger > rt) rt = s.Gamepad.RightTrigger;
            }
            else
            {
                _connectedMask &= ~(1 << i);
            }
        }

        // PlayStation kolu (varsa) aynı hatta birleştirilir: butonlar OR'lanır,
        // eksenlerde en büyük sapma kazanır. Böylece üst katman kaynağı umursamaz.
        if (_psReader?.GetReading() is { Connected: true } ps)
        {
            any = true;
            buttons |= ps.Buttons;
            if (Math.Abs((int)ps.LX) > Math.Abs((int)lx)) lx = ps.LX;
            if (Math.Abs((int)ps.LY) > Math.Abs((int)ly)) ly = ps.LY;
            if (Math.Abs((int)ps.RX) > Math.Abs((int)rx)) rx = ps.RX;
            if (Math.Abs((int)ps.RY) > Math.Abs((int)ry)) ry = ps.RY;
            if (ps.LT > lt) lt = ps.LT;
            if (ps.RT > rt) rt = ps.RT;
        }

        snapshot = new PadSnapshot(buttons, lx, ly, rx, ry, lt, rt);
        return any;
    }

    private void PollLoop()
    {
        var sw = Stopwatch.StartNew();
        double lastTickSec = sw.Elapsed.TotalSeconds;
        var lastMode = PadMode.Desktop;

        // Thread.Sleep(8)'in gerçekten ~8 ms olması için sistem zamanlayıcı
        // çözünürlüğünü 1 ms'ye çek (yalnızca Desktop Mode'da tutulur)
        timeBeginPeriod(1);
        bool fineTimer = true;

        while (_running)
        {
            // Menü açıkken Desktop gibi aktif dinle (oyun içinde radyal menü çalışsın)
            PadMode mode = _menuMode ? PadMode.Desktop
                : _enabled ? _mode : PadMode.Game; // devre dışı = Game gibi pasif

            // Mod geçişi: Desktop'tan çıkarken basılı görünen tuşları bırak
            // (A ile sürükleme yarıda kaldıysa sol tık basılı kalmasın) ve
            // hassas zamanlayıcıyı serbest bırak
            if (mode != lastMode)
            {
                if (mode == PadMode.Game)
                {
                    ReleaseHeldButtons();
                    if (fineTimer) { timeEndPeriod(1); fineTimer = false; }
                }
                else if (!fineTimer)
                {
                    timeBeginPeriod(1);
                    fineTimer = true;
                }
                lastMode = mode;
            }

            bool ok = TryReadPads(out PadSnapshot pad);
            if (ok != _connected)
            {
                _connected = ok;
                if (!ok) ReleaseHeldButtons();
                ConnectionChanged?.Invoke(ok);
            }

            if (!ok)
            {
                lastTickSec = sw.Elapsed.TotalSeconds;
                Thread.Sleep(DisconnectedPollMs);
                continue;
            }

            GamepadButtons buttons = pad.Buttons;

            // Kombo HER İKİ modda da kontrol edilir — Game Mode'dan tek çıkış yolu bu
            // (servis tepsiden devre dışı bırakıldıysa kombo da devre dışıdır)
            if (_enabled) HandleCombo(buttons, sw.ElapsedMilliseconds);

            // PS/Guide basılı tutma → radyal menü. Her modda (Desktop + Game) çalışır;
            // Game Mode'da oyunun kullanamadığı sistem tuşu olduğu için çakışmaz.
            // Guide yalnızca PlayStation kolunda (HID) okunur.
            bool guideHeld = _psReader?.GetReading().Guide ?? false;
            if (_enabled && guideHeld)
            {
                long g = sw.ElapsedMilliseconds;
                if (_guideHoldMs < 0) _guideHoldMs = g;
                else if (!_guideFired && g - _guideHoldMs >= QuickMenuHoldMs)
                {
                    _guideFired = true;
                    QuickMenuRequested?.Invoke();
                }
            }
            else
            {
                if (_guideFired) QuickMenuReleased?.Invoke(); // PS bırakıldı → bas-bırak seç
                _guideHoldMs = -1;
                _guideFired = false;
            }

            if (mode == PadMode.Desktop)
            {
                // Kullanıcının tuş atamaları burada uygulanır — sonraki tüm
                // servisler (fare, navigasyon, klavye) atanmış tuşları görür
                GamepadButtons mapped = ApplyRemap(buttons);
                GamepadButtons pressed = mapped & ~_prevButtons;
                GamepadButtons released = _prevButtons & ~mapped;
                _prevButtons = mapped;

                // Aktivite takibi: tuş, tetik ya da ölü bölge dışında stick hareketi
                if (buttons != GamepadButtons.None ||
                    Math.Abs((int)pad.LX) > LeftDeadZone ||
                    Math.Abs((int)pad.LY) > LeftDeadZone ||
                    Math.Abs((int)pad.RX) > RightDeadZone ||
                    Math.Abs((int)pad.RY) > RightDeadZone ||
                    pad.LT > 30 || pad.RT > 30)
                {
                    Interlocked.Exchange(ref _lastInputTick, Environment.TickCount64);
                }

                foreach (GamepadButtons b in ObservedButtons)
                {
                    if ((pressed & b) != 0) ButtonDown?.Invoke(b);
                    if ((released & b) != 0) ButtonUp?.Invoke(b);
                }

                long nowMs = sw.ElapsedMilliseconds;

                // D-pad basılı tutuluyorsa belirli aralıkla tekrar basış üret
                GamepadButtons dpad = mapped & DpadMask;
                if (dpad != _heldDpad)
                {
                    _heldDpad = dpad;
                    _dpadSinceMs = nowMs;
                    _dpadLastRepeatMs = 0;
                }
                else if (dpad != GamepadButtons.None &&
                         nowMs - _dpadSinceMs >= DpadRepeatDelayMs &&
                         nowMs - _dpadLastRepeatMs >= DpadRepeatIntervalMs)
                {
                    _dpadLastRepeatMs = nowMs;
                    foreach (GamepadButtons b in DpadButtons)
                        if ((dpad & b) != 0) ButtonDown?.Invoke(b);
                }

                double now = sw.Elapsed.TotalSeconds;
                double dt = Math.Min(now - lastTickSec, 0.05); // duraksamalarda sıçramayı önle
                lastTickSec = now;

                Tick?.Invoke(new StickTick(
                    Normalize(pad.LX, LeftDeadZone),
                    Normalize(pad.LY, LeftDeadZone),
                    Normalize(pad.RX, RightDeadZone),
                    Normalize(pad.RY, RightDeadZone),
                    pad.LT / 255.0,
                    pad.RT / 255.0,
                    dt));

                Thread.Sleep(DesktopPollMs);
            }
            else
            {
                // Game Mode: sıfır event / sıfır enjeksiyon. (Radyal menü PS/Guide
                // basılı tutmayla açılır; açılınca _menuMode devreye girip yukarıdaki
                // Desktop dalına geçilir, böylece menü input'u akar.)
                _prevButtons = buttons;
                lastTickSec = sw.Elapsed.TotalSeconds;
                Thread.Sleep(GamePollMs);
            }
        }

        if (fineTimer) timeEndPeriod(1);
    }

    private void HandleCombo(GamepadButtons buttons, long nowMs)
    {
        const GamepadButtons combo = GamepadButtons.Back | GamepadButtons.Start;

        if ((buttons & combo) == combo)
        {
            if (_comboStartMs < 0)
            {
                _comboStartMs = nowMs;
            }
            else if (!_comboFired && nowMs - _comboStartMs >= ComboHoldMs)
            {
                _comboFired = true; // bırakılana kadar tekrar tetiklenmez
                ModeToggleRequested?.Invoke();
            }
        }
        else
        {
            _comboStartMs = -1;
            _comboFired = false;
        }
    }

    /// <summary>
    /// İlk bağlı kablosuz kolun pil seviyesini döner (kablolu/bilinmiyorsa null).
    /// </summary>
    public BatteryLevel? GetWirelessBatteryLevel()
    {
        int mask = _connectedMask;
        for (int i = 0; i < 4; i++)
        {
            if ((mask & (1 << i)) == 0) continue;
            try
            {
                BatteryInformation info = XInput.GetBatteryInformation(
                    (uint)i, BatteryDeviceType.Gamepad);
                if (info.BatteryType is BatteryType.Alkaline or BatteryType.Nimh)
                    return info.BatteryLevel;
            }
            catch
            {
                // pil bilgisi desteklenmiyor olabilir
            }
        }
        return null;
    }

    /// <summary>
    /// İlk bağlı kolun ham pil bilgisini metin olarak döner (teşhis/günlük için):
    /// hangi tip (Wired/Alkaline/Nimh/Disconnected) ve hangi seviye rapor ediliyor.
    /// </summary>
    public string GetBatteryDebug()
    {
        int mask = _connectedMask;
        for (int i = 0; i < 4; i++)
        {
            if ((mask & (1 << i)) == 0) continue;
            try
            {
                BatteryInformation info = XInput.GetBatteryInformation(
                    (uint)i, BatteryDeviceType.Gamepad);
                return $"slot {i}: type={info.BatteryType}, level={info.BatteryLevel}";
            }
            catch (Exception ex)
            {
                return $"slot {i}: battery query failed ({ex.GetType().Name})";
            }
        }
        return "no connected controller";
    }

    /// <summary>Basılı görünen tüm butonlar için ButtonUp yayınlar (mod geçişi/kopma temizliği).</summary>
    private void ReleaseHeldButtons()
    {
        GamepadButtons held = _prevButtons;
        _prevButtons = GamepadButtons.None;
        _heldDpad = GamepadButtons.None;
        foreach (GamepadButtons b in ObservedButtons)
            if ((held & b) != 0) ButtonUp?.Invoke(b);
    }

    /// <summary>Ölü bölgeyi çıkarıp -1..1 aralığına normalize eder.</summary>
    private static double Normalize(short value, short deadZone)
    {
        int v = value;
        if (Math.Abs(v) <= deadZone) return 0;
        double magnitude = (Math.Abs(v) - deadZone) / (32767.0 - deadZone);
        return Math.Sign(v) * Math.Min(magnitude, 1.0);
    }

    public void Dispose()
    {
        _running = false;
        if (_thread.IsAlive) _thread.Join(200);
    }

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint uPeriod);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint uPeriod);
}
