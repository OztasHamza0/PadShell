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
}

/// <summary>config.json içeriği (uygulama klasöründe durur).</summary>
public sealed class PadShellConfig
{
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
