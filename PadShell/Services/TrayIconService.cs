using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;

namespace PadShell.Services;

/// <summary>
/// Sistem tepsisi ikonu ve menüsü. İkon rengi durumu gösterir:
/// yeşil = Desktop Mode, kırmızı = Game Mode, gri = devre dışı.
/// Profiller arası hızlı geçiş alt menüsü de buradadır.
/// </summary>
public sealed class TrayIconService : IDisposable
{
    public event Action<bool>? EnabledChanged;
    public event Action? ForceToggleRequested;
    public event Action? OpenConfigRequested;
    public event Action? ReloadConfigRequested;
    public event Action? ShowWindowRequested;
    public event Action? ExitRequested;
    public event Action<string>? ProfileSelected;

    private readonly WinForms.NotifyIcon _notifyIcon;
    private readonly WinForms.ToolStripMenuItem _showItem;
    private readonly WinForms.ToolStripMenuItem _enabledItem;
    private readonly WinForms.ToolStripMenuItem _toggleModeItem;
    private readonly WinForms.ToolStripMenuItem _profilesItem;
    private readonly WinForms.ToolStripMenuItem _openConfigItem;
    private readonly WinForms.ToolStripMenuItem _reloadItem;
    private readonly WinForms.ToolStripMenuItem _exitItem;

    private readonly Drawing.Icon _desktopIcon = MakeIcon(Drawing.Color.FromArgb(0x2E, 0x7D, 0x32));
    private readonly Drawing.Icon _gameIcon = MakeIcon(Drawing.Color.FromArgb(0xB7, 0x1C, 0x1C));
    private readonly Drawing.Icon _disabledIcon = MakeIcon(Drawing.Color.FromArgb(0x66, 0x66, 0x66));

    public TrayIconService()
    {
        _showItem = new WinForms.ToolStripMenuItem { Font = new Drawing.Font(WinForms.Control.DefaultFont, Drawing.FontStyle.Bold) };
        _showItem.Click += (_, _) => ShowWindowRequested?.Invoke();

        _enabledItem = new WinForms.ToolStripMenuItem { Checked = true, CheckOnClick = true };
        _enabledItem.CheckedChanged += (_, _) => EnabledChanged?.Invoke(_enabledItem.Checked);

        _toggleModeItem = new WinForms.ToolStripMenuItem();
        _toggleModeItem.Click += (_, _) => ForceToggleRequested?.Invoke();

        _profilesItem = new WinForms.ToolStripMenuItem();

        _openConfigItem = new WinForms.ToolStripMenuItem();
        _openConfigItem.Click += (_, _) => OpenConfigRequested?.Invoke();

        _reloadItem = new WinForms.ToolStripMenuItem();
        _reloadItem.Click += (_, _) => ReloadConfigRequested?.Invoke();

        _exitItem = new WinForms.ToolStripMenuItem();
        _exitItem.Click += (_, _) => ExitRequested?.Invoke();

        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add(_showItem);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(_enabledItem);
        menu.Items.Add(_toggleModeItem);
        menu.Items.Add(_profilesItem);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(_openConfigItem);
        menu.Items.Add(_reloadItem);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(_exitItem);

        _notifyIcon = new WinForms.NotifyIcon
        {
            Icon = _desktopIcon,
            Text = "PadShell",
            Visible = true,
            ContextMenuStrip = menu
        };
        _notifyIcon.DoubleClick += (_, _) => ShowWindowRequested?.Invoke();

        ApplyLanguage();
    }

    /// <summary>Menü metinlerini aktif dile göre yeniler.</summary>
    public void ApplyLanguage()
    {
        _showItem.Text = L.T("Tray_Show");
        _enabledItem.Text = L.T("Tray_Enabled");
        _toggleModeItem.Text = L.T("Tray_ToggleMode");
        _profilesItem.Text = L.T("Tray_Profiles");
        _openConfigItem.Text = L.T("Tray_OpenConfig");
        _reloadItem.Text = L.T("Tray_Reload");
        _exitItem.Text = L.T("Tray_Exit");
    }

    /// <summary>Profil alt menüsünü yeniden kurar; aktif olan işaretlenir.</summary>
    public void SetProfiles(IEnumerable<string> names, string active)
    {
        _profilesItem.DropDownItems.Clear();
        foreach (string name in names)
        {
            var item = new WinForms.ToolStripMenuItem(name)
            {
                Checked = string.Equals(name, active, StringComparison.OrdinalIgnoreCase)
            };
            string captured = name;
            item.Click += (_, _) => ProfileSelected?.Invoke(captured);
            _profilesItem.DropDownItems.Add(item);
        }
    }

    public void UpdateState(PadMode mode, bool enabled)
    {
        _notifyIcon.Icon = !enabled ? _disabledIcon
            : mode == PadMode.Game ? _gameIcon : _desktopIcon;
        _notifyIcon.Text = !enabled ? "PadShell — off"
            : $"PadShell — {(mode == PadMode.Game ? "Game" : "Desktop")} Mode";
    }

    public void ShowBalloon(string title, string message) =>
        _notifyIcon.ShowBalloonTip(8000, title, message, WinForms.ToolTipIcon.Info);

    private static void FillRound(Drawing.Graphics g, Drawing.Brush brush,
        float x, float y, float w, float h, float r)
    {
        using var p = new Drawing.Drawing2D.GraphicsPath();
        float d = r * 2;
        p.AddArc(x, y, d, d, 180, 90);
        p.AddArc(x + w - d, y, d, d, 270, 90);
        p.AddArc(x + w - d, y + h - d, d, d, 0, 90);
        p.AddArc(x, y + h - d, d, d, 90, 90);
        p.CloseFigure();
        g.FillPath(brush, p);
    }

    /// <summary>Durum renkli kare + beyaz gamepad (D-pad + buton) — dosyasız, programatik ikon.</summary>
    private static Drawing.Icon MakeIcon(Drawing.Color color)
    {
        using var bitmap = new Drawing.Bitmap(32, 32); // 32px → tepside net downscale
        using (var g = Drawing.Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Drawing.Color.Transparent);

            // Durum renkli yuvarlatılmış kare (yeşil = Desktop, kırmızı = Game, gri = kapalı)
            using var bg = new Drawing.SolidBrush(color);
            FillRound(g, bg, 1, 1, 30, 30, 8);

            // Beyaz gamepad gövdesi (yatay kapsül)
            using var white = new Drawing.SolidBrush(Drawing.Color.White);
            FillRound(g, white, 4, 11, 24, 11, 5.5f);

            // Sol: D-pad (koyu artı) — asimetri "gamepad" okunmasını sağlar
            using var dark = new Drawing.SolidBrush(Drawing.Color.FromArgb(22, 22, 30));
            g.FillRectangle(dark, 7f, 15.5f, 7f, 2.2f);
            g.FillRectangle(dark, 9.4f, 13.1f, 2.2f, 7f);

            // Sağ: kırmızı buton (tema vurgusu)
            using var red = new Drawing.SolidBrush(Drawing.Color.FromArgb(229, 57, 53));
            g.FillEllipse(red, 20f, 14.5f, 4.2f, 4.2f);
        }

        IntPtr hIcon = bitmap.GetHicon();
        try
        {
            using var temp = Drawing.Icon.FromHandle(hIcon);
            return (Drawing.Icon)temp.Clone(); // handle'dan bağımsız kopya
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);

    public void Dispose()
    {
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
    }
}
