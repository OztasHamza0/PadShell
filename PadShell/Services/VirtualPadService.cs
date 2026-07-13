using Nefarius.ViGEm.Client;
using Nefarius.ViGEm.Client.Targets;
using Nefarius.ViGEm.Client.Targets.Xbox360;
using Vortice.XInput;

namespace PadShell.Services;

/// <summary>
/// ViGEmBus üzerinden SANAL bir Xbox 360 kolu yaratır ve oyuna onu gösterir.
///
/// Amaç: F1 gibi oyunlar direksiyonu SOL STICK'ten okur. Fiziksel kolun sol stick'i
/// küçük bir çubuktur; hassas süremezsin. Burada sanal kolun sol stick X'ini
/// SteeringService'in ürettiği MUTLAK açı sürer; kalan her şey (butonlar, tetikler,
/// sağ stick, hatta sol stick Y) fiziksel DS4'ten AYNEN geçer.
///
/// ÇİFT GİRDİ UYARISI: HidHide kurulu değilse oyun hem fiziksel DS4'ü hem bu sanal
/// kolu görür. Direksiyon için sorun olmaz (kolu döndürürken fiziksel sol stick
/// merkezdedir → 0 girdi), ama emin olmak için PassThrough'u kapatıp yalnızca
/// direksiyonu göndermek de mümkün (SteeringOnly modu).
/// </summary>
public sealed class VirtualPadService : IDisposable
{
    private ViGEmClient? _client;
    private IXbox360Controller? _pad;

    public bool Connected { get; private set; }

    /// <summary>Son hata (ViGEmBus kurulu değilse burada görünür).</summary>
    public string? LastError { get; private set; }

    /// <summary>
    /// true: DS4'ün tüm girdileri sanal kola aktarılır (oyun tek kol görür gibi davranır).
    /// false: SADECE direksiyon ekseni gönderilir, kalan her şey nötr kalır — fiziksel
    /// DS4 oyunda kendi işini yapmaya devam eder (çift girdi riski en aza iner).
    /// </summary>
    public bool PassThrough { get; set; } = true;

    /// <summary>
    /// Oyunun GÖNDERDİĞİ titreşim (kerb, fren kilitlenmesi, patinaj...). Oyun bunu sanal
    /// kola yollar; buradan yakalayıp fiziksel DS4'e aktarıyoruz — yoksa kaybolup giderdi.
    /// </summary>
    public byte GameStrong { get; private set; }   // büyük/yavaş motor
    public byte GameWeak { get; private set; }     // küçük/hızlı motor

    public bool Start()
    {
        if (Connected) return true;
        try
        {
            _client = new ViGEmClient();          // ViGEmBus sürücüsüne bağlan
            _pad = _client.CreateXbox360Controller();
            _pad.AutoSubmitReport = false;        // raporu biz toplu göndereceğiz

            // Oyunun titreşim komutlarını yakala
            _pad.FeedbackReceived += (_, e) =>
            {
                GameStrong = e.LargeMotor;
                GameWeak = e.SmallMotor;
            };

            _pad.Connect();
            Connected = true;
            LastError = null;
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            Stop();
            return false;
        }
    }

    public void Stop()
    {
        try { _pad?.Disconnect(); } catch { /* zaten kopmuş olabilir */ }
        _pad = null;
        try { _client?.Dispose(); } catch { }
        _client = null;
        Connected = false;
        GameStrong = 0;
        GameWeak = 0;
    }

    /// <summary>Sanal kolu günceller. steerX: direksiyon açısının stick karşılığı (-32768..32767).</summary>
    public void Update(in PadReading r, short steerX)
    {
        if (!Connected || _pad == null) return;

        try
        {
            // Direksiyon: her zaman sol stick X'e biner — oyunun okuduğu eksen bu.
            _pad.SetAxisValue(Xbox360Axis.LeftThumbX, steerX);

            if (PassThrough && r.Connected)
            {
                _pad.SetAxisValue(Xbox360Axis.LeftThumbY, r.LY);
                _pad.SetAxisValue(Xbox360Axis.RightThumbX, r.RX);
                _pad.SetAxisValue(Xbox360Axis.RightThumbY, r.RY);
                _pad.SetSliderValue(Xbox360Slider.LeftTrigger, r.LT);
                _pad.SetSliderValue(Xbox360Slider.RightTrigger, r.RT);

                GamepadButtons b = r.Buttons;
                _pad.SetButtonState(Xbox360Button.A, b.HasFlag(GamepadButtons.A));
                _pad.SetButtonState(Xbox360Button.B, b.HasFlag(GamepadButtons.B));
                _pad.SetButtonState(Xbox360Button.X, b.HasFlag(GamepadButtons.X));
                _pad.SetButtonState(Xbox360Button.Y, b.HasFlag(GamepadButtons.Y));
                _pad.SetButtonState(Xbox360Button.LeftShoulder, b.HasFlag(GamepadButtons.LeftShoulder));
                _pad.SetButtonState(Xbox360Button.RightShoulder, b.HasFlag(GamepadButtons.RightShoulder));
                _pad.SetButtonState(Xbox360Button.Back, b.HasFlag(GamepadButtons.Back));
                _pad.SetButtonState(Xbox360Button.Start, b.HasFlag(GamepadButtons.Start));
                _pad.SetButtonState(Xbox360Button.LeftThumb, b.HasFlag(GamepadButtons.LeftThumb));
                _pad.SetButtonState(Xbox360Button.RightThumb, b.HasFlag(GamepadButtons.RightThumb));
                _pad.SetButtonState(Xbox360Button.Up, b.HasFlag(GamepadButtons.DPadUp));
                _pad.SetButtonState(Xbox360Button.Down, b.HasFlag(GamepadButtons.DPadDown));
                _pad.SetButtonState(Xbox360Button.Left, b.HasFlag(GamepadButtons.DPadLeft));
                _pad.SetButtonState(Xbox360Button.Right, b.HasFlag(GamepadButtons.DPadRight));
            }
            else
            {
                // Yalnızca direksiyon: kalan her şey nötr (fiziksel kol işini kendi görür)
                _pad.SetAxisValue(Xbox360Axis.LeftThumbY, 0);
                _pad.SetAxisValue(Xbox360Axis.RightThumbX, 0);
                _pad.SetAxisValue(Xbox360Axis.RightThumbY, 0);
                _pad.SetSliderValue(Xbox360Slider.LeftTrigger, 0);
                _pad.SetSliderValue(Xbox360Slider.RightTrigger, 0);
            }

            _pad.SubmitReport();
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            Stop(); // sürücü kopmuş olabilir — kullanıcı tekrar açsın
        }
    }

    public void Dispose() => Stop();
}
