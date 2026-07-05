using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace PadShell;

/// <summary>
/// Tüm sanal masaüstünü kaplayan, tıklanamaz (click-through), focus çalmayan,
/// her zaman üstte duran transparan overlay. Soft cursor'ın vurgu kutusunu çizer.
/// Game Mode'da tamamen gizlenir (exclusive fullscreen sunumunu bozmamak için).
/// </summary>
public partial class OverlayWindow : Window
{
    private int _virtualLeft;
    private int _virtualTop;
    private double _scaleFromDevice = 1.0; // device px → WPF birimi

    public OverlayWindow()
    {
        InitializeComponent();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        IntPtr hwnd = new WindowInteropHelper(this).Handle;

        // Click-through + focus çalmaz + Alt-Tab listesinde görünmez
        int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        SetWindowLong(hwnd, GWL_EXSTYLE,
            exStyle | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);

        // Sanal masaüstünü device pikseliyle kapla (çoklu monitör dahil)
        _virtualLeft = GetSystemMetrics(SM_XVIRTUALSCREEN);
        _virtualTop = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int width = GetSystemMetrics(SM_CXVIRTUALSCREEN);
        int height = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        SetWindowPos(hwnd, HWND_TOPMOST, _virtualLeft, _virtualTop, width, height, SWP_NOACTIVATE);

        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget != null)
            _scaleFromDevice = source.CompositionTarget.TransformFromDevice.M11;

        // Toast alanını ANA monitörle hizala (ana monitör sanal masaüstünde
        // her zaman 0,0'dadır) — çoklu monitörde toast ekran birleşimine düşmesin
        double s = _scaleFromDevice;
        ToastHost.Width = GetSystemMetrics(SM_CXSCREEN) * s;
        ToastHost.Margin = new Thickness((0 - _virtualLeft) * s, (0 - _virtualTop) * s, 0, 0);
    }

    /// <summary>Vurgu kutusunu ekran koordinatındaki (device px) dikdörtgene taşır.</summary>
    public void ShowHighlight(System.Drawing.Rectangle screenRect)
    {
        double s = _scaleFromDevice;
        double thickness = Highlight.BorderThickness.Left;

        Canvas.SetLeft(Highlight, (screenRect.X - _virtualLeft) * s - thickness);
        Canvas.SetTop(Highlight, (screenRect.Y - _virtualTop) * s - thickness);
        Highlight.Width = screenRect.Width * s + thickness * 2;
        Highlight.Height = screenRect.Height * s + thickness * 2;
        Highlight.Visibility = Visibility.Visible;
    }

    public void HideHighlight() => Highlight.Visibility = Visibility.Collapsed;

    /// <summary>
    /// Ekran ortasında (üstte) kısa süreli bir bildirim gösterir:
    /// belir → 1,5 sn dur → sön. TV kullanımında tepsiye bakmadan
    /// mod/profil değişimini görmek için.
    /// </summary>
    public void ShowToast(string text)
    {
        ToastText.Text = text;
        Toast.Visibility = Visibility.Visible;

        var anim = new DoubleAnimationUsingKeyFrames();
        anim.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(150))));
        anim.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1650))));
        anim.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(2100))));
        anim.Completed += (_, _) =>
        {
            if (Toast.Opacity < 0.05) Toast.Visibility = Visibility.Collapsed;
        };
        Toast.BeginAnimation(OpacityProperty, anim);
    }

    /// <summary>Game Mode'da overlay tamamen gizlenir; Desktop'a dönünce geri gelir.</summary>
    public void SetGameMode(bool gameMode)
    {
        if (gameMode)
        {
            HideHighlight();
            Hide();
        }
        else
        {
            Show();
        }
    }

    #region Win32

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int SM_CXSCREEN = 0;
    private const int SM_CYSCREEN = 1;
    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;
    private const uint SWP_NOACTIVATE = 0x0010;
    private static readonly IntPtr HWND_TOPMOST = new(-1);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
        int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    #endregion
}
