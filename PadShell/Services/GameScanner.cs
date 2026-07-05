using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace PadShell.Services;

public sealed record GameInfo(string Name, string ProcessName, string ExePath);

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
    // Ana oyun exe'si sayılmayacak yardımcı/kurulum çalıştırılabilirleri.
    // Dar tutuldu — çok geniş filtre gerçek oyun exe'lerini eliyordu.
    private static readonly string[] JunkExe =
    {
        "vcredist", "vc_redist", "dxsetup", "dxwebsetup", "dotnetfx", "oalinst",
        "crashhandler", "crashreport", "crashpad", "uninstall", "unins000",
        "easyanticheat_setup", "battleye_launcher", "activationui"
    };

    public static List<GameInfo> Scan()
    {
        var games = new Dictionary<string, GameInfo>(StringComparer.OrdinalIgnoreCase);
        try { ScanSteam(games); } catch { }
        try { ScanEpic(games); } catch { }
        return games.Values.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ToList();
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
        string? steam =
            Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string
            ?? Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath", null) as string;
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

                    string dir = Path.Combine(apps, "common", installdir);
                    string? exe = FindMainExe(dir);
                    if (exe != null)
                    {
                        string proc = Path.GetFileNameWithoutExtension(exe);
                        games[proc] = new GameInfo(name, proc, exe);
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

    /// <summary>Kurulum klasöründeki en büyük "gerçek oyun" exe'sini bulur.</summary>
    private static string? FindMainExe(string dir)
    {
        if (!Directory.Exists(dir)) return null;

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            MaxRecursionDepth = 8 // bazı oyunlar exe'yi derin tutar (Binaries\Win64\...)
        };

        string? best = null;
        long bestSize = 0;
        try
        {
            foreach (string exe in Directory.EnumerateFiles(dir, "*.exe", options))
            {
                if (IsJunk(Path.GetFileNameWithoutExtension(exe))) continue;
                long size;
                try { size = new FileInfo(exe).Length; } catch { continue; }
                if (size > bestSize) { bestSize = size; best = exe; }
            }
        }
        catch { /* erişim sorunu */ }

        return best;
    }

    private static bool IsJunk(string exeNameNoExt) =>
        JunkExe.Any(j => exeNameNoExt.Contains(j, StringComparison.OrdinalIgnoreCase));

    private static string Match1(string text, string pattern)
    {
        Match m = Regex.Match(text, pattern);
        return m.Success ? m.Groups[1].Value : "";
    }
}
