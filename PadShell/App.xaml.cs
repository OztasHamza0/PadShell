using System.Threading;
using System.Windows;

namespace PadShell;

public partial class App : Application
{
    // GC toplamasın diye alanda tutulur; süreç boyunca kilidi elinde tutar
    private static Mutex? _instanceMutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        // Tek instance: ikinci bir PadShell açılırsa sessizce çık (tepside zaten
        // çalışan var). Bu, birden fazla tray ikonu ve kaynak çakışmasını önler.
        _instanceMutex = new Mutex(initiallyOwned: true, @"Local\PadShell_SingleInstance", out bool isNew);
        if (!isNew)
        {
            Shutdown();
            return;
        }
        base.OnStartup(e);
    }

    /// <summary>Tema fırça sözlüğünü çalışma zamanında değiştirir ("Dark" / "Light").</summary>
    public static void ApplyTheme(string theme)
    {
        string name = string.Equals(theme, "Light", StringComparison.OrdinalIgnoreCase)
            ? "Light" : "Dark";

        Current.Resources.MergedDictionaries[0] = new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/Themes/{name}.xaml")
        };
    }
}
