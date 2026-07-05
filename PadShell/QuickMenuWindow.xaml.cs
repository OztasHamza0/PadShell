using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PadShell.Services;

namespace PadShell;

/// <summary>
/// PS butonuna basılı tutunca açılan radyal (dairesel) hızlı menü — konsol dashboard
/// hissi. Sol analog yönüyle bir dilim seçilir. Hangi öğelerin görüneceği ve sırası
/// config'ten (QuickMenuItems) gelir; etiketler aktif dile göre gösterilir.
/// </summary>
public partial class QuickMenuWindow : Window
{
    private sealed record MenuAction(string Key, string LabelKey, string Glyph, Action Invoke);

    private readonly Dictionary<string, MenuAction> _all;
    private readonly List<MenuAction> _active = new();
    private readonly List<Border> _slots = new();
    private readonly List<TextBlock> _labels = new();
    private int _selected = -1;

    public event Action? CloseRequested;

    public QuickMenuWindow(Action showMainWindow, Action openKeyboard)
    {
        InitializeComponent();

        // Tüm olası eylemler; config bunlardan hangileri, hangi sırada gösterilecek belirler
        var list = new List<MenuAction>
        {
            new("switch",   "Qm_Switch",   "⇄", () => Chord(VirtualKeys.Alt, VirtualKeys.Tab)),
            new("taskview",  "Qm_TaskView", "🗔", () => Chord(VirtualKeys.Win, VirtualKeys.Tab)),
            new("desktop",   "Qm_Desktop",  "🖥", () => Chord(VirtualKeys.Win, VirtualKeys.D)),
            new("keyboard",  "Qm_Keyboard", "⌨", openKeyboard),
            new("padshell",  "Qm_PadShell", "⚙", showMainWindow),
            new("sleep",     "Qm_Sleep",    "🌙", () => Run("rundll32.exe", "powrprof.dll,SetSuspendState 0,1,0")),
            new("restart",   "Qm_Restart",  "⟳", () => Run("shutdown.exe", "/r /t 0")),
            new("shutdown",  "Qm_Shutdown", "⏻", () => Run("shutdown.exe", "/s /t 0")),
        };
        _all = list.ToDictionary(a => a.Key, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Config'teki anahtar sırasına göre gösterilecek dilimleri kurar.</summary>
    public void SetItems(IEnumerable<string> keys)
    {
        _active.Clear();
        foreach (string k in keys)
            if (_all.TryGetValue(k, out MenuAction? a) && !_active.Contains(a))
                _active.Add(a);
        if (_active.Count == 0) _active.Add(_all["padshell"]); // hiç yoksa en az bir öğe
        BuildSlots();
    }

    private void BuildSlots()
    {
        RootCanvas.Children.Clear();
        _slots.Clear();
        _labels.Clear();

        // Merkez daire + etiket (XAML'deki sabitler koddan yeniden eklenir)
        RootCanvas.Children.Add(new System.Windows.Shapes.Ellipse
        {
            Width = 120, Height = 120, Fill = new SolidColorBrush(Color.FromArgb(0xEE, 0x1B, 0x1B, 0x22)),
            Stroke = new SolidColorBrush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF)), StrokeThickness = 1
        });
        Canvas.SetLeft(RootCanvas.Children[0], 150);
        Canvas.SetTop(RootCanvas.Children[0], 150);
        RootCanvas.Children.Add(CenterLabel);

        const double cx = 210, cy = 210, radius = 140, size = 88;
        int n = _active.Count;

        for (int i = 0; i < n; i++)
        {
            double angle = -Math.PI / 2 + i * (2 * Math.PI / n);
            double x = cx + radius * Math.Cos(angle) - size / 2;
            double y = cy + radius * Math.Sin(angle) - size / 2;

            var glyph = new TextBlock
            {
                Text = _active[i].Glyph, FontSize = 26, Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center, FontFamily = new FontFamily("Segoe UI Symbol")
            };
            var label = new TextBlock
            {
                Text = L.T(_active[i].LabelKey), FontSize = 11, Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center,
                Margin = new Thickness(0, 2, 0, 0), MaxWidth = size - 6, TextWrapping = TextWrapping.Wrap
            };
            _labels.Add(label);

            var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            stack.Children.Add(glyph);
            stack.Children.Add(label);

            var slot = new Border
            {
                Width = size, Height = size, CornerRadius = new CornerRadius(size / 2),
                Background = new SolidColorBrush(Color.FromArgb(0xEE, 0x2A, 0x2A, 0x34)),
                BorderBrush = Brushes.Transparent, BorderThickness = new Thickness(3),
                Child = stack
            };
            Canvas.SetLeft(slot, x);
            Canvas.SetTop(slot, y);
            RootCanvas.Children.Add(slot);
            _slots.Add(slot);
        }
    }

    public void ShowMenu()
    {
        _selected = -1;
        UpdateVisual();

        var wa = SystemParameters.WorkArea;
        Left = wa.Left; Top = wa.Top; Width = wa.Width; Height = wa.Height;
        Show();
    }

    public void HideMenu() => Hide();

    public void PointStick(double x, double y)
    {
        double mag = Math.Sqrt(x * x + y * y);
        if (mag < 0.4) { _selected = -1; UpdateVisual(); return; }

        int n = _active.Count;
        if (n == 0) return;
        double sliceAngle = 2 * Math.PI / n;

        double screenAngle = Math.Atan2(-y, x);
        double fromTop = screenAngle + Math.PI / 2;
        _selected = ((int)Math.Round(fromTop / sliceAngle) % n + n) % n;
        UpdateVisual();
    }

    public void ActivateSelection()
    {
        if (_selected >= 0 && _selected < _active.Count)
        {
            try { _active[_selected].Invoke(); } catch { }
        }
        CloseRequested?.Invoke();
    }

    private void UpdateVisual()
    {
        for (int i = 0; i < _slots.Count; i++)
        {
            bool sel = i == _selected;
            _slots[i].BorderBrush = sel ? new SolidColorBrush(Color.FromRgb(0xE5, 0x39, 0x35)) : Brushes.Transparent;
            _slots[i].Background = new SolidColorBrush(sel
                ? Color.FromArgb(0xFF, 0x45, 0x45, 0x52)
                : Color.FromArgb(0xEE, 0x2A, 0x2A, 0x34));
        }
        CenterLabel.Text = _selected >= 0 && _selected < _active.Count ? L.T(_active[_selected].LabelKey) : "";
    }

    private static void Chord(ushort modifier, ushort key)
    {
        VirtualInputSender.KeyDown(modifier);
        VirtualInputSender.KeyTap(key);
        VirtualInputSender.KeyUp(modifier);
    }

    private static void Run(string file, string args)
    {
        try { Process.Start(new ProcessStartInfo(file, args) { UseShellExecute = true }); } catch { }
    }
}
