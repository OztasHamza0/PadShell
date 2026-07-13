using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace PadShell.Services;

public sealed record GameInfo(string Name, string ProcessName, string ExePath, string AppId = "");

/// <summary>
/// Sistemdeki kurulu oyunları bulur — AMD/NVIDIA yazılımlarının yaptığı gibi
/// oyun launcher'larının kütüphane kayıtlarını okuyarak (disk taraması değil):
///   Steam → steamapps\appmanifest_*.acf (oyun adı + kurulum klasörü)
///   Epic  → EpicGamesLauncher\Data\Manifests\*.item (JSON)
/// Her oyunun ana .exe'sini bulup process adını döndürür (Game Mode kuralı için).
/// Pahalı olabilir (klasör tarama) → arka plan thread'inde çağrılmalı.
/// </summary>
public static class GameScanner
{
    // Ana oyun exe'si sayılmayacak yardımcı/kurulum/launcher çalıştırılabilirleri.
    private static readonly string[] JunkExe =
    {
        "vcredist", "vc_redist", "dxsetup", "dxwebsetup", "dotnetfx", "oalinst", "directx",
        "crashhandler", "crashreport", "crashpad", "uninstall", "unins000", "unins",
        "easyanticheat_setup", "battleye_launcher", "activationui", "activation",
        // launcher / kurulum / servis / araç exe'leri (ana oyun değil)
        "installer", "setup", "social-club", "socialclub", "vconsole", "benchmark",
        "helper", "touchup", "cleanup", "prereq", "redist", "modmanager",
        "eac", "battleye", "anticheat", "webhelper", "reportclient"
    };

    // İçinde oyun exe'si aranmayacak alt klasörler (kurulum/dağıtım/launcher içerikleri)
    private static readonly string[] JunkDirs =
    {
        "redistributable", "redistributables", "_commonredist", "commonredist", "redist",
        "directx", "vcredist", "dotnet", "_redist", "launcher", "_installer", "support"
    };

    public static List<GameInfo> Scan()
    {
        var games = new Dictionary<string, GameInfo>(StringComparer.OrdinalIgnoreCase);
        try { ScanSteam(games); } catch { }
        try { ScanEpic(games); } catch { }
        return games.Values.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Steam kurulum klasörünü registry'den bulur (yoksa null).</summary>
    public static string? GetSteamPath() =>
        Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string
        ?? Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath", null) as string;

    /// <summary>
    /// Steam appid'sine ait dikey kapak görselini (600x900) bulur. Steam iki farklı
    /// düzen kullanmıştır: yeni <c>librarycache\&lt;appid&gt;\library_600x900*.jpg</c>
    /// ve eski <c>librarycache\&lt;appid&gt;_library_600x900.jpg</c>. İkisi de denenir.
    /// </summary>
    public static string? ResolveSteamCover(string appId)
    {
        if (string.IsNullOrWhiteSpace(appId)) return null;
        string? steam = GetSteamPath();
        if (string.IsNullOrEmpty(steam)) return null;

        string cacheRoot = Path.Combine(steam, "appcache", "librarycache");

        // Yeni düzen: her oyunun kendi alt klasörü
        string dir = Path.Combine(cacheRoot, appId);
        if (Directory.Exists(dir))
        {
            try
            {
                string? m = Directory.EnumerateFiles(dir, "library_600x900*.jpg").FirstOrDefault();
                if (m != null) return m;
            }
            catch { /* erişim sorunu */ }
        }

        // Eski düz düzen: appid_library_600x900.jpg
        string flat = Path.Combine(cacheRoot, appId + "_library_600x900.jpg");
        if (File.Exists(flat)) return flat;

        return null;
    }

    /// <summary>
    /// Seçilen klasörün her alt klasörünü bir oyun kabul edip ana .exe'sini bulur.
    /// Crackli/repack oyunlar için ideal (her oyun kendi klasöründedir; launcher
    /// kaydı olmadığından Steam/Epic taramasında görünmezler). Veritabanı gerekmez.
    /// </summary>
    public static List<GameInfo> ScanFolder(string root)
    {
        var games = new Dictionary<string, GameInfo>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(root)) return new List<GameInfo>();

        // Kökün kendisinde de exe olabilir (tek oyunluk klasör)
        TryAddFromDir(root, games);
        try
        {
            foreach (string dir in Directory.EnumerateDirectories(root))
                TryAddFromDir(dir, games);
        }
        catch { /* erişim sorunu */ }

        return games.Values.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static void TryAddFromDir(string dir, Dictionary<string, GameInfo> games)
    {
        string? exe = FindMainExe(dir);
        if (exe == null) return;
        string proc = Path.GetFileNameWithoutExtension(exe);
        if (proc.Length == 0) return;
        games[proc] = new GameInfo(Path.GetFileName(dir.TrimEnd('\\', '/')), proc, exe);
    }

    private static void ScanSteam(Dictionary<string, GameInfo> games)
    {
        string? steam = GetSteamPath();
        if (string.IsNullOrEmpty(steam)) return;

        // Kütüphane klasörlerini topla (birden fazla disk olabilir)
        var libraries = new List<string> { steam };
        string vdf = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
        if (File.Exists(vdf))
        {
            foreach (Match m in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"([^\"]+)\""))
                libraries.Add(m.Groups[1].Value.Replace(@"\\", @"\"));
        }

        foreach (string lib in libraries.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string apps = Path.Combine(lib, "steamapps");
            if (!Directory.Exists(apps)) continue;

            foreach (string acf in Directory.EnumerateFiles(apps, "appmanifest_*.acf"))
            {
                try
                {
                    string txt = File.ReadAllText(acf);
                    string name = Match1(txt, "\"name\"\\s+\"([^\"]+)\"");
                    string installdir = Match1(txt, "\"installdir\"\\s+\"([^\"]+)\"");
                    if (name.Length == 0 || installdir.Length == 0) continue;
                    if (name.Contains("Steamworks", StringComparison.OrdinalIgnoreCase)) continue; // redist

                    // appid — kapak görselini bulmak için (acf içi, yoksa dosya adından)
                    string appid = Match1(txt, "\"appid\"\\s+\"([0-9]+)\"");
                    if (appid.Length == 0)
                    {
                        string fn = Path.GetFileNameWithoutExtension(acf); // appmanifest_<appid>
                        int us = fn.IndexOf('_');
                        if (us >= 0) appid = fn[(us + 1)..];
                    }

                    string dir = Path.Combine(apps, "common", installdir);
                    string? exe = FindMainExe(dir);
                    if (exe != null)
                    {
                        string proc = Path.GetFileNameWithoutExtension(exe);
                        games[proc] = new GameInfo(name, proc, exe, appid);
                    }
                }
                catch { /* tek oyun okunamadı — atla */ }
            }
        }
    }

    private static void ScanEpic(Dictionary<string, GameInfo> games)
    {
        string manifests = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Epic", "EpicGamesLauncher", "Data", "Manifests");
        if (!Directory.Exists(manifests)) return;

        foreach (string item in Directory.EnumerateFiles(manifests, "*.item"))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(item));
                JsonElement root = doc.RootElement;
                string name = root.TryGetProperty("DisplayName", out var n) ? n.GetString() ?? "" : "";
                string exe = root.TryGetProperty("LaunchExecutable", out var e) ? e.GetString() ?? "" : "";
                string loc = root.TryGetProperty("InstallLocation", out var l) ? l.GetString() ?? "" : "";
                if (name.Length == 0 || exe.Length == 0) continue;

                string proc = Path.GetFileNameWithoutExtension(exe);
                string fullPath = loc.Length > 0 ? Path.Combine(loc, exe) : exe;
                if (proc.Length > 0 && !IsJunk(proc))
                    games[proc] = new GameInfo(name, proc, fullPath);
            }
            catch { /* tek manifest okunamadı — atla */ }
        }
    }

    /// <summary>
    /// Kurulum klasöründeki ana oyun exe'sini bulur. Launcher/kurulum/redist exe ve
    /// klasörleri elenir; klasör adına en çok benzeyen exe tercih edilir, eşitlikte
    /// en büyük dosya seçilir (motor exe'si genelde en büyüğüdür).
    /// </summary>
    private static string? FindMainExe(string dir)
    {
        if (!Directory.Exists(dir)) return null;

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            MaxRecursionDepth = 8
        };

        string folderKey = Normalize(Path.GetFileName(dir.TrimEnd('\\', '/')));
        string? best = null;
        long bestScore = long.MinValue;
        try
        {
            foreach (string exe in Directory.EnumerateFiles(dir, "*.exe", options))
            {
                string nameNoExt = Path.GetFileNameWithoutExtension(exe);
                if (IsJunk(nameNoExt)) continue;
                if (InJunkDir(exe, dir)) continue;

                long size;
                try { size = new FileInfo(exe).Length; } catch { continue; }

                // Klasör adına benzeyen exe'ye büyük bonus (RDR2, GhostOfTsushima gibi)
                string nameKey = Normalize(nameNoExt);
                bool nameMatch = nameKey.Length >= 3 &&
                    (folderKey.Contains(nameKey) || nameKey.Contains(folderKey));

                long score = size + (nameMatch ? 5_000_000_000L : 0);
                if (score > bestScore) { bestScore = score; best = exe; }
            }
        }
        catch { /* erişim sorunu */ }

        return best;
    }

    private static bool IsJunk(string exeNameNoExt) =>
        JunkExe.Any(j => exeNameNoExt.Contains(j, StringComparison.OrdinalIgnoreCase));

    private static bool InJunkDir(string exePath, string root)
    {
        string rel = exePath.Length > root.Length ? exePath.Substring(root.Length) : "";
        string[] parts = rel.Split('\\', '/');
        // son parça dosya adı; ara klasörleri kontrol et
        for (int i = 0; i < parts.Length - 1; i++)
            if (JunkDirs.Contains(parts[i], StringComparer.OrdinalIgnoreCase))
                return true;
        return false;
    }

    /// <summary>Karşılaştırma için sadeleştirir: küçük harf + harf/rakam dışı karakterleri atar.</summary>
    private static string Normalize(string s) =>
        new string(s.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();

    private static string Match1(string text, string pattern)
    {
        Match m = Regex.Match(text, pattern);
        return m.Success ? m.Groups[1].Value : "";
    }
}
