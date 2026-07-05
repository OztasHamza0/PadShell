using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace PadShell.Services;

/// <summary>Uygulamanın iki ana modu.</summary>
public enum PadMode
{
    /// <summary>Kontrolcü input'u UI navigasyonuna/sanal fareye çevrilir.</summary>
    Desktop,

    /// <summary>PadShell hiçbir input'a dokunmaz; oyun ham sinyali alır.</summary>
    Game
}

public sealed class ModeChangedEventArgs : EventArgs
{
    public PadMode Mode { get; }
    public string ProcessName { get; }
    public string Reason { get; }

    public ModeChangedEventArgs(PadMode mode, string processName, string reason)
    {
        Mode = mode;
        ProcessName = processName;
        Reason = reason;
    }
}

/// <summary>
/// Foreground pencereyi izler ve sinyal hiyerarşisine göre Desktop/Game modu kararı verir:
///   1. Manuel/config override (process bazlı)
///   2. SHQueryUserNotificationState == D3D exclusive fullscreen (OS'un kendi sinyali)
///   3. Sezgisel: borderless + monitörü kaplıyor VE process "desktop-first" listesinde değil
///   4. Varsayılan: Desktop
/// Foreground değişimini SetWinEventHook anında yakalar; aynı pencerenin sonradan
/// fullscreen'e geçmesi gibi durumlar için 500 ms'lik bir yeniden değerlendirme
/// zamanlayıcısı da çalışır.
/// </summary>
public sealed class ModeManager : IDisposable
{
    public event EventHandler<ModeChangedEventArgs>? ModeChanged;

    public PadMode CurrentMode { get; private set; } = PadMode.Desktop;

    // Windows shell processleri — bunlar hiçbir koşulda otomatik Game Mode'a alınmaz
    // (boş masaüstünde foreground olan explorer, ekranı kaplayan borderless bir
    // pencere gibi göründüğü için bu liste kritik). Kullanıcının düzenleyebildiği
    // tarayıcı/oynatıcı listesi ise config dosyasındadır.
    private static readonly HashSet<string> ShellProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "searchhost", "startmenuexperiencehost", "shellexperiencehost",
        "lockapp", "applicationframehost", "padshell"
    };

    // Oturumluk (kaydedilmeyen) pinler — kalıcı kurallar config'tedir
    private readonly Dictionary<string, PadMode> _manualOverrides = new(StringComparer.OrdinalIgnoreCase);

    private readonly ConfigManager _config;
    private readonly DispatcherTimer _pollTimer;
    private WinEventDelegate? _winEventDelegate; // GC'nin delegate'i toplamaması için alanda tutulur
    private IntPtr _hookHandle;
    private string _lastProcessName = "";

    public ModeManager(ConfigManager config)
    {
        _config = config;
        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _pollTimer.Tick += (_, _) => Evaluate("periodic check");
    }

    /// <summary>UI thread'inde çağrılmalı (WinEvent hook mesaj döngüsüne ihtiyaç duyar).</summary>
    public void Start()
    {
        _winEventDelegate = OnWinEvent;
        _hookHandle = SetWinEventHook(
            EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND,
            IntPtr.Zero, _winEventDelegate, 0, 0, WINEVENT_OUTOFCONTEXT);

        _pollTimer.Start();
        Evaluate("startup");
    }

    /// <summary>
    /// Foreground'daki process için modu elle tersine çevirir (Select+Start / Ctrl+Alt+G).
    /// Game'e alma KALICIDIR (config'e yazılır — pencereli oyunlar bir kez tanıtılır,
    /// hep hatırlanır). Desktop'a çekme kalıcı Game kaydını geri alır; kayıt yoksa
    /// sadece bu oturum için pinler.
    /// </summary>
    public void ToggleManual()
    {
        string procName = GetForegroundProcessName();
        if (procName.Length == 0) return;

        PadMode target = CurrentMode == PadMode.Desktop ? PadMode.Game : PadMode.Desktop;

        if (target == PadMode.Game)
        {
            _manualOverrides.Remove(procName);
            _config.Config.ProcessModeOverrides[procName] = "Game";
            _config.Save();
            Evaluate($"manual: {procName} added to permanent Game list");
        }
        else
        {
            bool removedPermanent = _config.Config.ProcessModeOverrides.Remove(procName);
            if (removedPermanent) _config.Save();
            _manualOverrides[procName] = PadMode.Desktop;
            Evaluate(removedPermanent
                ? $"manual: {procName} removed from permanent Game list"
                : $"manual: {procName} pinned to Desktop for this session");
        }
    }

    private void OnWinEvent(IntPtr hook, uint eventType, IntPtr hwnd,
        int idObject, int idChild, uint thread, uint time)
    {
        Evaluate("foreground changed");
    }

    private void Evaluate(string trigger)
    {
        IntPtr hwnd = GetForegroundWindow();
        string procName = GetProcessName(hwnd);

        PadMode mode;
        string reason;

        if (_manualOverrides.TryGetValue(procName, out PadMode forced))
        {
            mode = forced;
            reason = "override (session pin)";
        }
        else if (_config.Config.ProcessModeOverrides.TryGetValue(procName, out string? saved) &&
                 Enum.TryParse(saved, ignoreCase: true, out PadMode savedMode))
        {
            mode = savedMode;
            reason = "override (config rule)";
        }
        else if (QueryNotificationState() == QUNS_RUNNING_D3D_FULL_SCREEN)
        {
            mode = PadMode.Game;
            reason = "OS signal: D3D exclusive fullscreen";
        }
        else if (IsBorderlessFullscreen(hwnd) &&
                 !ShellProcesses.Contains(procName) && !_config.IsDesktopFirst(procName))
        {
            mode = PadMode.Game;
            reason = "heuristic: borderless fullscreen";
        }
        else
        {
            mode = PadMode.Desktop;
            reason = "default";
        }

        // Sadece mod veya foreground process değiştiğinde event fırlat (log spam'i önle)
        if (mode != CurrentMode || !string.Equals(procName, _lastProcessName, StringComparison.OrdinalIgnoreCase))
        {
            CurrentMode = mode;
            _lastProcessName = procName;
            ModeChanged?.Invoke(this, new ModeChangedEventArgs(mode, procName, $"{reason} — trigger: {trigger}"));
        }
    }

    private string GetForegroundProcessName() => GetProcessName(GetForegroundWindow());

    private static string GetProcessName(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return "";
        try
        {
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0) return "";
            using var proc = Process.GetProcessById((int)pid);
            return proc.ProcessName;
        }
        catch
        {
            return ""; // process bu arada kapanmış olabilir
        }
    }

    /// <summary>Pencere başlık çubuğu olmadan (borderless) bulunduğu monitörü tamamen kaplıyor mu?</summary>
    private static bool IsBorderlessFullscreen(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        if (!GetWindowRect(hwnd, out RECT winRect)) return false;

        IntPtr monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(monitor, ref mi)) return false;

        bool coversMonitor =
            winRect.Left <= mi.rcMonitor.Left && winRect.Top <= mi.rcMonitor.Top &&
            winRect.Right >= mi.rcMonitor.Right && winRect.Bottom >= mi.rcMonitor.Bottom;

        int style = GetWindowLong(hwnd, GWL_STYLE);
        bool borderless = (style & WS_CAPTION) != WS_CAPTION;

        return coversMonitor && borderless;
    }

    private static int QueryNotificationState()
    {
        // Hata durumunda 0 döner; 0 hiçbir QUNS_ değerine denk gelmez → sinyal yok sayılır
        return SHQueryUserNotificationState(out int state) == 0 ? state : 0;
    }

    public void Dispose()
    {
        _pollTimer.Stop();
        if (_hookHandle != IntPtr.Zero)
        {
            UnhookWinEvent(_hookHandle);
            _hookHandle = IntPtr.Zero;
        }
    }

    #region Win32

    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint WINEVENT_OUTOFCONTEXT = 0;
    private const int GWL_STYLE = -16;
    private const int WS_CAPTION = 0x00C00000;
    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const int QUNS_RUNNING_D3D_FULL_SCREEN = 3;

    private delegate void WinEventDelegate(IntPtr hWinEventHook, uint eventType, IntPtr hwnd,
        int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc,
        WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int pquns);

    #endregion
}
