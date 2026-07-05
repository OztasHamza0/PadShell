using System.Runtime.InteropServices;
using Vortice.XInput;

namespace PadShell.Services;

/// <summary>
/// Navigasyon motoru ile sanal fare arasında paylaşılan durum:
/// soft cursor aktifken A/B fare tıklaması yerine navigasyona gider.
/// </summary>
public sealed class NavigationState
{
    public volatile bool NavActive;

    /// <summary>Sanal klavye açık — D-pad/A/B/X/Y/LB/RB/Start klavyeye aittir.</summary>
    public volatile bool KeyboardActive;

    /// <summary>Select basılı — tuşlar medya/sistem kısayol katmanına aittir.</summary>
    public volatile bool ShortcutLayerActive;

    /// <summary>Radyal hızlı menü açık — tüm normal tuşlar menüye aittir.</summary>
    public volatile bool QuickMenuActive;
}

/// <summary>
/// Kontrolcü event'lerini UIA navigasyonuna bağlar (soft cursor mantığı):
///   D-pad      → tarama tazele + komşu elemente atla, overlay vurgusu güncelle
///   A          → vurgulu elementi aktive et (Invoke/Select/Toggle/fare fallback)
///   B          → Escape gönder
///   Y          → pencereyi yeniden tara
///   Sol analog → navigasyondan çık, fare moduna dön
/// Event'ler polling thread'inde gelir; overlay güncellemeleri Dispatcher'a
/// marshal edilir, tarama/aktivasyon Task'larda koşar — UI asla bloklanmaz.
/// </summary>
public sealed class NavigationCoordinator
{
    private const int ScanFreshnessMs = 6000;         // bu süreden eski tarama bayat sayılır
    private const double StickExitThreshold = 0.35;   // sol analog bu eşiği aşarsa fare moduna dön
    private const double ScrollInvalidateThreshold = 0.35; // sağ analog kaydırma → eleman konumları kayar
    private const int MouseExitDistanceSq = 25;       // tick başına ~5 px gerçek fare hareketi → navigasyondan çık

    private readonly UiaNavigationEngine _engine;
    private readonly OverlayWindow _overlay;
    private readonly NavigationState _state;
    private readonly Action<string> _log;

    private ScanResult? _snapshot;
    private long _scanTimestamp;
    private int _scanning; // 0/1 — Interlocked ile eşzamanlı taramayı önler
    private int _currentIndex = -1;

    // Yeniden taramada navigasyon konumunu korumak için: son vurgulanan öğenin
    // ekran dikdörtgeni + tarama sırasında yutulan D-pad basışı
    private System.Drawing.Rectangle? _lastHighlightRect;
    private (int dx, int dy)? _pendingMove;

    // Gerçek fare hareketi algılama (fiziksel fare de navigasyondan çıkarmalı).
    // Fallback tıklamada imleci BİZ taşıdığımız için kısa süre bastırılır.
    private bool _cursorTracked;
    private int _lastCursorX, _lastCursorY;
    private long _suppressMouseExitUntil;

    public NavigationCoordinator(UiaNavigationEngine engine, OverlayWindow overlay,
        NavigationState state, Action<string> log)
    {
        _engine = engine;
        _overlay = overlay;
        _state = state;
        _log = log;
    }

    public void Attach(ControllerInputService controller)
    {
        controller.ButtonDown += OnButtonDown;
        controller.Tick += OnTick;
    }

    /// <summary>Soft cursor'ı kapatır, fare moduna döner (mod değişiminde de çağrılır).</summary>
    public void Deactivate()
    {
        if (!_state.NavActive) return;
        _state.NavActive = false;
        _currentIndex = -1;
        _lastHighlightRect = null;
        _pendingMove = null;
        _cursorTracked = false;
        _overlay.Dispatcher.InvokeAsync(_overlay.HideHighlight);
    }

    private void OnTick(StickTick tick)
    {
        if (_state.QuickMenuActive) return;

        if (!_state.NavActive)
        {
            _cursorTracked = false;
            return;
        }

        if (Math.Abs(tick.LeftX) > StickExitThreshold || Math.Abs(tick.LeftY) > StickExitThreshold)
        {
            Deactivate();
            return;
        }

        // Kaydırma öğe konumlarını kaydırır — mevcut tarama artık güvenilmez
        if (Math.Abs(tick.RightX) > ScrollInvalidateThreshold || Math.Abs(tick.RightY) > ScrollInvalidateThreshold)
            _scanTimestamp = 0;

        // Fiziksel fare hareketi de navigasyondan çıkarır (analogla tutarlı davranış)
        GetCursorPos(out POINT cursor);
        if (!_cursorTracked)
        {
            _lastCursorX = cursor.X;
            _lastCursorY = cursor.Y;
            _cursorTracked = true;
            return;
        }

        int dx = cursor.X - _lastCursorX;
        int dy = cursor.Y - _lastCursorY;
        _lastCursorX = cursor.X;
        _lastCursorY = cursor.Y;

        if (Environment.TickCount64 < _suppressMouseExitUntil) return; // hareket bizden (fallback tık)
        if (dx * dx + dy * dy > MouseExitDistanceSq)
            Deactivate();
    }

    /// <summary>A ile bir yazı alanı aktive edildiğinde tetiklenir — sanal klavye açılır.</summary>
    public event Action? EditActivated;

    private void OnButtonDown(GamepadButtons button)
    {
        if (_state.KeyboardActive) return;      // tuşlar klavyenin
        if (_state.ShortcutLayerActive) return; // tuşlar kısayol katmanının
        if (_state.QuickMenuActive) return;     // tuşlar radyal menünün

        switch (button)
        {
            case GamepadButtons.DPadUp: HandleDpad(0, -1); break;
            case GamepadButtons.DPadDown: HandleDpad(0, 1); break;
            case GamepadButtons.DPadLeft: HandleDpad(-1, 0); break;
            case GamepadButtons.DPadRight: HandleDpad(1, 0); break;
            case GamepadButtons.A: HandleActivate(); break;
            case GamepadButtons.B: HandleBack(); break;
            case GamepadButtons.Y: HandleRescan(); break;
        }
    }

    private void HandleDpad(int dirX, int dirY)
    {
        IntPtr hwnd = GetForegroundWindow();
        if (!IsNavigableWindow(hwnd)) return;

        ScanResult? snap = _snapshot;
        bool fresh = snap != null && snap.Hwnd == hwnd && snap.Elements.Count > 0 &&
                     Environment.TickCount64 - _scanTimestamp < ScanFreshnessMs;

        if (!fresh)
        {
            // Basış yutulmasın: navigasyon zaten aktifse yön kuyruğa alınır,
            // tarama bitince kalınan konumdan uygulanır
            if (_state.NavActive) _pendingMove = (dirX, dirY);
            StartScan(hwnd);
            return;
        }

        if (!_state.NavActive || _currentIndex < 0 || _currentIndex >= snap!.Elements.Count)
        {
            SelectNearestToMouseCursor(snap!);
            return;
        }

        _currentIndex = UiaNavigationEngine.FindNeighbor(snap.Elements, _currentIndex, dirX, dirY);
        ShowCurrent(snap);
    }

    private void HandleActivate()
    {
        if (!_state.NavActive) return; // fare modunda A'yı VirtualMouseService işler

        ScanResult? snap = _snapshot;
        if (snap == null || _currentIndex < 0 || _currentIndex >= snap.Elements.Count) return;

        NavElement element = snap.Elements[_currentIndex];
        _scanTimestamp = 0; // aktivasyon içeriği değiştirebilir → sonraki D-pad yeniden tarar
        _suppressMouseExitUntil = Environment.TickCount64 + 800; // fallback imleci taşıyabilir

        Task.Run(() =>
        {
            (string method, bool isTextInput) = _engine.Activate(element);
            string label = element.Name.Length > 40 ? element.Name[..40] + "…" : element.Name;
            _log($"Activated: \"{label}\" ({method})");

            if (isTextInput)
                EditActivated?.Invoke();
        });
    }

    private void HandleBack()
    {
        if (!_state.NavActive) return; // fare modunda B = sağ tık

        VirtualInputSender.KeyTap(VirtualKeys.Escape);
        _scanTimestamp = 0; // Escape bir dialog kapatmış olabilir
    }

    private void HandleRescan()
    {
        _scanTimestamp = 0;
        IntPtr hwnd = GetForegroundWindow();
        if (IsNavigableWindow(hwnd)) StartScan(hwnd);
    }

    private void StartScan(IntPtr hwnd)
    {
        if (Interlocked.CompareExchange(ref _scanning, 1, 0) != 0) return; // zaten taranıyor

        _engine.ScanAsync(hwnd).ContinueWith(task =>
        {
            Interlocked.Exchange(ref _scanning, 0);
            if (!task.IsCompletedSuccessfully) return;

            ScanResult result = task.Result;
            _snapshot = result;
            _scanTimestamp = Environment.TickCount64;

            _log($"UIA scan: {result.Elements.Count} items, {result.Duration.TotalMilliseconds:F0} ms" +
                 (result.Truncated ? " (budget exceeded, truncated)" : ""));

            if (result.Elements.Count == 0)
            {
                _pendingMove = null;
                return;
            }

            // Konum koruma: navigasyon zaten aktifse kaldığın öğenin konumundan
            // devam et; başa (fare imlecine) DÖNME. İlk aktivasyonda imleçten başla.
            if (_state.NavActive && _lastHighlightRect is { } last)
                SelectNearest(result, last.X + last.Width / 2.0, last.Y + last.Height / 2.0);
            else
                SelectNearestToMouseCursor(result);

            // Tarama sırasında yutulan D-pad basışını şimdi uygula
            if (_pendingMove is { } move)
            {
                _pendingMove = null;
                if (_currentIndex >= 0)
                {
                    _currentIndex = UiaNavigationEngine.FindNeighbor(
                        result.Elements, _currentIndex, move.dx, move.dy);
                    ShowCurrent(result);
                }
            }
        });
    }

    /// <summary>Navigasyona fare imlecine en yakın elementten başla — doğal giriş noktası.</summary>
    private void SelectNearestToMouseCursor(ScanResult snap)
    {
        GetCursorPos(out POINT cursor);
        SelectNearest(snap, cursor.X, cursor.Y);
    }

    private void SelectNearest(ScanResult snap, double x, double y)
    {
        int index = UiaNavigationEngine.FindNearest(snap.Elements, x, y);
        if (index < 0) return;

        _currentIndex = index;
        _state.NavActive = true;
        ShowCurrent(snap);
    }

    private void ShowCurrent(ScanResult snap)
    {
        System.Drawing.Rectangle rect = snap.Elements[_currentIndex].Rect;
        _lastHighlightRect = rect;
        _overlay.Dispatcher.InvokeAsync(() => _overlay.ShowHighlight(rect));
    }

    /// <summary>Geçersiz pencereleri ve PadShell'in kendi pencerelerini navigasyondan hariç tutar.</summary>
    private static bool IsNavigableWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        GetWindowThreadProcessId(hwnd, out uint pid);
        return pid != 0 && pid != (uint)Environment.ProcessId;
    }

    #region Win32

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    #endregion
}
