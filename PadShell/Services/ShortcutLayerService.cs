using Vortice.XInput;

namespace PadShell.Services;

/// <summary>
/// Select (Back/Create/Share) tuşu basılıyken kontrolcü bir medya/sistem kumandasına
/// dönüşür. Tüm kombolar arka/sağ tuşlarda — Create'e sol başparmakla basarken
/// rahatça erişilir (D-pad kullanılmaz, çünkü Create ile aynı eldedir):
///   Select + LT / RT = ses azalt / artır (basılı tutunca akıcı)
///   Select + LB / RB = önceki / sonraki parça
///   Select + A       = oynat/duraklat
///   Select + B       = sessize al
///   Select + X       = masaüstünü göster (Win+D)
///   Select + Y       = görev görünümü (Win+Tab)
/// Katman aktifken navigasyon/fare/klavye bastırılır (ShortcutLayerActive bayrağı).
/// </summary>
public sealed class ShortcutLayerService
{
    private const double TriggerThreshold = 0.5;
    private const int VolumeRepeatMs = 70; // ses basılı tutulurken adım aralığı

    private readonly NavigationState _state;
    private long _lastVolumeMs;

    public ShortcutLayerService(NavigationState state)
    {
        _state = state;
    }

    public void Attach(ControllerInputService controller)
    {
        controller.ButtonDown += OnButtonDown;
        controller.ButtonUp += OnButtonUp;
        controller.Tick += OnTick;
    }

    private void OnButtonDown(GamepadButtons button)
    {
        if (_state.QuickMenuActive) return; // radyal menü açık

        if (button == GamepadButtons.Back)
        {
            _state.ShortcutLayerActive = true;
            return;
        }

        if (!_state.ShortcutLayerActive) return;

        switch (button)
        {
            case GamepadButtons.LeftShoulder: VirtualInputSender.KeyTap(VirtualKeys.MediaPrev); break;
            case GamepadButtons.RightShoulder: VirtualInputSender.KeyTap(VirtualKeys.MediaNext); break;
            case GamepadButtons.A: VirtualInputSender.KeyTap(VirtualKeys.MediaPlayPause); break;
            case GamepadButtons.B: VirtualInputSender.KeyTap(VirtualKeys.VolumeMute); break;
            case GamepadButtons.X: Chord(VirtualKeys.Win, VirtualKeys.D); break;
            case GamepadButtons.Y: Chord(VirtualKeys.Win, VirtualKeys.Tab); break;
        }
    }

    private void OnButtonUp(GamepadButtons button)
    {
        if (button == GamepadButtons.Back)
            _state.ShortcutLayerActive = false;
    }

    /// <summary>Select basılıyken LT/RT ile sesi ayarlar; basılı tutulunca tekrar eder.</summary>
    private void OnTick(StickTick t)
    {
        if (!_state.ShortcutLayerActive) return;

        long now = Environment.TickCount64;
        if (now - _lastVolumeMs < VolumeRepeatMs) return;

        if (t.LeftTrigger > TriggerThreshold)
        {
            VirtualInputSender.KeyTap(VirtualKeys.VolumeDown);
            _lastVolumeMs = now;
        }
        else if (t.RightTrigger > TriggerThreshold)
        {
            VirtualInputSender.KeyTap(VirtualKeys.VolumeUp);
            _lastVolumeMs = now;
        }
    }

    private static void Chord(ushort modifier, ushort key)
    {
        VirtualInputSender.KeyDown(modifier);
        VirtualInputSender.KeyTap(key);
        VirtualInputSender.KeyUp(modifier);
    }
}
