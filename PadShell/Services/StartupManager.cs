using Microsoft.Win32;

namespace PadShell.Services;

/// <summary>
/// Windows açılışında otomatik başlatma — HKCU Run anahtarı üzerinden
/// (admin gerektirmez, sadece bu kullanıcı için geçerlidir).
/// </summary>
public static class StartupManager
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "PadShell";

    public static bool IsEnabled()
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
        return key?.GetValue(ValueName) != null;
    }

    public static void SetEnabled(bool enabled)
    {
        using RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKeyPath);
        if (enabled)
        {
            string exePath = Environment.ProcessPath
                ?? throw new InvalidOperationException("Exe yolu belirlenemedi.");
            // --minimized: Windows açılışında tepsiye küçültülmüş başla (pencere açılmaz).
            // Böylece masaüstü/DWM hazır olmadan açılan boş/siyah pencere sorunu da olmaz.
            key.SetValue(ValueName, $"\"{exePath}\" --minimized");
        }
        else
        {
            key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
    }
}
