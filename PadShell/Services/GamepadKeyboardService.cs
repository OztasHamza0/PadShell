using System.Windows.Threading;
using Vortice.XInput;

namespace PadShell.Services;

/// <summary>
/// Sanal klavyenin yaşam döngüsünü ve kontrolcü eşlemesini yönetir.
/// Klavye açıkken kontrolcü tuşları buraya aittir (diğer servisler
/// NavigationState.KeyboardActive bayrağına bakarak geri çekilir):
///   D-pad = tuş seç, A = yaz, B = sil, X = boşluk, Start = Enter,
///   LT = büyük harf, RT = sembol sayfası, Y = klavyeyi kapat
/// LT/RT tetikleri kullanılır (LB/RB değil) — böylece omuz tuşları serbest kalır
/// ve klavye tuş düzeni Alt-Tab'la çakışmaz.
/// </summary>
public sealed class GamepadKeyboardService
{
    // Yazma sırasında beliren öneri listeleri odak olayı üretir; bu süre içinde
    // gelen "odak yazı alanından çıktı" sinyalleri klavyeyi kapatamaz
    private const int TypingGraceMs = 1500;

    // "Odak çıktı" sinyali sonrası gerçek odağı doğrulamadan önce beklenecek süre —
    // Chromium'un hover kaynaklı sahte focus olaylarını elemek için
    private const int CloseVerifyDelayMs = 400;

    // Tetik "basıldı" eşiği (0..1)
    private const double TriggerThreshold = 0.5;

    private readonly NavigationState _state;
    private readonly Dispatcher _dispatcher;
    private readonly Action<string> _log;
    private KeyboardWindow? _window;
    private long _lastTypeTick;
    private int _closePending;      // 0/1 — üst üste doğrulama zamanlamayı önler
    private bool _ltHeld, _rtHeld;  // tetik kenar algılama (shift / sembol sayfası)

    /// <summary>
    /// Gerçek odağın hâlâ bir yazı alanında olup olmadığını söyleyen sorgu
    /// (UiaNavigationEngine.FocusedElementIsTextInput'a bağlanır).
    /// </summary>
    public Func<bool>? FocusProbe { get; set; }

    /// <summary>Bağlı kol PlayStation mı? (rozet sembolleri buna göre: ✕○□△ / ABXY)</summary>
    public Func<bool>? IsPlayStationController { get; set; }

    /// <summary>PS (Guide) butonu şu an basılı mı? (PS+R3 aç/kapat kombosu için)</summary>
    public Func<bool>? IsGuideHeld { get; set; }

    /// <summary>Elle aç/kapat kombosu: "R3" (sağ stick bas) veya "PS+R3".</summary>
    public string ToggleCombo { get; set; } = "PS+R3";

    public GamepadKeyboardService(NavigationState state, Dispatcher dispatcher, Action<string> log)
    {
        _state = state;
        _dispatcher = dispatcher;
        _log = log;
    }

    public void Attach(ControllerInputService controller)
    {
        controller.ButtonDown += OnButtonDown;
        controller.Tick += OnTick;
    }

    public void Open()
    {
        _dispatcher.InvokeAsync(() =>
        {
            if (_state.KeyboardActive) return;

            if (_window == null)
            {
                _window = new KeyboardWindow();
                _window.CloseRequested += Close;
                _window.KeySent += () =>
                    Interlocked.Exchange(ref _lastTypeTick, Environment.TickCount64);
            }

            _window.SetControllerType(IsPlayStationController?.Invoke() ?? false);
            _window.ShowKeyboard();
            _state.KeyboardActive = true;
            _log("Virtual keyboard opened.");
        });
    }

    /// <summary>
    /// Odak takibinden gelen kapatma isteği. İki koruma vardır:
    /// 1) Kullanıcı hâlâ yazıyorsa (TypingGraceMs) yok sayılır.
    /// 2) Kısa bir gecikme sonrası GERÇEK odak sorgulanır — hâlâ yazı alanındaysa
    ///    olay sahteydi (Chromium hover), klavye açık kalır.
    /// </summary>
    public void CloseIfIdle()
    {
        if (Environment.TickCount64 - Interlocked.Read(ref _lastTypeTick) < TypingGraceMs)
            return;

        if (Interlocked.CompareExchange(ref _closePending, 1, 0) != 0)
            return; // doğrulama zaten planlandı

        Task.Delay(CloseVerifyDelayMs).ContinueWith(_ =>
        {
            Interlocked.Exchange(ref _closePending, 0);

            if (!_state.KeyboardActive) return;
            if (Environment.TickCount64 - Interlocked.Read(ref _lastTypeTick) < TypingGraceMs) return;
            if (FocusProbe?.Invoke() == true) return; // gerçek odak hâlâ yazı alanında

            Close();
        });
    }

    public void Close()
    {
        _dispatcher.InvokeAsync(() =>
        {
            if (!_state.KeyboardActive) return;

            _state.KeyboardActive = false;
            _window?.HideKeyboard();
            _log("Virtual keyboard closed.");
        });
    }

    private void OnButtonDown(GamepadButtons button)
    {
        if (_state.ShortcutLayerActive) return; // Select basılı → tuşlar kısayol katmanının
        if (_state.QuickMenuActive) return;     // radyal menü açık

        // R3 (veya PS+R3) = klavyeyi elle aç/kapat
        if (button == GamepadButtons.RightThumb)
        {
            bool comboOk = ToggleCombo == "R3" || (IsGuideHeld?.Invoke() ?? false);
            if (comboOk)
            {
                if (_state.KeyboardActive) Close();
                else Open();
                return;
            }
        }

        if (!_state.KeyboardActive) return; // klavye kapalıyken tuşlar diğer servislerin

        _dispatcher.InvokeAsync(() =>
        {
            if (!_state.KeyboardActive || _window == null) return;

            switch (button)
            {
                case GamepadButtons.DPadUp: _window.MoveSelection(0, -1); break;
                case GamepadButtons.DPadDown: _window.MoveSelection(0, 1); break;
                case GamepadButtons.DPadLeft: _window.MoveSelection(-1, 0); break;
                case GamepadButtons.DPadRight: _window.MoveSelection(1, 0); break;
                case GamepadButtons.A: _window.PressSelected(); break;
                case GamepadButtons.B: _window.PressBackspace(); break;
                case GamepadButtons.X: _window.PressSpace(); break;
                case GamepadButtons.Y: Close(); break;
                case GamepadButtons.Start: _window.PressEnter(); break;
                // LB/RB artık klavyede kullanılmıyor — büyük harf/sembol için LT/RT (OnTick)
            }
        });
    }

    /// <summary>
    /// Tetikleri (LT/RT) klavyede kullanır: LT = büyük harf (shift), RT = sembol
    /// sayfası. Kenar algılama polling thread'inde; eylem UI thread'ine marshal edilir.
    /// </summary>
    private void OnTick(StickTick t)
    {
        if (!_state.KeyboardActive)
        {
            _ltHeld = false;
            _rtHeld = false;
            return;
        }

        bool lt = t.LeftTrigger > TriggerThreshold;
        if (lt && !_ltHeld)
        {
            _ltHeld = true;
            _dispatcher.InvokeAsync(() => { if (_state.KeyboardActive) _window?.ToggleShift(); });
        }
        else if (!lt) _ltHeld = false;

        bool rt = t.RightTrigger > TriggerThreshold;
        if (rt && !_rtHeld)
        {
            _rtHeld = true;
            _dispatcher.InvokeAsync(() => { if (_state.KeyboardActive) _window?.TogglePage(); });
        }
        else if (!rt) _rtHeld = false;
    }
}
