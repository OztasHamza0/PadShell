namespace PadShell.Services;

/// <summary>Elle seçilen direksiyon ekseni (eksen kalibrasyonu yapılmadıysa kullanılır).</summary>
public enum WheelAxis { X, Y, Z }

/// <summary>
/// Rehberli kalibrasyonun adımları. Her adım kendi ölçütü sağlanınca KENDİLİĞİNDEN ilerler;
/// kullanıcı tıklamaz, sadece söyleneni yapar. Kötü veri sessizce kabul edilmez — reddedilir.
/// </summary>
public enum CalStep
{
    None,
    Rest,       // 1) kolu bırak, dokunma        → gyro sıfır kayması (bias)
    Sweep,      // 2) direksiyon gibi sağa↔sola  → DÖNÜŞ EKSENİ (gyro'dan, kalite kontrollü)
    Center,     // 3) düz tut, sabit             → sıfır noktası
    FullRight,  // 4) sağa sonuna kadar çevir, tut → YÖN + TAM KİLİT AÇISI
    Done,
    Failed
}

/// <summary>
/// Kolun IMU'sundan DİREKSİYON AÇISI üretir. Tam yönelim (quaternion) + swing-twist.
///
/// ═══ NEDEN BÖYLE ═══
///
/// 1) HAZIR ARAÇLARDA DİREKSİYON NEDEN ORTALANIR
///    Gyro açısal HIZ verir (°/s), açı değil. Hızı doğrudan stick'e basan araçlarda kolu
///    sabit tutunca hız = 0 olur → stick merkeze döner → araba düzlenir. Burada MUTLAK açı.
///
/// 2) NEDEN SADECE İVMEÖLÇER YETMEZ  (kolu öne eğince direksiyonun sapması bundandı)
///    İvmeölçer yerçekiminin YÖNÜNÜ verir: bir birim vektör = 2 serbestlik derecesi.
///    Ama yönelim 3 serbestlik derecesidir. Direksiyon çevirmek de kolu öne eğmek de
///    yerçekimini oynatır; ivmeölçer bunları AYIRAMAZ. Ölçüldü: φ=30° çevrilmişken θ=70°
///    öne eğmek açıyı ~30° kaydırıyordu. Eksik olan 3. serbestlik derecesini GYRO verir.
///    Ayrıca kol düz yatınca yerçekimi o eksende hiç bilgi vermez → açı donardı; gyro
///    dönüşü oradan da taşır.
///
/// 3) GYRO ÖLÇEĞİ  —  ÖLÇÜLDÜ, TAHMİN EDİLMEDİ
///    Ham DS4 gyro'su 16.384 LSB = 1 °/s (±2000 °/s tam skala, 16-bit). Linux sürücüsündeki
///    "1024" değeri FABRİKA KALİBRASYONU UYGULANMIŞ veriler içindir; ham rapor için 62 kat
///    yanlış. 20 sn'lik gerçek kayıttan en küçük karelerle çözüldü ve doğrulandı: bu ölçekle
///    gyro, ivmeölçerin gördüğü yerçekimini 2 sn boyunca 3° hatayla takip ediyor
///    (yanlış ölçekle 30°). Gyro eksenleri ivmeölçerinkiyle AYNI — permütasyon/işaret yok.
///
/// 4) SWING-TWIST  —  ASIL HÜNER
///    Referansa göre bağıl dönüş q_rel, direksiyon ekseni u etrafında ikiye ayrılır:
///      • TWIST : u etrafındaki dönüş   → DİREKSİYON budur
///      • SWING : u'ya dik dönüş        → kolu öne/arkaya eğmen, yana yatırman → ATILIR
///    Böylece kolu istediğin kadar eğ, direksiyon kılını kıpırdatmaz.
///
/// 5) EKSEN (u) VARSAYILMAZ, ÖLÇÜLÜR — VE GYRO'DAN ÖLÇÜLÜR
///    Gyro'nun ölçtüğü açısal hız vektörü ω, TANIM GEREĞİ dönüş ekseni boyunca bakar.
///    Yani ekseni DOĞRUDAN verir. Kolu sağa-sola süpürürken toplanan ω vektörlerinin
///    ikinci moment matrisinin (E[ωωᵀ]) EN BÜYÜK özvektörü = u.
///    (Ortalama ÇIKARILMAZ: sağa süpürürken ω = +u, sola süpürürken ω = −u yönündedir,
///     ortalama ≈ 0'dır. Doğru olan, orijinden geçen ekseni bulmaktır.)
///
///    ÖNCEDEN yerçekiminin çizdiği düzlemin normali kullanılıyordu — DOLAYLI bir yöntem ve
///    kullanıcı süpürürken biraz da eğerse KİRLENİR. Ölçüldü: öyle bulunan bir eksen kolun
///    X ekseninden (burun kaldırma ekseni) 90° yerine 73.5° uzaktaydı → burnu 30° kaldırmak
///    direksiyonu 7.5° kaydırıyordu. Gyro'dan ölçülen eksen 87.2° çıktı → sızıntı %5.
///
///    "Dominance" (en büyük özdeğer / toplam) süpürmenin ne kadar tek eksenli olduğunu söyler;
///    düşükse kalibrasyon reddedilir (kullanıcı düzgün süpürmemiştir).
///
/// 6) ZUPT — KOL MASADA DURURKEN AÇININ KENDİ KENDİNE KAYMASININ SEBEBİ
///    Gyro hareketsizken bile sıfır okumaz; bir SIFIR KAYMASI (bias) vardır. Ölçüldü:
///    ~1 °/s. İntegre edilince sabit bir sürüklenme olur (0.72 °/s → 20 sn'de 14°).
///    Mahony'nin Ki terimi bunu KURTARAMAZ: ivmeölçer yalnızca yerçekimini görür, dolayısıyla
///    YERÇEKİMİ EKSENİ ETRAFINDAKİ dönüş (yaw) ona GÖRÜNMEZ ve o bias asla düzeltilmez.
///    Kol düz yatarken direksiyon ekseni tam o görünmez yöne bakar → bias doğrudan açıya sızar.
///    Çözüm: kol DÖNMÜYORKEN gyro'nun okuduğu şey tanım gereği kendi bias'ıdır → ölç ve çıkar.
///    Bu, görünmez bileşen dahil ÜÇÜNÜ birden siler. Bonus: direksiyonu sabit tuttuğunda da
///    (viraj, düzlük) kol dönmüyordur → bias yarış boyunca kendini tazeler.
///
/// 7) YERÇEKİMİ KİLİDİ — "SIFIR NOKTASI NEDEN KAYIP KALIYORDU"
///    (1)–(6) hepsi doğru çalışsa bile sistem hâlâ ÖLÜ HESAP'tır: sıfır noktası kalibrasyonda
///    BİR KEZ konur, sonra açı yalnızca gyro'dan integre edilir. Gyro'nun ÖLÇEK hatası (~%1–3)
///    her büyük dönüşte birkaç derece bırakır ve bunu düzeltecek hiçbir referans YOKTUR.
///    Kolu masaya koyup kaldırmak gibi büyük bir manevra 2–3° ekler; birkaç döngüde 5–10° olur
///    ve ASLA geri gelmez. Ölçüldü: gerçek kayda 8° hata enjekte edildi → bugünkü kod 20 sn
///    sonra hâlâ +5.7° gösteriyordu.
///
///    ÇÖZÜM — bir DEĞİŞMEZ (invariant) kullan:
///      Kol SADECE direksiyon ekseni u etrafında dönüyorsa, yerçekiminin u üzerindeki
///      izdüşümü  g·u  HİÇ DEĞİŞMEZ. Sadece u'ya DİK bileşen, tam da direksiyon açısı kadar
///      döner. Yani o dik bileşenin referanstan (merkez duruşu) itibaren döndüğü açı =
///      DİREKSİYON AÇISININ MUTLAK, SÜRÜKLENMEYEN ÖLÇÜMÜ.
///
///      • |g·u − g_ref·u| küçükse hareket saf direksiyondur → yerçekimine GÜVEN, açıyı
///        yavaşça (0.8/s) oraya çek. Birikmiş hata birkaç saniyede erir.
///      • Büyükse hareket saf değildir (kolu eğdin, savurdun, masaya koydun) → yerçekimi
///        ölçümü kirlidir → düzeltmeyi KAPAT, gyro devam etsin.
///
///    Kapı ~5°'lik eğmede kapanır, yani (4)'teki eğme bağışıklığı bozulmaz. Doğrulandı:
///    enjekte edilen 8° hata tamamen silindi (+5.7° → −2.42°; bağımsız gerçek değer −2.49°),
///    tam sağdaki açı ise bozulmadı (−80.7° → −81.3°) çünkü orada kapı zaten kapalıydı.
///
///    Eksen dikeye çok yakınsa (kolu masaya düz koyup çevirmek gibi) u'ya dik yerçekimi
///    bileşeni kaybolur; o durumda ölçüm imkânsızdır ve düzeltme kendiliğinden devre dışı
///    kalır — eski davranışa güvenli şekilde döner.
/// </summary>
public sealed class SteeringService
{
    // ---- ÖLÇÜLMÜŞ sensör sabitleri (bkz. yukarıdaki 3) ----
    private const double GyroLsbPerDegSec = 16.384; // ham → °/s
    private const double AccelScale = 1.0 / 8192.0; // ham → g

    // Mahony tümleyici filtre kazancı: ivmeölçer yönelimi düzeltir.
    private const double Kp = 2.0;

    /// <summary>
    /// Mahony'nin integral (bias) terimi. Bias'ın asıl işini ZUPT yapar (bkz. 6); bu terim
    /// yalnızca kalan küçük hatayı toplar. Ölçüldü: gerçek kayıtta en fazla 0.05 °/s'e çıkıyor,
    /// yani ZUPT ile kavga etmiyor. Ayarlanabilir bırakıldı çünkü sürüklenme teşhislerinde
    /// bu terimi sıfırlayıp etkisini izole etmek gerekiyor.
    /// </summary>
    public double Ki { get; set; } = 0.02;

    // ZUPT (zero-rate update) eşikleri — bkz. aşağıdaki (6)
    private const double StillDegSec = 4.0;   // bunun altında kol "dönmüyor" sayılır
    private const int StillSamplesForReady = 100;

    // Yerçekimi kilidi — bkz. (7). Değerler gerçek kayıtla optimize edildi.
    private const double GravityGate = 0.08;    // |g·u − g_ref·u| toleransı (~5° eğme)
    private const double MinPerpGravity = 0.30; // u'ya dik yerçekimi bu kadar yoksa ölçüm imkânsız

    private const double Deg = 180.0 / Math.PI;
    private const double Rad = Math.PI / 180.0;

    // ---- Ayarlar (profilden gelir) ----
    public WheelAxis Axis { get; set; } = WheelAxis.Z;
    public bool Invert { get; set; }
    public double LockDegrees { get; set; } = 90;
    public double DeadzoneDegrees { get; set; } = 2;
    public double Expo { get; set; } = 0.3;
    public double AntiDeadzone { get; set; } = 0.10;

    /// <summary>Çıkış açısına uygulanan yumuşatma (0 = yok, 1 = çok).</summary>
    public double Smoothing { get; set; } = 0.4;

    /// <summary>
    /// Yerçekimi kilidi (bkz. sınıf açıklaması 7): sıfır noktasının kaymasını engeller.
    /// Saniyede ne kadar hızlı düzeltileceği. 0 = kapalı. 0.8 ölçülerek seçildi:
    /// birikmiş hatayı birkaç saniyede siler, çevirirken açıyı bozmaz.
    /// </summary>
    public double GravityLockGain { get; set; } = 0.8;

    // ---- Çıktılar ----
    public double AngleDeg { get; private set; }   // sürekli twist (sıfır referanslı)
    public double SteerDeg { get; private set; }   // Invert uygulanmış
    public double Output { get; private set; }     // -1..1
    public bool HasSignal { get; private set; }

    // ---- Teşhis ----
    /// <summary>Direksiyon eksenine DİK sapma (kolu öne eğmen) — artık çıkışa yansımaz.</summary>
    public double SwingDeg { get; private set; }
    public bool AccelCorrecting { get; private set; }

    /// <summary>Yerçekiminin verdiği MUTLAK açı (sürüklenmez). NaN = şu an ölçülemiyor.</summary>
    public double GravityAngleDeg { get; private set; } = double.NaN;

    /// <summary>Yerçekimi kilidi şu an tutuyor mu (hareket saf direksiyon mu).</summary>
    public bool GravityLocked { get; private set; }

    /// <summary>Kilit neden tutmuyor — teşhis. Boşsa tutuyor.</summary>
    public string GravityLockWhy { get; private set; } = "";
    public double GyroDegPerSec { get; private set; }
    public bool WheelCalibrating => Step is CalStep.Rest or CalStep.Sweep or CalStep.Center or CalStep.FullRight;
    public bool WheelCalibrated { get; private set; }
    public string WheelAxisText { get; private set; } = "not calibrated";

    public event Action? AxisCalibrated;

    // ---- Yönelim durumu (quaternion: gövde → dünya) ----
    private double _qw = 1, _qx, _qy, _qz;
    private double _bx, _by, _bz;      // Mahony integral düzeltmesi (rad/s)
    private bool _oriInit;

    // ---- ZUPT: gyro sıfır kayması (HAM LSB biriminde) ----
    private double _gbx, _gby, _gbz;
    private int _restCount;
    private bool _biasReady;
    public bool GyroBiasReady => _biasReady;
    public bool PadStill { get; private set; }
    public double GyroBiasDegSec { get; private set; }

    /// <summary>Mahony integral teriminin büyüklüğü (°/s) — teşhis. Bkz. Ki sabiti.</summary>
    public double MahonyIntegralDegSec =>
        Math.Sqrt(_bx * _bx + _by * _by + _bz * _bz) * Deg;

    // Referans yönelim (Recenter ile alınır)
    private double _rw = 1, _rx, _ry, _rz;

    // Yerçekimi kilidi: merkez duruşundaki yerçekimi yönü (gövde çerçevesi, birim) + en son okunan
    private double _grx, _gry, _grz;
    private bool _hasGref;
    private double _lgx, _lgy, _lgz;   // son normalize edilmiş ivme
    private bool _hasLastG;

    private double _twistPrev;
    private double _twistCont;
    private bool _twistInit;
    private double _smoothed;

    private long _lastTicks;

    // ---- Ölçülmüş direksiyon ekseni (gövde çerçevesinde) ----
    private double _ux, _uy = 1, _uz;

    // ---- Rehberli kalibrasyon ----
    private CalStep _step = CalStep.None;
    private double _stepGood;     // adımın koşulunun kesintisiz sağlandığı süre (sn)
    private double _stepElapsed;  // adım başladığından beri geçen süre (zaman aşımı için)
    private double _sweepTurnTime;
    private readonly List<double[]> _sweep = new();

    public CalStep Step { get; private set; } = CalStep.None;
    public double StepProgress { get; private set; }   // 0..1
    public double SweepQuality { get; private set; }   // "dominance": süpürme ne kadar tek eksenli
    public string FailReason { get; private set; } = "";

    /// <summary>Kalibrasyonun bulduğu yön (sağa çevirince çıkış pozitif olsun diye).</summary>
    public bool SuggestInvert { get; private set; }

    /// <summary>Kalibrasyonun ölçtüğü tam kilit açısı (kullanıcının rahatça çevirebildiği kadar).</summary>
    public double SuggestedLockDeg { get; private set; }

    public event Action? CalibrationDone;

    private readonly object _lock = new();

    /// <summary>Rehberli kalibrasyonu baştan başlatır (bias dahil her şeyi yeniden ölçer).</summary>
    public void StartCalibration()
    {
        lock (_lock)
        {
            _step = Step = CalStep.Rest;
            _stepGood = _stepElapsed = _sweepTurnTime = 0;
            _sweep.Clear();
            StepProgress = 0;
            SweepQuality = 0;
            FailReason = "";
            WheelCalibrated = false;
            WheelAxisText = "calibrating…";
            // Bias'ı da sıfırdan öğren
            _gbx = _gby = _gbz = 0;
            _biasReady = false;
            _restCount = 0;
        }
    }

    public void CancelCalibration()
    {
        lock (_lock)
        {
            _step = Step = CalStep.None;
            StepProgress = 0;
            SweepQuality = 0;
        }
    }

    public (double X, double Y, double Z) AxisVector => (_ux, _uy, _uz);

    public void SetAxis(double x, double y, double z)
    {
        lock (_lock)
        {
            double n = Math.Sqrt(x * x + y * y + z * z);
            if (n < 1e-6) return;
            _ux = x / n; _uy = y / n; _uz = z / n;
            WheelCalibrated = true;
            WheelAxisText = $"axis ({_ux:0.00}, {_uy:0.00}, {_uz:0.00}) [saved]";
            CaptureReference(); // yerçekimi referansı da eksene bağlıdır → tazele
        }
    }

    /// <summary>Şu anki yönelimi "düz" kabul eder.</summary>
    public void Recenter()
    {
        lock (_lock) CaptureReference();
    }

    /// <summary>
    /// Sıfır noktasını şu anki duruştan alır: hem yönelim (swing-twist için) hem de
    /// YERÇEKİMİ YÖNÜ (yerçekimi kilidinin mutlak referansı — bkz. (7)).
    /// </summary>
    private void CaptureReference()
    {
        _rw = _qw; _rx = _qx; _ry = _qy; _rz = _qz;
        if (_hasLastG)
        {
            _grx = _lgx; _gry = _lgy; _grz = _lgz;
            _hasGref = true;
        }
        ResetTwist();
    }

    public void Reset()
    {
        lock (_lock)
        {
            _oriInit = false;
            _lastTicks = 0;
            HasSignal = false;
            Output = 0;
            SteerDeg = 0;
            ResetTwist();
        }
    }

    private void ResetTwist()
    {
        _twistInit = false;
        _twistCont = 0;
        _smoothed = 0;
        AngleDeg = 0;
    }

    /// <param name="dtSeconds">
    /// Örnekler arası süre. 0 (varsayılan) = saatten ölç — canlı çalışmada budur.
    /// Kaydedilmiş bir akışı yeniden oynatırken (çevrimdışı doğrulama) kayıttaki gerçek
    /// zaman damgası verilir; yoksa duvar saati kullanılır ve integrasyon anlamsız çıkar.
    /// </param>
    public void Update(in ImuReading imu, double dtSeconds = 0)
    {
        lock (_lock) UpdateCore(imu, dtSeconds);
    }

    private void UpdateCore(in ImuReading imu, double dtOverride)
    {
        if (!imu.Valid)
        {
            HasSignal = false;
            _oriInit = false;
            _lastTicks = 0;
            Output = 0;
            return;
        }
        HasSignal = true;

        double dt;
        if (dtOverride > 0)
        {
            dt = dtOverride;
        }
        else
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            dt = _lastTicks == 0 ? 0 : (now - _lastTicks) / (double)System.Diagnostics.Stopwatch.Frequency;
            _lastTicks = now;
        }
        if (dt <= 0 || dt > 0.1) dt = 0.005;

        double ax = imu.AccelX * AccelScale;
        double ay = imu.AccelY * AccelScale;
        double az = imu.AccelZ * AccelScale;
        double amag = Math.Sqrt(ax * ax + ay * ay + az * az);
        bool gravityOk = amag > 0.7 && amag < 1.3; // saf yerçekimine yakın → düzeltme güvenli

        if (amag > 1e-6)
        {
            _lgx = ax / amag; _lgy = ay / amag; _lgz = az / amag;
            _hasLastG = true;
        }

        // ---- ZUPT: kol dönmüyorsa, gyro'nun okuduğu şey KENDİ BIAS'IDIR → ölç ve çıkar ----
        double dgx = imu.GyroX - _gbx;
        double dgy = imu.GyroY - _gby;
        double dgz = imu.GyroZ - _gbz;
        double rateDegSec = Math.Sqrt(dgx * dgx + dgy * dgy + dgz * dgz) / GyroLsbPerDegSec;

        // İvmeölçerin mutlak ölçeği tam 1 g değil (DS4'te ~0.94 g ölçüldü) — bu yüzden
        // "sabit mi" kararı esas olarak GYRO'ya bakar, ivme sadece savrulmayı eler.
        PadStill = rateDegSec < StillDegSec && amag > 0.75 && amag < 1.25;
        if (PadStill)
        {
            _restCount++;
            double kb = _biasReady ? 0.003 : 0.05; // ilk oturtma hızlı, sonra yavaş takip
            _gbx += (imu.GyroX - _gbx) * kb;
            _gby += (imu.GyroY - _gby) * kb;
            _gbz += (imu.GyroZ - _gbz) * kb;
            if (_restCount > StillSamplesForReady) _biasReady = true;
        }
        else
        {
            _restCount = 0;
        }
        GyroBiasDegSec = Math.Sqrt(_gbx * _gbx + _gby * _gby + _gbz * _gbz) / GyroLsbPerDegSec;

        // Gyro → rad/s (ölçülmüş ölçek 16.384 LSB/(°/s), bias çıkarılmış)
        double wx = (imu.GyroX - _gbx) / GyroLsbPerDegSec * Rad;
        double wy = (imu.GyroY - _gby) / GyroLsbPerDegSec * Rad;
        double wz = (imu.GyroZ - _gbz) / GyroLsbPerDegSec * Rad;

        // ---- İlk yönelim: ivmeölçerden kur (yaw keyfi — twist'i etkilemez) ----
        if (!_oriInit)
        {
            if (amag < 1e-6) return;
            InitOrientationFromGravity(ax / amag, ay / amag, az / amag);
            _oriInit = true;
            CaptureReference(); // referans = başlangıç (yerçekimi yönü dahil)
        }


        // ---- MAHONY: gyro entegre et, ivmeölçerle eğimi düzelt ----
        AccelCorrecting = false;
        if (gravityOk)
        {
            double nx = ax / amag, ny = ay / amag, nz = az / amag;

            // Gövde çerçevesinde ÖNGÖRÜLEN yerçekimi yönü = R^T · (0,0,1)
            double vx = 2 * (_qx * _qz - _qw * _qy);
            double vy = 2 * (_qw * _qx + _qy * _qz);
            double vz = _qw * _qw - _qx * _qx - _qy * _qy + _qz * _qz;

            // Hata = ölçülen × öngörülen  (gövde çerçevesinde küçük dönüş)
            double ex = ny * vz - nz * vy;
            double ey = nz * vx - nx * vz;
            double ez = nx * vy - ny * vx;

            _bx += Ki * ex * dt; // integral → gyro sıfır kaymasını söker
            _by += Ki * ey * dt;
            _bz += Ki * ez * dt;

            wx += Kp * ex + _bx;
            wy += Kp * ey + _by;
            wz += Kp * ez + _bz;
            AccelCorrecting = true;
        }
        else
        {
            wx += _bx; wy += _by; wz += _bz;
        }

        // q ← q ⊗ exp(½ ω dt)
        double hx = 0.5 * wx * dt, hy = 0.5 * wy * dt, hz = 0.5 * wz * dt;
        double qw = _qw - _qx * hx - _qy * hy - _qz * hz;
        double qx = _qx + _qw * hx + _qy * hz - _qz * hy;
        double qy = _qy + _qw * hy - _qx * hz + _qz * hx;
        double qz = _qz + _qw * hz + _qx * hy - _qy * hx;
        double qn = Math.Sqrt(qw * qw + qx * qx + qy * qy + qz * qz);
        if (qn < 1e-9) return;
        _qw = qw / qn; _qx = qx / qn; _qy = qy / qn; _qz = qz / qn;

        // ---- SWING-TWIST: referansa göre bağıl dönüşü u etrafında ayır ----
        // q_rel = conj(q_ref) ⊗ q   (referans gövde çerçevesinde ifade edilir; u gövdeye
        // sabit olduğu için referans çerçevesindeki bileşenleri de aynıdır)
        double cw = _rw, cx = -_rx, cy = -_ry, cz = -_rz;
        double rw = cw * _qw - cx * _qx - cy * _qy - cz * _qz;
        double rx = cw * _qx + cx * _qw + cy * _qz - cz * _qy;
        double ry = cw * _qy - cx * _qz + cy * _qw + cz * _qx;
        double rz = cw * _qz + cx * _qy - cy * _qx + cz * _qw;

        // Twist açısı = 2·atan2(v·u, w).  İşaret belirsizliğini (q ≡ -q) kaldır.
        if (rw < 0) { rw = -rw; rx = -rx; ry = -ry; rz = -rz; }
        double dotU = rx * _ux + ry * _uy + rz * _uz;
        double twist = 2.0 * Math.Atan2(dotU, rw) * Deg;   // (-180, 180]

        // Eksene DİK sapma (kolu öne eğmen) — teşhis; çıkışa GİRMEZ
        double perp = Math.Sqrt(Math.Max(0, rx * rx + ry * ry + rz * rz - dotU * dotU));
        SwingDeg = 2.0 * Math.Atan2(perp, rw) * Deg;

        GyroDegPerSec = ((imu.GyroX - _gbx) * _ux + (imu.GyroY - _gby) * _uy
                        + (imu.GyroZ - _gbz) * _uz) / GyroLsbPerDegSec;

        // Sürekli hale getir (180°'yi geçebilsin — gerçek direksiyon gibi)
        if (!_twistInit) { _twistCont = twist; _twistPrev = twist; _twistInit = true; }
        else
        {
            _twistCont += Norm180(twist - _twistPrev);
            _twistPrev = twist;
        }

        // ---- YERÇEKİMİ KİLİDİ: sıfır noktasının kayıp kalmasını engeller (bkz. (7)) ----
        ApplyGravityLock(dt, amag, gravityOk);

        // Hafif yumuşatma (el titremesi)
        double k = 1.0 - Math.Clamp(Smoothing, 0.0, 0.9);
        _smoothed += (_twistCont - _smoothed) * k;
        AngleDeg = _smoothed;

        // Rehberli kalibrasyon (açı hesaplandıktan SONRA — son adım açıyı kullanır)
        if (_step is not (CalStep.None or CalStep.Done or CalStep.Failed))
            RunCalibration(dt, rateDegSec, dgx, dgy, dgz);

        // ---- Çıkış ----
        SteerDeg = Invert ? -AngleDeg : AngleDeg;

        double abs = Math.Abs(SteerDeg);
        double past = abs <= DeadzoneDegrees ? 0 : abs - DeadzoneDegrees;
        double span = Math.Max(1.0, LockDegrees - DeadzoneDegrees);
        double norm = Math.Clamp(past / span, 0, 1) * Math.Sign(SteerDeg);

        if (Expo > 0)
        {
            double a = Math.Abs(norm);
            norm = Math.Sign(norm) * ((1 - Expo) * a + Expo * a * a * a);
        }

        double adz = Math.Clamp(AntiDeadzone, 0.0, 0.9);
        if (adz > 0 && Math.Abs(norm) > 1e-6)
            norm = Math.Sign(norm) * (adz + (1 - adz) * Math.Abs(norm));

        Output = norm;
    }

    /// <summary>
    /// YERÇEKİMİ KİLİDİ (bkz. sınıf açıklaması 7).
    ///
    /// Kol yalnızca u etrafında dönüyorsa yerçekiminin u üzerindeki izdüşümü DEĞİŞMEZ; sadece
    /// u'ya dik bileşen, tam da direksiyon açısı kadar döner. Bu, gyro'dan BAĞIMSIZ, hiç
    /// SÜRÜKLENMEYEN bir açı ölçümüdür — ama yalnızca hareket saf direksiyonken geçerlidir.
    /// O yüzden değişmezin bozulma miktarına bakıp ölçüme güvenip güvenmeyeceğimize karar veririz.
    /// </summary>
    private void ApplyGravityLock(double dt, double amag, bool gravityOk)
    {
        GravityLocked = false;
        GravityAngleDeg = double.NaN;
        GravityLockWhy = "";

        if (GravityLockGain <= 0) { GravityLockWhy = "disabled"; return; }
        if (!_hasGref || !_hasLastG) { GravityLockWhy = "no zero reference yet — press Recenter"; return; }

        // Yerçekiminin u'ya DİK bileşenleri (referans ve şimdiki)
        double dr = _grx * _ux + _gry * _uy + _grz * _uz;   // g_ref · u
        double dn = _lgx * _ux + _lgy * _uy + _lgz * _uz;   // g_now · u

        double prx = _grx - dr * _ux, pry = _gry - dr * _uy, prz = _grz - dr * _uz;
        double pnx = _lgx - dn * _ux, pny = _lgy - dn * _uy, pnz = _lgz - dn * _uz;
        double nr = Math.Sqrt(prx * prx + pry * pry + prz * prz);
        double nn = Math.Sqrt(pnx * pnx + pny * pny + pnz * pnz);

        // Eksen dikeye yakınsa dik bileşen kaybolur → açı yerçekiminden ÖLÇÜLEMEZ
        if (nr < MinPerpGravity)
        {
            GravityLockWhy = $"the ZERO pose has the axis near-vertical ({nr:0.00} g) — recenter while HOLDING the wheel";
            return;
        }
        if (nn < MinPerpGravity)
        {
            GravityLockWhy = $"axis is near-vertical right now ({nn:0.00} g) — angle is unmeasurable in this pose";
            return;
        }

        // Dik bileşenin u etrafında referanstan itibaren döndüğü işaretli açı.
        // Gövde +θ dönerse yerçekimi gövde çerçevesinde −θ döner → işareti çevir.
        double cos = (prx * pnx + pry * pny + prz * pnz) / (nr * nn);
        double sin = ((pry * pnz - prz * pny) * _ux
                    + (prz * pnx - prx * pnz) * _uy
                    + (prx * pny - pry * pnx) * _uz) / (nr * nn);
        GravityAngleDeg = -Math.Atan2(sin, cos) * Deg;

        // GEÇERLİLİK: saf twist altında g·u değişmez. Saptıysa hareket saf değil
        // (eğdin/savurdun/masaya koydun) → yerçekimi ölçümü kirli → dokunma.
        if (Math.Abs(dn - dr) > GravityGate)
        {
            GravityLockWhy = $"not a pure turn (tilted {Math.Abs(dn - dr):0.00} > {GravityGate:0.00})";
            return;
        }

        // Doğrusal ivme varsa ("g" saf yerçekimi değil) → güvenme
        if (!gravityOk || amag < 0.9 || amag > 1.1)
        {
            GravityLockWhy = $"pad is being accelerated ({amag:0.00} g)";
            return;
        }

        // Sadece SÜREKLİ açıyı çek. _twistPrev'e DOKUNMA — o, quaternion'dan gelen ham twist'i
        // izler ve sarma (wrap) farkını hesaplamak için kullanılır.
        GravityLocked = true;
        double k = Math.Min(1.0, GravityLockGain * dt);
        _twistCont += Norm180(GravityAngleDeg - _twistCont) * k;
    }

    /// <summary>
    /// Rehberli kalibrasyonun durum makinesi. Her adım kendi ölçütü KESİNTİSİZ sağlanınca
    /// ilerler; kullanıcı hiçbir şeye tıklamaz. Zaman aşımında anlaşılır bir hatayla durur —
    /// kötü veri asla sessizce kabul edilmez.
    /// </summary>
    private void RunCalibration(double dt, double rateDegSec, double gx, double gy, double gz)
    {
        _stepElapsed += dt;

        switch (_step)
        {
            // 1) Kolu bırak, dokunma → gyro sıfır kayması ölçülür (ZUPT zaten öğreniyor)
            case CalStep.Rest:
                _stepGood = PadStill ? _stepGood + dt : 0;
                StepProgress = Math.Clamp(_stepGood / 1.5, 0, 1);
                if (_stepGood >= 1.5 && _biasReady) Advance(CalStep.Sweep);
                else if (_stepElapsed > 25) Fail("pad never settled — put it on a table and let go");
                break;

            // 2) Direksiyon gibi sağa↔sola süpür → DÖNÜŞ EKSENİ (gyro'dan)
            case CalStep.Sweep:
                if (rateDegSec > 20.0)
                {
                    _sweep.Add(new[] { gx, gy, gz });
                    _sweepTurnTime += dt;
                    if (_sweep.Count > 6000) _sweep.RemoveAt(0);
                }
                SweepQuality = _sweep.Count >= 150 ? Dominance(_sweep) : 0;
                StepProgress = Math.Clamp(_sweepTurnTime / 2.5, 0, 1);

                // Yeterince süpürdü VE süpürme tek eksenli çıktıysa ekseni al
                if (_sweepTurnTime >= 2.5 && SweepQuality >= 0.85 &&
                    TryComputeAxis(_sweep, 0.85))
                {
                    Advance(CalStep.Center);
                }
                else if (_stepElapsed > 30)
                {
                    Fail(SweepQuality < 0.85 && _sweepTurnTime >= 2.5
                        ? $"sweep wasn't clean (quality {SweepQuality:0.00}, need 0.85) — turn ONLY left↔right, don't tilt"
                        : "not enough turning — hold it like a wheel and sweep wide, several times");
                }
                break;

            // 3) Düz tut, sabit → sıfır noktası
            case CalStep.Center:
                _stepGood = PadStill ? _stepGood + dt : 0;
                StepProgress = Math.Clamp(_stepGood / 1.0, 0, 1);
                if (_stepGood >= 1.0)
                {
                    CaptureReference(); // sıfır referansı (yönelim + yerçekimi yönü)
                    Advance(CalStep.FullRight);
                }
                else if (_stepElapsed > 25) Fail("hold the pad STILL in the straight-ahead position");
                break;

            // 4) Sağa sonuna kadar çevir ve TUT → yön + tam kilit açısı
            case CalStep.FullRight:
                double mag = Math.Abs(_twistCont);
                _stepGood = (mag > 15.0 && PadStill) ? _stepGood + dt : 0;
                StepProgress = Math.Clamp(_stepGood / 0.8, 0, 1);

                if (_stepGood >= 0.8)
                {
                    // Sağa çevirdi: çıkışın POZİTİF olması gerek. Ham twist negatifse ters çevir.
                    SuggestInvert = _twistCont < 0;
                    SuggestedLockDeg = Math.Round(Math.Clamp(mag, 20, 220));
                    Invert = SuggestInvert;
                    LockDegrees = SuggestedLockDeg;

                    _step = Step = CalStep.Done;
                    StepProgress = 1;
                    CalibrationDone?.Invoke();
                }
                else if (_stepElapsed > 30)
                {
                    Fail("turn RIGHT as far as is comfortable and HOLD it steady");
                }
                break;
        }
    }

    private void Advance(CalStep next)
    {
        _step = Step = next;
        _stepGood = _stepElapsed = 0;
        StepProgress = 0;
    }

    private void Fail(string reason)
    {
        _step = Step = CalStep.Failed;
        FailReason = reason;
        WheelAxisText = "not calibrated";
    }

    /// <summary>Süpürmenin ne kadar tek eksenli olduğu: en büyük özdeğer / toplam (0..1).</summary>
    private static double Dominance(List<double[]> samples)
    {
        BuildSecondMoment(samples, out double[,] c);
        Jacobi3(c, out double[] eig, out _);
        double sum = eig[0] + eig[1] + eig[2];
        if (sum < 1e-9) return 0;
        double hi = Math.Max(eig[0], Math.Max(eig[1], eig[2]));
        return hi / sum;
    }

    private static void BuildSecondMoment(List<double[]> samples, out double[,] c)
    {
        c = new double[3, 3];
        foreach (double[] s in samples)
        {
            c[0, 0] += s[0] * s[0]; c[0, 1] += s[0] * s[1]; c[0, 2] += s[0] * s[2];
            c[1, 1] += s[1] * s[1]; c[1, 2] += s[1] * s[2]; c[2, 2] += s[2] * s[2];
        }
        c[1, 0] = c[0, 1]; c[2, 0] = c[0, 2]; c[2, 1] = c[1, 2];
        int n = Math.Max(1, samples.Count);
        for (int i = 0; i < 3; i++)
            for (int j = 0; j < 3; j++)
                c[i, j] /= n;
    }

    /// <summary>Yerçekimi yönünden başlangıç quaternion'u (yaw keyfi seçilir).</summary>
    private void InitOrientationFromGravity(double gx, double gy, double gz)
    {
        // Gövdedeki (gx,gy,gz) yönünü dünyadaki (0,0,1)'e götüren en kısa dönüş
        double dot = gz; // (gx,gy,gz)·(0,0,1)
        double cx = gy * 1 - gz * 0; // g × (0,0,1)
        double cy = gz * 0 - gx * 1;
        double cz = gx * 0 - gy * 0;
        // = (gy, -gx, 0)
        cx = gy; cy = -gx; cz = 0;

        double w = 1 + dot;
        if (w < 1e-6) { _qw = 0; _qx = 1; _qy = 0; _qz = 0; return; } // 180° özel durum
        double n = Math.Sqrt(w * w + cx * cx + cy * cy + cz * cz);
        _qw = w / n; _qx = cx / n; _qy = cy / n; _qz = cz / n;
        _bx = _by = _bz = 0;
    }

    /// <summary>
    /// Dönüş eksenini GYRO'dan bulur: ω vektörleri eksen boyunca (±u) uzanır, dolayısıyla
    /// E[ωωᵀ] matrisinin EN BÜYÜK özvektörü ekseni verir.
    /// ORTALAMA ÇIKARILMAZ — sağa süpürürken ω=+u, sola süpürürken ω=−u olduğu için
    /// ortalama ≈ 0'dır; aranan şey orijinden geçen doğrudur.
    /// </summary>
    /// <param name="minDominance">
    /// En büyük özdeğerin toplama oranı. 1'e yakın = tertemiz tek eksenli süpürme.
    /// Altında kalırsa kullanıcı düzgün süpürmemiştir → kalibrasyon reddedilir.
    /// </param>
    private bool TryComputeAxis(List<double[]> samples, double minDominance)
    {
        if (samples.Count < 150) return false;

        BuildSecondMoment(samples, out double[,] c); // ortalamasız — bkz. yukarıdaki açıklama
        Jacobi3(c, out double[] eig, out double[,] vec);

        int hi = 0;
        for (int i = 1; i < 3; i++)
            if (eig[i] > eig[hi]) hi = i;

        double sum = eig[0] + eig[1] + eig[2];
        if (sum < 1e-9) return false;
        double dominance = eig[hi] / sum;
        if (dominance < minDominance) return false; // süpürme tek eksenli değil → güvenme

        double ux = vec[0, hi], uy = vec[1, hi], uz = vec[2, hi];
        double n = Math.Sqrt(ux * ux + uy * uy + uz * uz);
        if (n < 1e-9) return false;
        ux /= n; uy /= n; uz /= n;

        // İşaret belirsiz (özvektör ±) — en büyük bileşeni pozitif yaparak sabitle,
        // böylece her kalibrasyonda yön rastgele dönmez. Ters gelirse Invert var.
        double mx = Math.Abs(ux), my = Math.Abs(uy), mz = Math.Abs(uz);
        double biggest = mx >= my && mx >= mz ? ux : (my >= mz ? uy : uz);
        if (biggest < 0) { ux = -ux; uy = -uy; uz = -uz; }

        _ux = ux; _uy = uy; _uz = uz;

        WheelCalibrated = true;
        WheelAxisText = $"axis ({_ux:0.00}, {_uy:0.00}, {_uz:0.00})  dominance {dominance:0.00}";
        CaptureReference(); // yeni eksende referansı tazele (yerçekimi yönü dahil)
        AxisCalibrated?.Invoke();
        return true;
    }

    private static void Jacobi3(double[,] input, out double[] d, out double[,] v)
    {
        var m = (double[,])input.Clone();
        v = new double[3, 3] { { 1, 0, 0 }, { 0, 1, 0 }, { 0, 0, 1 } };

        for (int sweep = 0; sweep < 60; sweep++)
        {
            double off = Math.Abs(m[0, 1]) + Math.Abs(m[0, 2]) + Math.Abs(m[1, 2]);
            if (off < 1e-14) break;

            for (int p = 0; p < 2; p++)
            {
                for (int q = p + 1; q < 3; q++)
                {
                    if (Math.Abs(m[p, q]) < 1e-16) continue;
                    double theta = (m[q, q] - m[p, p]) / (2 * m[p, q]);
                    double t = (theta >= 0 ? 1.0 : -1.0) / (Math.Abs(theta) + Math.Sqrt(theta * theta + 1));
                    double cs = 1 / Math.Sqrt(t * t + 1);
                    double sn = t * cs;

                    for (int k = 0; k < 3; k++)
                    {
                        double mkp = m[k, p], mkq = m[k, q];
                        m[k, p] = cs * mkp - sn * mkq;
                        m[k, q] = sn * mkp + cs * mkq;
                    }
                    for (int k = 0; k < 3; k++)
                    {
                        double mpk = m[p, k], mqk = m[q, k];
                        m[p, k] = cs * mpk - sn * mqk;
                        m[q, k] = sn * mpk + cs * mqk;
                    }
                    for (int k = 0; k < 3; k++)
                    {
                        double vkp = v[k, p], vkq = v[k, q];
                        v[k, p] = cs * vkp - sn * vkq;
                        v[k, q] = sn * vkp + cs * vkq;
                    }
                }
            }
        }
        d = new[] { m[0, 0], m[1, 1], m[2, 2] };
    }

    private static double Norm180(double a)
    {
        a %= 360.0;
        if (a > 180.0) a -= 360.0;
        else if (a <= -180.0) a += 360.0;
        return a;
    }

    public short OutputAsStick() => (short)Math.Clamp(Output * 32767.0, short.MinValue, short.MaxValue);
}
