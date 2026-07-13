namespace PadShell.Services;

/// <summary>
/// Basit iki dilli metin kataloğu. Varsayılan İngilizce; config'ten "tr" seçilirse
/// Türkçe. UI metinleri buradan gelir; günlük (log) satırları teknik standart
/// olarak her zaman İngilizce'dir.
/// </summary>
public static class L
{
    /// <summary>"en" veya "tr" — config yüklenince ayarlanır.</summary>
    public static string Lang { get; set; } = "en";

    public static string T(string key) =>
        Catalog.TryGetValue(key, out (string En, string Tr) v)
            ? (Lang == "tr" ? v.Tr : v.En)
            : key;

    private static readonly Dictionary<string, (string En, string Tr)> Catalog = new()
    {
        // Sol menü
        ["Nav_Status"] = ("Status", "Durum"),
        ["Nav_Games"] = ("Games", "Oyunlar"),
        ["Nav_Controls"] = ("Controls Guide", "Kullanım Kılavuzu"),

        // Oyunlar sekmesi
        ["Games_Title"] = ("Game Library", "Oyun Kütüphanesi"),
        ["Games_Hint"] = (
            "Games you scanned or added. Select one and press Launch (or double-click) to start it — it switches to Game Mode automatically.",
            "Taradığın veya eklediğin oyunlar. Birini seçip Başlat'a bas (veya çift tıkla) — açılınca otomatik Game Mode'a geçer."),
        ["Games_Col"] = ("Game", "Oyun"),
        ["Btn_Launch"] = ("▶ Launch", "▶ Başlat"),
        ["Btn_ChangeExe"] = ("Change .exe", "Exe değiştir"),
        ["Games_Count"] = ("{0} games", "{0} oyun"),
        ["Nav_Settings"] = ("Settings", "Ayarlar"),
        ["Nav_Rules"] = ("App Rules", "Uygulama Kuralları"),
        ["Nav_Remap"] = ("Button Mapping", "Tuş Atamaları"),

        // Durum paneli
        ["Status_Hint"] = (
            "Open the Controls Guide tab for the full button list. Quick reference: D-pad = navigate, A = select, B = back. Left stick = mouse, right stick = scroll. Hold LB + RB = Alt-Tab. Hold Select + LT/RT = volume, + LB/RB = track. Mode switch: hold Select+Start 1s.",
            "Tüm buton listesi için Kullanım Kılavuzu sekmesine bakın. Hızlı özet: D-pad = gez, A = seç, B = geri. Sol analog = fare, sağ analog = kaydırma. LB basılı + RB = Alt-Tab. Select basılı + LT/RT = ses, + LB/RB = parça. Mod: Select+Start 1 sn."),

        // Üst pano
        ["Ctrl_On"] = ("Controller: connected ✓", "Kontrolcü: bağlı ✓"),
        ["Ctrl_Off"] = ("Controller: not connected", "Kontrolcü: bağlı değil"),
        ["Batt_Full"] = ("Full", "Dolu"),
        ["Batt_Medium"] = ("Medium", "Orta"),
        ["Batt_Low"] = ("Low", "Az"),
        ["Batt_Empty"] = ("Empty", "Bitmek üzere"),
        ["Active_Prefix"] = ("active: ", "aktif: "),
        ["No_Window"] = ("no active window", "aktif pencere yok"),

        // Ayarlar — Profil
        ["Sec_Profile"] = ("Profile", "Profil"),
        ["Profile_Hint"] = (
            "Profiles store mouse speeds, rumble and button mapping. Quick switch is also available from the tray icon menu.",
            "Profiller fare hızlarını, titreşimi ve tuş atamalarını saklar. Hızlı geçiş tepsi ikonu menüsünde de vardır."),
        ["Btn_New"] = ("New", "Yeni"),
        ["Btn_Delete"] = ("Delete", "Sil"),

        // Ayarlar — Genel
        ["Sec_General"] = ("General", "Genel"),
        ["Chk_AutoStart"] = ("Start with Windows", "Windows ile başlat"),
        ["Chk_StartMin"] = ("Start minimized to tray", "Tepsiye küçültülmüş başlat"),
        ["Chk_QuickHold"] = (
            "Radial menu: hold to show, release to pick (uncheck = stays open)",
            "Radyal menü: basılı tuttukça açık, bırakınca seç (kapalıysa ekranda kalır)"),

        // Ayarlar — Sanal klavye
        ["Sec_Keyboard"] = ("Virtual Keyboard", "Sanal Klavye"),
        ["Chk_AutoKb"] = (
            "Open automatically when entering a text field with the controller",
            "Kontrolcüyle yazı alanına girince otomatik aç"),
        ["Lbl_KbCombo"] = ("Manual open/close", "Elle aç/kapat"),

        // Ayarlar — Görünüm
        ["Sec_Appearance"] = ("Appearance", "Görünüm"),
        ["Theme_Dark"] = ("Dark theme", "Koyu tema"),
        ["Theme_Light"] = ("Light theme", "Açık tema"),
        ["Lbl_Language"] = ("Language", "Dil"),
        ["Lbl_Symbols"] = ("Button symbols", "Buton sembolleri"),

        // Ayarlar — Fare
        ["Sec_Mouse"] = ("Mouse", "Fare"),
        ["Lbl_CursorSpeed"] = ("Cursor speed", "İmleç hızı"),
        ["Lbl_ScrollSpeed"] = ("Scroll speed", "Kaydırma hızı"),

        // Ayarlar — Dosyalar
        ["Sec_Files"] = ("Files", "Dosyalar"),
        ["Lbl_ConfigFile"] = ("Config file: ", "Config dosyası: "),
        ["Btn_OpenFolder"] = ("Open app folder", "Uygulama klasörünü aç"),

        // Kurallar paneli
        ["Rules_Title"] = ("Mode Rules", "Mod Kuralları"),
        ["Rules_Hint"] = (
            "These apps always run in the selected mode. Pressing Select+Start while in a game also adds it here automatically.",
            "Bu uygulamalar her zaman seçilen modda çalışır. Oyundayken Select+Start'a basmak da oyunu buraya otomatik ekler."),
        ["Col_App"] = ("Application (process name)", "Uygulama (process adı)"),
        ["Col_Mode"] = ("Mode", "Mod"),
        ["Btn_Add"] = ("Add", "Ekle"),
        ["Btn_RemoveSel"] = ("Remove selected", "Seçiliyi Sil"),
        ["Btn_Browse"] = ("Browse .exe…", "Gözat (.exe seç)…"),
        ["Btn_ScanGames"] = ("Scan Steam/Epic games", "Steam/Epic oyunlarını tara"),
        ["Btn_ScanFolder"] = ("Scan a games folder…", "Oyun klasörü tara…"),
        ["Scan_Running"] = ("Scanning…", "Taranıyor…"),
        ["Scan_Done"] = ("{0} games found, {1} newly added", "{0} oyun bulundu, {1} yeni eklendi"),
        ["DeskList_Title"] = ("Always Desktop", "Her Zaman Desktop"),
        ["DeskList_Hint"] = (
            "Apps that never auto-switch to Game Mode even when fullscreen (browsers, video players).",
            "Tam ekran olsalar bile Game Mode'a alınmayacak uygulamalar (tarayıcılar, video oynatıcılar)."),

        // Tuş atamaları
        ["Remap_Title"] = ("Button Mapping", "Tuş Atamaları"),
        ["Remap_Hint"] = (
            "Choose what each physical button does. The Select+Start combo cannot be changed for safety. Changes apply instantly and are saved to the active profile.",
            "Her fiziksel tuşun görevini seçin. Select+Start kombosu güvenlik için değiştirilemez. Değişiklikler anında uygulanır ve aktif profile kaydedilir."),
        ["Btn_ResetDefault"] = ("Reset to default", "Varsayılana dön"),
        ["Opt_A"] = ("A — Select · Left click · Type key", "A — Seç · Sol tık · Klavyede yaz"),
        ["Opt_B"] = ("B — Back (Escape) · Right click · Backspace", "B — Geri (Escape) · Sağ tık · Sil"),
        ["Opt_X"] = ("X — Space (keyboard)", "X — Boşluk (klavye)"),
        ["Opt_Y"] = ("Y — Rescan · Close keyboard", "Y — Yeniden tara · Klavyeyi kapat"),
        ["Opt_LB"] = ("LB — Alt-Tab (hold Alt) · Shift", "LB — Alt-Tab (Alt basılı) · Büyük harf"),
        ["Opt_RB"] = ("RB — Alt-Tab (next) · Symbols", "RB — Alt-Tab (sonraki) · Sembol"),

        // Tepsi menüsü
        ["Tray_Show"] = ("Show PadShell", "PadShell'i Göster"),
        ["Tray_Enabled"] = ("PadShell enabled", "PadShell etkin"),
        ["Tray_ToggleMode"] = ("Toggle active window's mode", "Aktif pencerenin modunu değiştir"),
        ["Tray_Profiles"] = ("Profile", "Profil"),
        ["Tray_OpenConfig"] = ("Open config file", "Config dosyasını aç"),
        ["Tray_Reload"] = ("Reload config", "Config'i yeniden yükle"),
        ["Tray_Exit"] = ("Exit", "Çıkış"),

        // Balonlar
        ["Balloon_Bg"] = (
            "Still running in the background. Right-click the tray icon to exit.",
            "Arka planda çalışmaya devam ediyor. Çıkmak için tepsi ikonuna sağ tıklayın."),
        ["Welcome_Title"] = ("Welcome to PadShell 🎮", "PadShell'e hoş geldin 🎮"),
        ["Welcome_Msg"] = (
            "Plug in a controller. D-pad navigates, A selects, left stick is the mouse, hold PS for the quick menu. See the Controls Guide tab for everything.",
            "Bir kol bağla. D-pad ile gez, A ile seç, sol analog fare, PS'i basılı tut = hızlı menü. Her şey için Kullanım Kılavuzu sekmesine bak."),
        ["Balloon_SteamT"] = ("PadShell — Steam detected", "PadShell — Steam algılandı"),
        ["Balloon_Steam"] = (
            "To avoid double input, disable Steam → Settings → Controller → 'Desktop Configuration'.",
            "Çift input olmaması için Steam → Ayarlar → Kontrolcü → 'Masaüstü Yapılandırması'nı kapatmanız önerilir."),

        // Radyal menü öğeleri
        ["Qm_Switch"] = ("Switch\nwindow", "Pencere\ndeğiştir"),
        ["Qm_TaskView"] = ("Task view", "Görev\ngörünümü"),
        ["Qm_Desktop"] = ("Desktop", "Masaüstü"),
        ["Qm_Keyboard"] = ("Keyboard", "Klavye"),
        ["Qm_PadShell"] = ("PadShell", "PadShell"),
        ["Qm_Sleep"] = ("Sleep", "Uyku"),
        ["Qm_Restart"] = ("Restart", "Yeniden\nbaşlat"),
        ["Qm_Shutdown"] = ("Shut down", "Kapat"),
        ["Sec_QuickMenu"] = ("Radial menu items", "Radyal menü öğeleri"),
        ["QuickMenu_Hint"] = (
            "Choose which items appear in the radial menu (open it by holding the PS button).",
            "Radyal menüde (PS butonu basılı tut) hangi öğelerin görüneceğini seç."),

        // Sanal klavye
        ["Kb_Space"] = ("Space", "Boşluk"),
        ["Kb_Hint"] = (
            "D-pad move · A type · B delete · X space · Start enter · LT shift · RT symbols · Y close",
            "D-pad gez · A yaz · B sil · X boşluk · Start enter · LT büyük harf · RT sembol · Y kapat")
    };
}
