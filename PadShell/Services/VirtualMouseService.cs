using Vortice.XInput;

namespace PadShell.Services;

/// <summary>
/// Kontrolcü event'lerini sanal fareye çevirir:
///   Sol analog  → imleç hareketi (karesel ivme eğrisi: hafif eğimde hassas, uçta hızlı)
///   Sağ analog  → dikey/yatay kaydırma
///   A           → sol tık (basılı tutma = sürükleme çalışır)
///   B           → sağ tık
/// Soft cursor (D-pad navigasyonu) aktifken A/B tıklamaları bastırılır —
/// o durumda tuşlar NavigationCoordinator'a aittir.
/// ControllerInputService Game Mode'da event yaymadığı için bu sınıfın
/// ayrıca mod kontrolü yapmasına gerek yoktur.
/// </summary>
public sealed class VirtualMouseService
{
    private readonly NavigationState _navState;
    private readonly ConfigManager _config; // hızlar config'ten canlı okunur

    // SendInput tam sayı istediği için kesirli kalıntılar biriktirilir,
    // yoksa yavaş hareketler tamamen kaybolur
    private double _fracX, _fracY, _fracWheel, _fracHWheel;

    // Down'u bizim gönderdiğimiz tuşların takibi — navigasyon araya girse bile
    // sol/sağ tık basılı takılı kalmaz
    private bool _leftDown, _rightDown;

    public VirtualMouseService(NavigationState navState, ConfigManager config)
    {
        _navState = navState;
        _config = config;
    }

    public void Attach(ControllerInputService controller)
    {
        controller.Tick += OnTick;
        controller.ButtonDown += b => OnButton(b, down: true);
        controller.ButtonUp += b => OnButton(b, down: false);
    }

    private void OnButton(GamepadButtons button, bool down)
    {
        if (_navState.QuickMenuActive) return; // tuşlar radyal menünün

        switch (button)
        {
            case GamepadButtons.A:
                if (down)
                {
                    if (_navState.NavActive || _navState.KeyboardActive || _navState.ShortcutLayerActive)
                        return; // tuş başkasının
                    _leftDown = true;
                    VirtualInputSender.MouseLeft(down: true);
                }
                else if (_leftDown)
                {
                    _leftDown = false;
                    VirtualInputSender.MouseLeft(down: false);
                }
                break;

            case GamepadButtons.B:
                if (down)
                {
                    if (_navState.NavActive || _navState.KeyboardActive || _navState.ShortcutLayerActive)
                        return;
                    _rightDown = true;
                    VirtualInputSender.MouseRight(down: true);
                }
                else if (_rightDown)
                {
                    _rightDown = false;
                    VirtualInputSender.MouseRight(down: false);
                }
                break;

            case GamepadButtons.LeftThumb: // L3 = çift tık
                if (down && !_navState.NavActive && !_navState.KeyboardActive && !_navState.ShortcutLayerActive)
                {
                    VirtualInputSender.MouseLeft(down: true);
                    VirtualInputSender.MouseLeft(down: false);
                    VirtualInputSender.MouseLeft(down: true);
                    VirtualInputSender.MouseLeft(down: false);
                }
                break;
        }
    }

    private void OnTick(StickTick t)
    {
        if (_navState.QuickMenuActive) return; // radyal menü açıkken imleç hareket etmez

        double maxSpeed = _config.Profile.MouseMaxSpeedPxPerSec;
        double maxScroll = _config.Profile.ScrollNotchesPerSec;

        // Tetik hız modları: LT basılı = hassas (keskin nişancı), RT basılı = turbo
        double multiplier = 1.0;
        if (t.LeftTrigger > 0.5) multiplier = 0.3;
        else if (t.RightTrigger > 0.5) multiplier = 2.0;
        maxSpeed *= multiplier;
        maxScroll *= multiplier;

        // İmleç: ekran Y'si aşağı doğru arttığı için stick Y ters çevrilir
        _fracX += Curve(t.LeftX) * maxSpeed * t.DeltaSeconds;
        _fracY += -Curve(t.LeftY) * maxSpeed * t.DeltaSeconds;

        int dx = (int)_fracX, dy = (int)_fracY;
        if (dx != 0 || dy != 0)
        {
            _fracX -= dx;
            _fracY -= dy;
            VirtualInputSender.MoveMouse(dx, dy);
        }

        // Kaydırma: küçük deltalar (çentik altı) gönderilir → akıcı "precision scroll"
        _fracWheel += Curve(t.RightY) * maxScroll * 120 * t.DeltaSeconds;
        int wheel = (int)_fracWheel;
        if (wheel != 0)
        {
            _fracWheel -= wheel;
            VirtualInputSender.Wheel(wheel);
        }

        _fracHWheel += Curve(t.RightX) * maxScroll * 120 * t.DeltaSeconds;
        int hWheel = (int)_fracHWheel;
        if (hWheel != 0)
        {
            _fracHWheel -= hWheel;
            VirtualInputSender.HorizontalWheel(hWheel);
        }
    }

    /// <summary>Karesel tepki eğrisi; işaret korunur.</summary>
    private static double Curve(double v) => Math.Sign(v) * v * v;
}
