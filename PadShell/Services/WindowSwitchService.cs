using Vortice.XInput;

namespace PadShell.Services;

/// <summary>
/// Kontrolcüyle pencere değiştirme (Alt-Tab):
///   LB basılı tut            → Alt basılı tutulur (pencere değiştirici açık kalır)
///   LB basılıyken RB'ye bas  → Tab (listede bir sonraki pencere)
///   LB'yi bırak              → Alt bırakılır, seçili pencereye geçilir
///   Tek başına RB            → son kullanılan pencereye hızlı geçiş (Alt+Tab tak-çıkar)
/// ControllerInputService Game Mode'da event yaymadığı ve moddan çıkarken basılı
/// tuşları bıraktığı için Alt'ın basılı takılı kalma riski yoktur.
/// </summary>
public sealed class WindowSwitchService
{
    // Ard arda Tab'lar arasında minimum süre. Buton jitter'ı veya kolun tek
    // basışı çift üretmesi durumunda switcher'ın uçup gitmesini önler; kullanıcı
    // her basışta net bir adım ilerler ve durup seçebilir.
    private const int TabDebounceMs = 300;

    private readonly NavigationState _state;
    private bool _altHeld;
    private long _lastTabMs;

    public WindowSwitchService(NavigationState state)
    {
        _state = state;
    }

    public void Attach(ControllerInputService controller)
    {
        controller.ButtonDown += OnButtonDown;
        controller.ButtonUp += OnButtonUp;
    }

    private void OnButtonDown(GamepadButtons button)
    {
        // Klavye açıkken de LB/RB serbest (shift/sembol artık LT/RT'de) → Alt-Tab çalışır
        if (_state.ShortcutLayerActive) return; // Select basılı → kısayol katmanı
        if (_state.QuickMenuActive) return;     // radyal menü açık

        switch (button)
        {
            case GamepadButtons.LeftShoulder:
                _altHeld = true;
                VirtualInputSender.KeyDown(VirtualKeys.Alt);
                break;

            case GamepadButtons.RightShoulder when _altHeld:
                if (TabAllowed()) VirtualInputSender.KeyTap(VirtualKeys.Tab);
                break;

            case GamepadButtons.RightShoulder:
                // Hızlı geçiş: son pencereye dön
                if (TabAllowed())
                {
                    VirtualInputSender.KeyDown(VirtualKeys.Alt);
                    VirtualInputSender.KeyTap(VirtualKeys.Tab);
                    VirtualInputSender.KeyUp(VirtualKeys.Alt);
                }
                break;
        }
    }

    /// <summary>Son Tab'dan bu yana yeterli süre geçtiyse true (jitter/çift-basış filtresi).</summary>
    private bool TabAllowed()
    {
        long now = Environment.TickCount64;
        if (now - _lastTabMs < TabDebounceMs) return false;
        _lastTabMs = now;
        return true;
    }

    private void OnButtonUp(GamepadButtons button)
    {
        if (button == GamepadButtons.LeftShoulder && _altHeld)
        {
            _altHeld = false;
            VirtualInputSender.KeyUp(VirtualKeys.Alt);
        }
    }
}
