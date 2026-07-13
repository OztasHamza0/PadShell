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
/// Kolun hareket sensörleri (HAM değerler). Ölçekler ölçüldü (bkz. SteeringService):
/// gyro 16.384 LSB = 1 °/s (±2000 °/s tam skala), ivmeölçer 8192 LSB = 1 g.
/// (Linux sürücüsündeki 1024, FABRİKA KALİBRASYONLU veriler içindir — ham rapor için değil.)
/// Gyro = açısal HIZ (°/s), ivmeölçer = yerçekimi yönü (mutlak açı için).
/// </summary>
public readonly record struct ImuReading(
    bool Valid, short GyroX, short GyroY, short GyroZ, short AccelX, short AccelY, short AccelZ);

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
    private volatile bool _touchpad;// Touchpad tıklaması

    /// <summary>Touchpad'e basılı mı. Oyuna aktarılmaz — direksiyonu ortalamak için kullanılır.</summary>
    public bool TouchpadClick => _touchpad;
    private long _gyroPacked;       // [gz:16][gy:16][gx:16] işaretli
    private long _accelPacked;      // [az:16][ay:16][ax:16] işaretli
    private volatile bool _hasImu;  // rapor IMU alanlarını içeriyor mu

    // ---- Titreşim çıkışı ----
    // Okuma thread'i akışı açar; titreşimi BAŞKA bir thread (direksiyon döngüsü) yazar.
    private HidStream? _stream;
    private volatile bool _bluetooth;   // rapor kimliğinden belirlenir (0x11 / 0x31 = BT)
    private volatile int _maxOut = 78;  // cihazın bildirdiği çıkış raporu uzunluğu
    private readonly object _writeLock = new();
    private byte _lastWeak, _lastStrong;
    private long _lastRumbleMs;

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

    /// <summary>Hareket sensörlerinin son okuması (direksiyon motoru için).</summary>
    public ImuReading GetImu()
    {
        if (!_connected || !_hasImu) return default;

        long g = Volatile.Read(ref _gyroPacked);
        long a = Volatile.Read(ref _accelPacked);

        return new ImuReading(
            true,
            (short)g, (short)(g >> 16), (short)(g >> 32),
            (short)a, (short)(a >> 16), (short)(a >> 32));
    }

    /// <summary>
    /// Kolun titreşim motorlarını sürer. weak = küçük/hızlı motor (ince cızırtı),
    /// strong = büyük/yavaş motor (tok gümbürtü).
    ///
    /// DİKKAT — bu motorlar direksiyonu MERKEZE İTEMEZ. ERM (eksantrik dönen kütle)
    /// motorlarıdır: merkezden kaçık bir ağırlığı döndürürler, ürettikleri kuvvet DÖNEN
    /// bir vektördür ve bir turda ortalaması TAM SIFIRDIR. Sürekli yönlü tork üretemezler.
    /// (Ölçek: hızlanma tepki torku ~1 mN·m; kolu çevirmek için gereken ~0.1-0.5 N·m —
    /// yaklaşık 300 kat küçük, üstelik yavaşlarken ters yöne dönüp toplamda sıfırlanıyor.)
    /// Titreşim burada merkezi HİSSETTİRMEK için kullanılır, itmek için değil.
    ///
    /// USB'de çıkış raporu 0x05, Bluetooth'ta 0x11 + sonuna CRC32 gerekir.
    /// </summary>
    public void SetRumble(byte weak, byte strong)
    {
        HidStream? s = _stream;
        if (s == null || !_connected) return;

        // Değişmediyse yazma (BT bant genişliğini boğmayalım), ama arada bir tazele
        long now = Environment.TickCount64;
        bool same = weak == _lastWeak && strong == _lastStrong;
        if (same && now - _lastRumbleMs < 250) return;
        if (!same && now - _lastRumbleMs < 8) return; // en fazla ~125 Hz

        lock (_writeLock)
        {
            try
            {
                byte[] buf;
                if (_bluetooth)
                {
                    buf = new byte[_maxOut];
                    buf[0] = 0x11;
                    buf[1] = 0xC0; // poll rate
                    buf[2] = 0x20;
                    buf[3] = 0xF3; // titreşim + ışık çubuğu etkin
                    buf[4] = 0x04;
                    buf[5] = 0x00;
                    buf[6] = weak;   // küçük motor (sağ)
                    buf[7] = strong; // büyük motor (sol)
                    buf[8] = 0x00;   // R
                    buf[9] = 0x20;   // G
                    buf[10] = 0x40;  // B (hafif mavi)

                    // CRC32: 0xA2 (BT output report öneki) + buf[0..73] üzerinden
                    uint crc = Crc32(0xA2, buf, 0, 74);
                    buf[74] = (byte)(crc & 0xFF);
                    buf[75] = (byte)((crc >> 8) & 0xFF);
                    buf[76] = (byte)((crc >> 16) & 0xFF);
                    buf[77] = (byte)((crc >> 24) & 0xFF);
                }
                else
                {
                    buf = new byte[_maxOut];
                    buf[0] = 0x05;
                    buf[1] = 0xF7; // titreşim + ışık çubuğu etkin
                    buf[2] = 0x04;
                    buf[3] = 0x00;
                    buf[4] = weak;
                    buf[5] = strong;
                    buf[6] = 0x00;
                    buf[7] = 0x20;
                    buf[8] = 0x40;
                }

                s.Write(buf);
                _lastWeak = weak;
                _lastStrong = strong;
                _lastRumbleMs = now;
            }
            catch
            {
                // kol koptu / yazma başarısız — okuma döngüsü zaten yeniden bağlanacak
            }
        }
    }

    /// <summary>DS4'ün Bluetooth çıkış raporu için CRC-32 (IEEE, yansımalı).</summary>
    private static uint Crc32(byte prefix, byte[] data, int offset, int count)
    {
        uint crc = 0xFFFFFFFF;
        crc = Crc32Step(crc, prefix);
        for (int i = 0; i < count; i++)
            crc = Crc32Step(crc, data[offset + i]);
        return ~crc;
    }

    private static uint Crc32Step(uint crc, byte b)
    {
        crc ^= b;
        for (int k = 0; k < 8; k++)
            crc = (crc >> 1) ^ (0xEDB88320u & (uint)(-(int)(crc & 1)));
        return crc;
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
                // Windows HID, çıkış tamponunun cihazın bildirdiği tam uzunlukta olmasını bekler.
                _maxOut = Math.Max(78, device.GetMaxOutputReportLength());
                _stream = stream;         // titreşim yazımı başka thread'den bu akışı kullanır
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

            _stream = null;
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
        int gyroIndex;     // gyro X'in indeksi (3 × int16 LE)
        int accelIndex;    // ivmeölçer X'in indeksi (3 × int16 LE)

        if (model == PadModel.DualShock4)
        {
            // USB: gyro@13, accel@19. Bluetooth raporunda yük 2 bayt kaymıştır.
            if (reportId == 0x01) { baseIndex = 1; buttonsIndex = 5; triggerIndex = 8; gyroIndex = 13; accelIndex = 19; _bluetooth = false; }
            else if (reportId == 0x11) { baseIndex = 3; buttonsIndex = 7; triggerIndex = 10; gyroIndex = 15; accelIndex = 21; _bluetooth = true; }
            else return;
        }
        else // DualSense
        {
            // USB: gyro@16, accel@22. Bluetooth raporunda yük 1 bayt kaymıştır.
            if (reportId == 0x01) { baseIndex = 1; buttonsIndex = 8; triggerIndex = 5; gyroIndex = 16; accelIndex = 22; _bluetooth = false; }
            else if (reportId == 0x31) { baseIndex = 2; buttonsIndex = 9; triggerIndex = 6; gyroIndex = 17; accelIndex = 23; _bluetooth = true; }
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
        _guide = (b3 & 0x01) != 0;    // PS butonu
        _touchpad = (b3 & 0x02) != 0; // Touchpad tıklaması — X360'ta karşılığı yok, oyuna
                                      // gitmez; bu yüzden "direksiyonu ortala" için serbest.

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

        // Hareket sensörleri (direksiyon motoru). Kısa raporlarda bulunmaz — atla.
        if (len >= accelIndex + 6)
        {
            short gx = BitConverter.ToInt16(b, gyroIndex);
            short gy = BitConverter.ToInt16(b, gyroIndex + 2);
            short gz = BitConverter.ToInt16(b, gyroIndex + 4);
            short ax = BitConverter.ToInt16(b, accelIndex);
            short ay = BitConverter.ToInt16(b, accelIndex + 2);
            short az = BitConverter.ToInt16(b, accelIndex + 4);

            Volatile.Write(ref _gyroPacked,
                (ushort)gx | ((long)(ushort)gy << 16) | ((long)(ushort)gz << 32));
            Volatile.Write(ref _accelPacked,
                (ushort)ax | ((long)(ushort)ay << 16) | ((long)(ushort)az << 32));
            _hasImu = true;
        }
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
            Volatile.Write(ref _gyroPacked, 0);
            Volatile.Write(ref _accelPacked, 0);
            _triggers = 0;
            _guide = false;
            _touchpad = false;
            _hasImu = false;
        }
        ConnectionChanged?.Invoke(value);
    }

    public void Dispose()
    {
        _running = false;
        if (_thread.IsAlive) _thread.Join(200); // background thread; kısa bekle, kalanı OS toplar
    }
}
