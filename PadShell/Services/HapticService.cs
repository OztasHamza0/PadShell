namespace PadShell.Services;

/// <summary>
/// Direksiyon için dokunsal geri bildirim üretir.
///
/// ÖNEMLİ — BU KUVVET GERİ BİLDİRİMİ (force feedback) DEĞİLDİR.
/// Kolun titreşim motorları ERM'dir (eksantrik dönen kütle): merkezden kaçık bir ağırlığı
/// döndürürler. Ürettikleri kuvvet DÖNEN bir vektördür ve bir turda ortalaması TAM SIFIRDIR.
/// Sürekli yönlü tork üretemezler → direksiyonu merkeze İTEMEZLER.
/// Ölçek: motorun hızlanma tepki torku ~1 mN·m; sapı çevirmek için gereken ~0.1–0.5 N·m.
/// Yaklaşık 300 kat küçük, üstelik motor yavaşlarken tork ters yöne dönüp toplamda sıfırlanır.
/// (Gerçekten merkeze döndürmek isteyen mekanik bir YAY kullanmalı.)
///
/// Titreşimin yapabileceği şey merkezi HİSSETTİRMEKTİR. Üç sinyal üretiyoruz:
///
///   1) MERKEZ HİSSİ  — küçük motor, şiddet |açı| ile artar.
///      Merkezde tamamen sessiz; çevirdikçe cızırtı büyür. Ekrana bakmadan
///      "ne kadar kırıkım" bilgisini elinden alırsın; sesin kesilmesi = düz.
///
///   2) MERKEZ TIKIRTISI — sıfırdan geçerken kısa, keskin bir darbe (büyük motor).
///      Gerçek direksiyonun merkez detentine benzer: düz konumu tam yakalarsın.
///
///   3) TAM KİLİT — kilide dayanınca sürekli tok titreşim; direksiyonun stopuna
///      çarpması gibi. Boşuna daha fazla çevirmeye çalışmazsın.
///
/// Oyunun kendi titreşimi (kerb, fren kilitlenmesi) ayrı gelir ve burada KARIŞTIRILIR
/// (maksimum alınır — toplamak motorları doyurup her şeyi tek düze titreşime çevirirdi).
/// </summary>
public sealed class HapticService
{
    /// <summary>Merkez hissi + tıkırtı + kilit uyarısı üretilsin mi?</summary>
    public bool CenterFeedback { get; set; } = true;

    /// <summary>Oyunun gönderdiği titreşim kola aktarılsın mı?</summary>
    public bool ForwardGameRumble { get; set; } = true;

    /// <summary>Genel şiddet çarpanı (0..1).</summary>
    public double Strength { get; set; } = 0.6;

    // Merkez tıkırtısı
    private const double DetentDeg = 3.0;    // bu bandın içi "merkez" sayılır
    private const int DetentMs = 70;         // darbenin süresi
    private long _detentUntilMs;
    private bool _wasCentered = true;

    public byte OutWeak { get; private set; }
    public byte OutStrong { get; private set; }

    /// <summary>Kolu kaybettik / mod kapandı — motorları sustur.</summary>
    public void Reset()
    {
        OutWeak = 0;
        OutStrong = 0;
        _detentUntilMs = 0;
        _wasCentered = true;
    }

    /// <summary>
    /// steerDeg: sıfıra göre direksiyon açısı. lockDeg: tam kilit açısı.
    /// gameWeak/gameStrong: oyunun sanal kola yolladığı titreşim.
    /// </summary>
    public void Update(double steerDeg, double lockDeg, byte gameWeak, byte gameStrong)
    {
        long now = Environment.TickCount64;
        double abs = Math.Abs(steerDeg);
        double lockD = Math.Max(1.0, lockDeg);
        double k = Math.Clamp(Strength, 0.0, 1.0);

        double weak = 0, strong = 0;

        if (CenterFeedback)
        {
            // 1) Merkez hissi: merkezde sessiz, kilide doğru artar (kareye yakın eğri ile
            //    başlangıçta yumuşak, uçlarda belirgin olsun)
            bool centered = abs <= DetentDeg;
            if (!centered)
            {
                double t = Math.Clamp((abs - DetentDeg) / (lockD - DetentDeg), 0, 1);
                weak = Math.Max(weak, 0.55 * k * (0.35 * t + 0.65 * t * t));
            }

            // 2) Merkez tıkırtısı: DIŞARIDAN merkeze girildiği an tetikle
            if (centered && !_wasCentered) _detentUntilMs = now + DetentMs;
            _wasCentered = centered;
            if (now < _detentUntilMs) strong = Math.Max(strong, 0.85 * k);

            // 3) Tam kilit: kilide dayandıkça tok titreşim
            if (abs >= lockD)
            {
                double over = Math.Clamp((abs - lockD) / 20.0, 0, 1); // 20° taşmada tam şiddet
                strong = Math.Max(strong, k * (0.45 + 0.45 * over));
            }
        }

        if (ForwardGameRumble)
        {
            // Toplamak yerine MAKSİMUM: toplama motorları doyurur, her şey tek düze
            // bir uğultuya dönüşür ve hem merkez hissi hem oyun efekti kaybolur.
            weak = Math.Max(weak, gameWeak / 255.0);
            strong = Math.Max(strong, gameStrong / 255.0);
        }

        OutWeak = (byte)Math.Clamp(weak * 255.0, 0, 255);
        OutStrong = (byte)Math.Clamp(strong * 255.0, 0, 255);
    }
}
