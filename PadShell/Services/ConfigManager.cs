using System.IO;
using System.Text.Json;

namespace PadShell.Services;

/// <summary>
/// Bir profilde saklanan davranış ayarları. Profil değiştirmek bunların
/// hepsini tek seferde değiştirir (hızlı geçiş: Ayarlar veya tepsi menüsü).
/// </summary>
public sealed class ProfileSettings
{
    /// <summary>Sol analog tam eğikken imleç hızı (piksel/saniye).</summary>
    public double MouseMaxSpeedPxPerSec { get; set; } = 1600;

    /// <summary>Sağ analog tam eğikken kaydırma hızı (çentik/saniye).</summary>
    public double ScrollNotchesPerSec { get; set; } = 8;

    /// <summary>Tuş atamaları: fiziksel tuş → davranış (A, B, X, Y, LB, RB).</summary>
    public Dictionary<string, string> ButtonRemap { get; set; } = new();

    public ProfileSettings Clone() => new()
    {
        MouseMaxSpeedPxPerSec = MouseMaxSpeedPxPerSec,
        ScrollNotchesPerSec = ScrollNotchesPerSec,
        ButtonRemap = new Dictionary<string, string>(ButtonRemap, StringComparer.OrdinalIgnoreCase)
    };
}

/// <summary>Oyun kütüphanesindeki bir kayıt (koldan başlatmak için).</summary>
public sealed class GameEntry
{
    public string Name { get; set; } = "";
    public string ProcessName { get; set; } = "";
    public string ExePath { get; set; } = "";

    /// <summary>Steam appid'si — dikey kapak görselini bulmak için (Steam oyunları).</summary>
    public string AppId { get; set; } = "";

    /// <summary>Çözülmüş kapak görseli yolu (600x900). Boşsa AppId'den yeniden çözülür.</summary>
    public string CoverPath { get; set; } = "";
}

/// <summary>
/// Bir direksiyon profilinin "hissi". Oyuna göre değişir: F1'de bileğin yettiği kadar
/// (ör. 80°) tam kilit istersin, bir arcade oyununda daha geniş bir aralık.
/// Dönüş EKSENİ buraya girmez — o kolu nasıl tuttuğuna bağlıdır, oyuna değil (global).
/// </summary>
public sealed class SteeringProfile
{
    /// <summary>
    /// Bu oyun öne geldiğinde direksiyon modu (sanal Xbox kolu) KENDİLİĞİNDEN açılsın mı?
    /// Oyundan çıkınca yine kendiliğinden kapanır.
    /// </summary>
    public bool AutoEnable { get; set; }

    /// <summary>Tam kilide (stick %100) ulaşmak için gereken fiziksel çevirme açısı (°).</summary>
    public double LockDegrees { get; set; } = 90;

    public double DeadzoneDegrees { get; set; } = 2;
    public double Expo { get; set; } = 0.3;
    public bool Invert { get; set; }

    /// <summary>Oyunun kendi ölü bölgesini telafi eder (çoğu oyun |stick| &lt; ~0.10'u yok sayar).</summary>
    public double AntiDeadzone { get; set; } = 0.10;

    /// <summary>Yerçekimi vektörü yumuşatması (el titremesini bastırır).</summary>
    public double Smoothing { get; set; } = 0.6;

    public SteeringProfile Clone() => new()
    {
        AutoEnable = AutoEnable,
        LockDegrees = LockDegrees,
        DeadzoneDegrees = DeadzoneDegrees,
        Expo = Expo,
        Invert = Invert,
        AntiDeadzone = AntiDeadzone,
        Smoothing = Smoothing
    };
}

/// <summary>Hareketle direksiyon ayarları (Racing sayfası).</summary>
public sealed class SteeringConfig
{
    // ---- Dönüş ekseni: GLOBAL (kolu nasıl tuttuğuna bağlı, oyuna değil) ----
    /// <summary>Ölçülmüş dönüş ekseni (kolun gövde çerçevesinde birim vektör).</summary>
    public bool AxisCalibrated { get; set; }
    public double AxisX { get; set; }
    public double AxisY { get; set; }
    public double AxisZ { get; set; }

    /// <summary>
    /// Eksen GYRO'dan mı ölçüldü? Eski sürümler ekseni yerçekiminin düzleminden çıkarıyordu;
    /// o yöntem, kullanıcı süpürürken biraz da eğerse kirleniyordu (ölçüldü: eksen, burun
    /// kaldırma ekseninden 90° yerine 73.5° uzak → %25 sızıntı). Bu bayrak false ise kayıtlı
    /// eksen ESKİ yöntemle bulunmuştur → güvenilmez, yeniden kalibre edilir.
    /// </summary>
    public bool AxisFromGyro { get; set; }

    /// <summary>
    /// Yerçekimi kilidi: sıfır noktasının zamanla kaymasını engeller. Kol yalnızca direksiyon
    /// ekseni etrafında dönüyorsa yerçekimi mutlak açıyı verir (sürüklenmez) — o an gyro'nun
    /// biriktirdiği hata silinir. Hareket saf değilse (eğme, masaya koyma) kendiliğinden kapanır.
    /// Eksen dikeye çok yakınsa ölçüm imkânsızdır; yine kendiliğinden devre dışı kalır.
    /// Bu da kolu nasıl tuttuğuna bağlıdır → GLOBAL, oyuna özel değil.
    /// </summary>
    public bool GravityLock { get; set; } = true;

    // ---- Varsayılan profil (düz alanlar — eski config.json'larla uyumlu kalsın diye) ----
    public double LockDegrees { get; set; } = 90;
    public double DeadzoneDegrees { get; set; } = 2;
    public double Expo { get; set; } = 0.3;
    public bool Invert { get; set; }
    public double AntiDeadzone { get; set; } = 0.10;
    public double Smoothing { get; set; } = 0.6;

    /// <summary>Oyuna özel profiller: process adı → profil. Oyun açılınca otomatik uygulanır.</summary>
    public Dictionary<string, SteeringProfile> Games { get; set; } = new();

    // ---- Titreşim (dokunsal geri bildirim) ----
    /// <summary>Merkez hissi: titreşim açıyla artar, merkezde susar + merkez tıkırtısı + kilit uyarısı.</summary>
    public bool HapticCenter { get; set; } = true;

    /// <summary>Oyunun gönderdiği titreşimi (kerb, fren kilitlenmesi) fiziksel kola aktar.</summary>
    public bool HapticGameRumble { get; set; } = true;

    /// <summary>Titreşim şiddeti (0..1).</summary>
    public double HapticStrength { get; set; } = 0.6;

    /// <summary>Varsayılan profili düz alanlardan üretir.</summary>
    public SteeringProfile DefaultProfile() => new()
    {
        LockDegrees = LockDegrees,
        DeadzoneDegrees = DeadzoneDegrees,
        Expo = Expo,
        Invert = Invert,
        AntiDeadzone = AntiDeadzone,
        Smoothing = Smoothing
    };

    /// <summary>Varsayılan profili düz alanlara geri yazar.</summary>
    public void SetDefaultProfile(SteeringProfile p)
    {
        LockDegrees = p.LockDegrees;
        DeadzoneDegrees = p.DeadzoneDegrees;
        Expo = p.Expo;
        Invert = p.Invert;
        AntiDeadzone = p.AntiDeadzone;
        Smoothing = p.Smoothing;
    }

    /// <summary>Bir process için geçerli profil (özel yoksa varsayılan).</summary>
    public SteeringProfile ProfileFor(string processName) =>
        Games.TryGetValue(processName, out SteeringProfile? p) ? p : DefaultProfile();
}

/// <summary>config.json içeriği (uygulama klasöründe durur).</summary>
public sealed class PadShellConfig
{
    /// <summary>Hareketle direksiyon (Racing) ayarları.</summary>
    public SteeringConfig Steering { get; set; } = new();

    /// <summary>Taranarak/eklenerek bulunan oyunlar — Oyunlar sekmesinden başlatılır.</summary>
    public List<GameEntry> GameLibrary { get; set; } = new();

    /// <summary>Arayüz dili: "en" (varsayılan) veya "tr".</summary>
    public string Language { get; set; } = "en";

    /// <summary>Arayüz teması: "Dark" veya "Light".</summary>
    public string Theme { get; set; } = "Dark";

    /// <summary>Uygulama açılırken pencere gizli (tepside) başlasın mı?</summary>
    public bool StartMinimized { get; set; }

    /// <summary>İlk çalıştırmada Steam "Desktop Configuration" uyarısı gösterilsin mi?</summary>
    public bool ShowSteamWarningOnStartup { get; set; } = true;

    /// <summary>İlk açılış tanıtımı (hoş geldin) gösterildi mi?</summary>
    public bool WelcomeShown { get; set; }

    /// <summary>Kontrolcü buton sembolleri: "Auto" (bağlı kola göre), "Xbox" veya "PlayStation".</summary>
    public string ButtonSymbols { get; set; } = "Auto";

    /// <summary>Yazı alanına kontrolcüyle girince sanal klavye kendiliğinden açılsın mı?</summary>
    public bool AutoOpenKeyboard { get; set; } = true;

    /// <summary>Sanal klavyeyi elle aç/kapatan kombo: "R3" veya "PS+R3".</summary>
    public string KeyboardToggleCombo { get; set; } = "PS+R3";

    /// <summary>
    /// Radyal menü davranışı: true = bas-bırak (PS basılı tuttukça açık, bırakınca
    /// seçili işlem yapılır). false = ekranda kalır (A ile seç, B ile kapat).
    /// </summary>
    public bool QuickMenuHoldToShow { get; set; } = true;

    /// <summary>Radyal menüde gösterilecek öğeler (sıra + hangileri). Ayarlardan düzenlenir.</summary>
    public List<string> QuickMenuItems { get; set; } = new()
    {
        "switch", "taskview", "desktop", "keyboard", "padshell", "sleep", "restart", "shutdown"
    };

    /// <summary>Aktif profil adı.</summary>
    public string ActiveProfile { get; set; } = "Default";

    /// <summary>Tüm profiller (ad → ayarlar).</summary>
    public Dictionary<string, ProfileSettings> Profiles { get; set; } = new()
    {
        ["Default"] = new ProfileSettings()
    };

    /// <summary>
    /// Process bazlı kalıcı mod kuralları: "witcher3": "Game" gibi.
    /// Select+Start ile Game Mode'a alınan uygulamalar buraya otomatik yazılır.
    /// </summary>
    public Dictionary<string, string> ProcessModeOverrides { get; set; } = new();

    /// <summary>Fullscreen olsalar bile otomatik Game Mode'a alınmayacak processler.</summary>
    public List<string> DesktopFirstProcesses { get; set; } = new()
    {
        "chrome", "msedge", "firefox", "opera", "opera_gx", "brave", "vivaldi",
        "vlc", "mpc-hc", "mpc-hc64", "wmplayer", "spotify"
    };
}

/// <summary>
/// Config dosyasını yükler/kaydeder. Process ve profil adı aramaları büyük/küçük
/// harf duyarsızdır. Dosya bozuksa varsayılanlarla devam edilir.
/// </summary>
public sealed class ConfigManager
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public string ConfigPath { get; }
    public PadShellConfig Config { get; private set; } = new();

    private HashSet<string> _desktopFirst = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Aktif profil — yoksa oluşturulur, asla null dönmez.</summary>
    public ProfileSettings Profile
    {
        get
        {
            if (!Config.Profiles.TryGetValue(Config.ActiveProfile, out ProfileSettings? p))
            {
                if (Config.Profiles.Count == 0)
                    Config.Profiles["Default"] = new ProfileSettings();

                Config.ActiveProfile = Config.Profiles.Keys.First();
                p = Config.Profiles[Config.ActiveProfile];
            }
            return p;
        }
    }

    public ConfigManager()
    {
        // Config uygulamanın kendi klasöründe durur (taşınabilir uygulama mantığı)
        ConfigPath = Path.Combine(AppContext.BaseDirectory, "config.json");

        bool existed = File.Exists(ConfigPath);
        Reload();
        if (!existed) Save(); // ilk çalıştırmada düzenlenebilir şablonu diske yaz
    }

    public void Reload()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                var loaded = JsonSerializer.Deserialize<PadShellConfig>(
                    File.ReadAllText(ConfigPath), JsonOptions);
                if (loaded != null) Config = loaded;
            }
        }
        catch
        {
            // bozuk JSON — mevcut/varsayılan ayarlarla devam
        }

        RebuildLookups();
    }

    public void Save()
    {
        try
        {
            File.WriteAllText(ConfigPath, JsonSerializer.Serialize(Config, JsonOptions));
        }
        catch
        {
            // disk hatası ayar kaybettirir ama uygulamayı düşürmez
        }
        RebuildLookups(); // UI listelerde değişiklik yaptıysa aramalar güncel kalsın
    }

    private void RebuildLookups()
    {
        Config.ProcessModeOverrides = new Dictionary<string, string>(
            Config.ProcessModeOverrides, StringComparer.OrdinalIgnoreCase);
        Config.Steering.Games = new Dictionary<string, SteeringProfile>(
            Config.Steering.Games, StringComparer.OrdinalIgnoreCase);
        Config.Profiles = new Dictionary<string, ProfileSettings>(
            Config.Profiles, StringComparer.OrdinalIgnoreCase);

        foreach (ProfileSettings p in Config.Profiles.Values)
            p.ButtonRemap = new Dictionary<string, string>(p.ButtonRemap, StringComparer.OrdinalIgnoreCase);

        if (Config.Profiles.Count == 0)
            Config.Profiles["Default"] = new ProfileSettings();

        _desktopFirst = new HashSet<string>(
            Config.DesktopFirstProcesses, StringComparer.OrdinalIgnoreCase);
    }

    public bool IsDesktopFirst(string processName) => _desktopFirst.Contains(processName);
}
