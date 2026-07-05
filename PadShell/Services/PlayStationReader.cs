using HidSharp;
using Vortice.XInput;

namespace PadShell.Services;

/// <summary>
/// Bir PlayStation kolundan okunan, Xbox (XInput) semantiğine çevrilmiş anlık durum.
/// Guide = PS butonu (XInput'ta yok; Game Mode'da PS+Share Alt-Tab kombosu için).
/// </summary>
public readonly record struct PadReading(
    bool Connected, GamepadButtons Buttons,
    short LX, short LY, short RX, short RY, byte LT, byte RT, bool Guide);

/// <summary>
/// DualShock 4 ve DualSense kollarını DOĞRUDAN HID'den okur (DS4Windows'a gerek
/// kalmadan). Kol XInput'ta görünmese bile — örn. DS4Windows "DualShock" çıkışında
/// ya da hiç aracı yokken — buradan okunur. Böylece oyun kolu native PlayStation
/// olarak görürken (adaptive trigger, touchpad, gyro), PadShell masaüstünde aynı
/// kolu okuyup navigasyon yapabilir.
///
/// Butonlar Xbox düzenine çevrilir (Cross→A, Circle→B, Kare→X, Üçgen→Y...) çünkü
/// PadShell'in tüm iç mantığı XInput semantiğiyle çalışır. Kol PAYLAŞIMLI (non-exclusive)
/// açılır — oyun aynı kolu aynı anda sorunsuz okur.
///
/// USB ve Bluetooth rapor formatları farklıdır; rapor kimliğinden ayrılır:
///   DS4  → 0x01 USB, 0x11 Bluetooth
///   DualSense → 0x01 USB, 0x31 Bluetooth
/// </summary>
public sealed class PlayStationReader : IDisposable
{
    private const int SonyVendorId = 0x054C;

    // Bilinen ürün kimlikleri
    private static readonly HashSet<int> Ds4ProductIds = new() { 0x05C4, 0x09CC, 0x0BA0 };
    private static readonly HashSet<int> DualSenseProductIds = new() { 0x0CE6, 0x0DF2 };

    private enum PadModel { DualShock4, DualSense }

    public event Action<bool>? ConnectionChanged;

    private readonly Thread _thread;
    private volatile bool _running = true;
    private volatile bool _connected;

    // Paylaşılan son okuma: polling thread yazar, ControllerInputService okur.
    // Kilit yerine atomik/Volatile — okuma her turda çok sık yapılır.
    private volatile int _btnBits;  // GamepadButtons bitleri
    private int _stickPacked;       // [LX:16][LY:16] işaretli
    private int _stick2Packed;      // [RX:16][RY:16] işaretli
    private volatile int _triggers; // [LT:8][RT:8]
    private volatile bool _guide;   // PS butonu

    public PlayStationReader()
    {
        _thread = new Thread(Loop) { IsBackground = true, Name = "PadShell.PSReader" };
    }

    public void Start() => _thread.Start();

    /// <summary>ControllerInputService her polling turunda çağırır; kilit gerektirmez.</summary>
    public PadReading GetReading()
    {
        if (!_connected) return default;

        int stick = Volatile.Read(ref _stickPacked);
        int stick2 = Volatile.Read(ref _stick2Packed);
        int trig = _triggers;

        return new PadReading(
            true,
            (GamepadButtons)_btnBits,
            (short)(stick >> 16), (short)(stick & 0xFFFF),
            (short)(stick2 >> 16), (short)(stick2 & 0xFFFF),
            (byte)(trig >> 8), (byte)(trig & 0xFF),
            _guide);
    }

    private void Loop()
    {
        while (_running)
        {
            HidDevice? device = FindController(out PadModel model);
            if (device == null)
            {
                Thread.Sleep(1500); // kol yok — arada bir yeniden ara
                continue;
            }

            // PAYLAŞIMLI aç: oyun aynı kolu aynı anda okuyabilsin
            var options = new OpenConfiguration();
            options.SetOption(OpenOption.Exclusive, false);

            if (!device.TryOpen(options, out HidStream? stream))
            {
                Thread.Sleep(1500);
                continue;
            }

            SetConnected(true);
            using (stream)
            {
                stream.ReadTimeout = 500; // kısa timeout → kapanışta thread çabuk çıkar
                var buffer = new byte[Math.Max(64, device.GetMaxInputReportLength())];

                while (_running)
                {
                    int read;
                    try
                    {
                        read = stream.Read(buffer);
                    }
                    catch
                    {
                        break; // kol koptu / zaman aşımı → yeniden keşfe dön
                    }

                    if (read > 0) Parse(model, buffer, read);
                }
            }

            SetConnected(false);
        }
    }

    private static HidDevice? FindController(out PadModel model)
    {
        model = PadModel.DualShock4;
        try
        {
            foreach (HidDevice dev in DeviceList.Local.GetHidDevices())
            {
                if (dev.VendorID != SonyVendorId) continue;

                if (DualSenseProductIds.Contains(dev.ProductID))
                {
                    model = PadModel.DualSense;
                    return dev;
                }
                if (Ds4ProductIds.Contains(dev.ProductID))
                {
                    model = PadModel.DualShock4;
                    return dev;
                }
            }
        }
        catch
        {
            // cihaz listesi okunamadı — bir sonraki turda yeniden dene
        }
        return null;
    }

    /// <summary>
    /// Ham HID raporunu ayrıştırır. Rapor kimliği USB/Bluetooth'u, model ise
    /// alan yerleşimini belirler. Bilinmeyen rapor kimlikleri (pil/ses gibi
    /// giriş dışı raporlar) sessizce atlanır.
    /// </summary>
    private void Parse(PadModel model, byte[] b, int len)
    {
        byte reportId = b[0];
        int baseIndex;     // sol stick X'in indeksi
        int buttonsIndex;  // ilk buton baytının indeksi (dpad+face)
        int triggerIndex;  // L2 analog baytının indeksi

        if (model == PadModel.DualShock4)
        {
            if (reportId == 0x01) { baseIndex = 1; buttonsIndex = 5; triggerIndex = 8; }       // USB
            else if (reportId == 0x11) { baseIndex = 3; buttonsIndex = 7; triggerIndex = 10; } // Bluetooth
            else return;
        }
        else // DualSense
        {
            if (reportId == 0x01) { baseIndex = 1; buttonsIndex = 8; triggerIndex = 5; }        // USB
            else if (reportId == 0x31) { baseIndex = 2; buttonsIndex = 9; triggerIndex = 6; }   // Bluetooth
            else return;
        }

        // Yeterli veri gelmediyse bozuk okuma — atla
        if (len <= buttonsIndex + 2 || len <= triggerIndex + 1) return;

        byte lx = b[baseIndex];
        byte ly = b[baseIndex + 1];
        byte rx = b[baseIndex + 2];
        byte ry = b[baseIndex + 3];

        byte face = b[buttonsIndex];
        byte b2 = b[buttonsIndex + 1];
        byte b3 = b[buttonsIndex + 2];
        byte lt = b[triggerIndex];
        byte rt = b[triggerIndex + 1];

        var buttons = GamepadButtons.None;

        // Yüz tuşları (bit4-7) — PlayStation → Xbox düzeni
        if ((face & 0x10) != 0) buttons |= GamepadButtons.X; // Square
        if ((face & 0x20) != 0) buttons |= GamepadButtons.A; // Cross
        if ((face & 0x40) != 0) buttons |= GamepadButtons.B; // Circle
        if ((face & 0x80) != 0) buttons |= GamepadButtons.Y; // Triangle

        // D-pad (bit0-3 = hat yönü, 8 = boşta)
        switch (face & 0x0F)
        {
            case 0: buttons |= GamepadButtons.DPadUp; break;
            case 1: buttons |= GamepadButtons.DPadUp | GamepadButtons.DPadRight; break;
            case 2: buttons |= GamepadButtons.DPadRight; break;
            case 3: buttons |= GamepadButtons.DPadRight | GamepadButtons.DPadDown; break;
            case 4: buttons |= GamepadButtons.DPadDown; break;
            case 5: buttons |= GamepadButtons.DPadDown | GamepadButtons.DPadLeft; break;
            case 6: buttons |= GamepadButtons.DPadLeft; break;
            case 7: buttons |= GamepadButtons.DPadLeft | GamepadButtons.DPadUp; break;
        }

        // Omuz/tetik/menü tuşları
        if ((b2 & 0x01) != 0) buttons |= GamepadButtons.LeftShoulder;   // L1
        if ((b2 & 0x02) != 0) buttons |= GamepadButtons.RightShoulder;  // R1
        if ((b2 & 0x10) != 0) buttons |= GamepadButtons.Back;           // Share / Create
        if ((b2 & 0x20) != 0) buttons |= GamepadButtons.Start;          // Options
        if ((b2 & 0x40) != 0) buttons |= GamepadButtons.LeftThumb;      // L3
        if ((b2 & 0x80) != 0) buttons |= GamepadButtons.RightThumb;     // R3
        _guide = (b3 & 0x01) != 0; // PS butonu (b3 bit1 = touchpad, kullanılmıyor)

        // Stick'leri XInput short aralığına çevir (128 = merkez).
        // Y ekseni ters: PS'de aşağı = büyük değer, XInput'ta yukarı = pozitif.
        short sLX = (short)Math.Clamp((lx - 128) * 258, short.MinValue, short.MaxValue);
        short sLY = (short)Math.Clamp((128 - ly) * 258, short.MinValue, short.MaxValue);
        short sRX = (short)Math.Clamp((rx - 128) * 258, short.MinValue, short.MaxValue);
        short sRY = (short)Math.Clamp((128 - ry) * 258, short.MinValue, short.MaxValue);

        // Paylaşılan alanlara atomik yaz
        _btnBits = (int)buttons;
        Volatile.Write(ref _stickPacked, (sLX << 16) | (ushort)sLY);
        Volatile.Write(ref _stick2Packed, (sRX << 16) | (ushort)sRY);
        _triggers = (lt << 8) | rt;
    }

    private void SetConnected(bool value)
    {
        if (_connected == value) return;
        _connected = value;
        if (!value)
        {
            _btnBits = 0;
            Volatile.Write(ref _stickPacked, 0);
            Volatile.Write(ref _stick2Packed, 0);
            _triggers = 0;
            _guide = false;
        }
        ConnectionChanged?.Invoke(value);
    }

    public void Dispose()
    {
        _running = false;
        if (_thread.IsAlive) _thread.Join(200); // background thread; kısa bekle, kalanı OS toplar
    }
}
