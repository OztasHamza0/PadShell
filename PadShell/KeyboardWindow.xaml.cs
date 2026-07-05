using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using PadShell.Services;

namespace PadShell;

/// <summary>
/// PadShell'in kendi gamepad klavyesi. WS_EX_NOACTIVATE sayesinde asla focus
/// çalmaz: karakterler, focus'u elinde tutan yazı alanına SendInput ile gider.
/// Görsel dil: tuşlar arasında animasyonla kayan seçim vurgusu, basışta küçülme
/// animasyonu ve özel tuşların üzerinde Xbox tarzı renkli kontrolcü rozetleri
/// (⌫ üstünde B, boşlukta X, Enter'da ☰ gibi). Düzen aktif dile göre seçilir.
/// </summary>
public partial class KeyboardWindow : Window
{
    public event Action? CloseRequested;

    /// <summary>Karakter/silme/boşluk gönderilince tetiklenir ("kullanıcı yazıyor" sinyali).</summary>
    public event Action? KeySent;

    private static readonly CultureInfo Turkish = CultureInfo.GetCultureInfo("tr-TR");
    private static readonly Brush KeyBrush = new SolidColorBrush(Color.FromRgb(0x2C, 0x2C, 0x36));
    private static readonly Brush SpecialKeyBrush = new SolidColorBrush(Color.FromRgb(0x24, 0x24, 0x2E));

    // Xbox yüz tuşu renkleri
    private static readonly Color XboxB = Color.FromRgb(0xC4, 0x28, 0x1C);
    private static readonly Color XboxX = Color.FromRgb(0x00, 0x63, 0xB1);
    private static readonly Color XboxY = Color.FromRgb(0xB8, 0x96, 0x00);
    // PlayStation yüz tuşu renkleri
    private static readonly Color PsCircle = Color.FromRgb(0xD1, 0x4A, 0x5F);
    private static readonly Color PsSquare = Color.FromRgb(0xC4, 0x52, 0xA0);
    private static readonly Color PsTriangle = Color.FromRgb(0x2F, 0xA9, 0x8A);
    private static readonly Color BadgeGray = Color.FromRgb(0x55, 0x55, 0x60);

    private bool _isPlayStation;

    private static readonly string[][] LettersPageTr =
    {
        new[] { "1", "2", "3", "4", "5", "6", "7", "8", "9", "0" },
        new[] { "q", "w", "e", "r", "t", "y", "u", "ı", "o", "p", "ğ", "ü" },
        new[] { "a", "s", "d", "f", "g", "h", "j", "k", "l", "ş", "i", "," },
        new[] { "z", "x", "c", "v", "b", "n", "m", "ö", "ç", ".", "?", "!" },
        new[] { "{shift}", "{sym}", "{space}", "{bksp}", "{enter}", "{close}" }
    };

    private static readonly string[][] LettersPageEn =
    {
        new[] { "1", "2", "3", "4", "5", "6", "7", "8", "9", "0" },
        new[] { "q", "w", "e", "r", "t", "y", "u", "i", "o", "p" },
        new[] { "a", "s", "d", "f", "g", "h", "j", "k", "l", "," },
        new[] { "z", "x", "c", "v", "b", "n", "m", ".", "?", "!" },
        new[] { "{shift}", "{sym}", "{space}", "{bksp}", "{enter}", "{close}" }
    };

    private static readonly string[][] SymbolsPage =
    {
        new[] { "1", "2", "3", "4", "5", "6", "7", "8", "9", "0" },
        new[] { "@", "#", "$", "%", "&", "*", "(", ")", "-", "_" },
        new[] { "=", "+", "/", "\\", ":", ";", "\"", "'", "<", ">" },
        new[] { "[", "]", "{", "}", "|", "~", "^", "€", "₺", "·" },
        new[] { "{shift}", "{sym}", "{space}", "{bksp}", "{enter}", "{close}" }
    };

    private sealed record KeyDef(string Cap, Border Ui, TextBlock Label);

    private readonly List<List<KeyDef>> _grid = new();
    private int _row, _col;
    private bool _shift;
    private bool _symbols;
    private bool _highlightPlaced; // ilk konumlama animasyonsuz yapılır

    public KeyboardWindow()
    {
        InitializeComponent();
        BuildPage();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        // Focus çalmama garantisi — klavyenin çalışma prensibinin temeli
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        SetWindowLong(hwnd, GWL_EXSTYLE, exStyle | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
    }

    public void ShowKeyboard()
    {
        _shift = false;
        _symbols = false;
        _row = 0;
        _col = 0;
        _highlightPlaced = false;
        BuildPage();

        Show();
        UpdateLayout();

        Rect workArea = SystemParameters.WorkArea;
        Left = workArea.Left + (workArea.Width - ActualWidth) / 2;
        Top = workArea.Bottom - ActualHeight - 16;

        UpdateSelectionVisual();
    }

    public void HideKeyboard() => Hide();

    /// <summary>Rozet sembollerini bağlı kola göre ayarlar (PlayStation ✕○□△ / Xbox ABXY).</summary>
    public void SetControllerType(bool isPlayStation)
    {
        if (_isPlayStation == isPlayStation) return;
        _isPlayStation = isPlayStation;
        if (IsVisible) BuildPage(); // açıkken kol değişirse rozetleri tazele
    }

    public void MoveSelection(int dx, int dy)
    {
        if (dy != 0)
        {
            _row = Math.Clamp(_row + dy, 0, _grid.Count - 1);
            _col = Math.Min(_col, _grid[_row].Count - 1);
        }
        if (dx != 0)
        {
            _col = Math.Clamp(_col + dx, 0, _grid[_row].Count - 1);
        }
        UpdateSelectionVisual();
    }

    public void PressSelected() => PressKey(_grid[_row][_col]);

    public void PressBackspace()
    {
        VirtualInputSender.KeyTap(VirtualKeys.Back);
        KeySent?.Invoke();
    }

    public void PressSpace()
    {
        VirtualInputSender.SendUnicodeChar(' ');
        KeySent?.Invoke();
    }

    public void PressEnter() => VirtualInputSender.KeyTap(VirtualKeys.Return);

    public void ToggleShift()
    {
        _shift = !_shift;
        RefreshLabels();
    }

    public void TogglePage()
    {
        _symbols = !_symbols;
        BuildPage();
        // Yeni sayfanın layout'u oturduktan sonra vurguyu taşı
        Dispatcher.BeginInvoke(UpdateSelectionVisual,
            System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void PressKey(KeyDef key)
    {
        AnimatePress(key.Ui);

        switch (key.Cap)
        {
            case "{shift}": ToggleShift(); return;
            case "{sym}": TogglePage(); return;
            case "{space}": PressSpace(); return;
            case "{bksp}": PressBackspace(); return;
            case "{enter}": PressEnter(); return;
            case "{close}": CloseRequested?.Invoke(); return;
        }

        string text = _shift ? key.Cap.ToUpper(ActiveCulture) : key.Cap;
        foreach (char c in text)
            VirtualInputSender.SendUnicodeChar(c);
        KeySent?.Invoke();

        if (_shift) // mobil klavye alışkanlığı: shift tek karakterlik
        {
            _shift = false;
            RefreshLabels();
        }
    }

    private CultureInfo ActiveCulture => L.Lang == "tr" ? Turkish : CultureInfo.InvariantCulture;

    private void BuildPage()
    {
        string[][] layout = _symbols ? SymbolsPage
            : L.Lang == "tr" ? LettersPageTr : LettersPageEn;

        KeysPanel.Children.Clear();
        _grid.Clear();

        foreach (string[] rowDef in layout)
        {
            var rowPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            var rowKeys = new List<KeyDef>();

            foreach (string cap in rowDef)
            {
                bool special = cap.Length > 1 && cap[0] == '{';

                var label = new TextBlock
                {
                    Text = CapLabel(cap),
                    Foreground = Brushes.White,
                    FontSize = special ? 15 : 18,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };

                // Özel tuşlarda kontrolcü rozeti: kullanıcı hangi fiziksel tuşun
                // bu işi yaptığını tuşun üzerinde görür
                UIElement content = label;
                if (special && BadgeFor(cap) is UIElement badge)
                {
                    var panel = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    panel.Children.Add(label);
                    panel.Children.Add(badge);
                    content = panel;
                }

                var keyBorder = new Border
                {
                    Width = CapWidth(cap),
                    Height = 48,
                    Margin = new Thickness(3),
                    CornerRadius = new CornerRadius(8),
                    Background = special ? SpecialKeyBrush : KeyBrush,
                    Child = content,
                    RenderTransformOrigin = new Point(0.5, 0.5),
                    RenderTransform = new ScaleTransform(1, 1)
                };

                var keyDef = new KeyDef(cap, keyBorder, label);
                keyBorder.MouseLeftButtonDown += (_, args) =>
                {
                    PressKey(keyDef); // fareyle de basılabilir (NOACTIVATE focus çalmaz)
                    args.Handled = true;
                };

                rowPanel.Children.Add(keyBorder);
                rowKeys.Add(keyDef);
            }

            KeysPanel.Children.Add(rowPanel);
            _grid.Add(rowKeys);
        }

        _row = Math.Min(_row, _grid.Count - 1);
        _col = Math.Min(_col, _grid[_row].Count - 1);

        HintText.Text = L.T("Kb_Hint");
    }

    /// <summary>
    /// Özel tuşun üzerine konacak kontrolcü rozetini üretir. Yüz tuşları bağlı kola
    /// göre değişir: DualShock ✕○□△ (kendi renkleriyle), Xbox A/B/X/Y. Büyük harf
    /// ve sembol için tetikler (Xbox LT/RT, PlayStation L2/R2) gösterilir.
    /// </summary>
    private UIElement? BadgeFor(string cap) => cap switch
    {
        "{bksp}" => MakeBadge(_isPlayStation ? "○" : "B", _isPlayStation ? PsCircle : XboxB),
        "{space}" => MakeBadge(_isPlayStation ? "□" : "X", _isPlayStation ? PsSquare : XboxX),
        "{close}" => MakeBadge(_isPlayStation ? "△" : "Y", _isPlayStation ? PsTriangle : XboxY),
        "{shift}" => MakeBadge(_isPlayStation ? "L2" : "LT", BadgeGray),
        "{sym}" => MakeBadge(_isPlayStation ? "R2" : "RT", BadgeGray),
        "{enter}" => MakeBadge(_isPlayStation ? "OPT" : "☰", BadgeGray),
        _ => null
    };

    private static UIElement MakeBadge(string text, Color color)
    {
        bool single = text.Length == 1; // ✕○□△ = kare rozet; L2/R2/OPT = geniş rozet

        // Sembol Viewbox içinde ölçeklenip HER İKİ eksende tam ortalanır —
        // ○ △ □ gibi farklı font metriklerine sahip glyph'ler kutuya oturur.
        var glyph = new TextBlock
        {
            Text = text,
            FontFamily = new FontFamily("Segoe UI Symbol"),
            FontWeight = FontWeights.Bold,
            Foreground = Brushes.White,
            TextAlignment = TextAlignment.Center,
            Padding = new Thickness(0),
            Margin = new Thickness(0)
        };

        var content = new Viewbox
        {
            Child = glyph,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MaxHeight = single ? 11 : 10
        };

        return new Border
        {
            Background = new SolidColorBrush(color),
            CornerRadius = new CornerRadius(10),
            Width = single ? 20 : double.NaN,
            MinWidth = 20,
            Height = 20,
            Margin = new Thickness(6, 0, 0, 0),
            Padding = single ? new Thickness(0) : new Thickness(6, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = content
        };
    }

    private string CapLabel(string cap) => cap switch
    {
        "{shift}" => _shift ? "⇧●" : "⇧",
        "{sym}" => _symbols ? "abc" : "?123",
        "{space}" => L.T("Kb_Space"),
        "{bksp}" => "⌫",
        "{enter}" => "↵",
        "{close}" => "✕",
        _ => _shift ? cap.ToUpper(ActiveCulture) : cap
    };

    private static double CapWidth(string cap) => cap switch
    {
        "{space}" => 220,
        "{shift}" or "{sym}" or "{bksp}" or "{enter}" or "{close}" => 86,
        _ => 50
    };

    private void RefreshLabels()
    {
        foreach (List<KeyDef> row in _grid)
            foreach (KeyDef key in row)
                key.Label.Text = CapLabel(key.Cap);
    }

    /// <summary>Seçim vurgusunu hedef tuşa animasyonla kaydırır.</summary>
    private void UpdateSelectionVisual()
    {
        if (_grid.Count == 0) return;
        Border key = _grid[_row][_col].Ui;
        if (key.ActualWidth <= 0) return; // layout henüz oturmadı

        const double pad = 2;
        Point pos = key.TranslatePoint(new Point(0, 0), SelCanvas);
        double x = pos.X - pad;
        double y = pos.Y - pad;
        double w = key.ActualWidth + pad * 2;
        double h = key.ActualHeight + pad * 2;

        if (!_highlightPlaced)
        {
            // İlk konumlama zıplamasın: animasyonsuz yerleştir
            _highlightPlaced = true;
            SelHighlight.BeginAnimation(Canvas.LeftProperty, null);
            SelHighlight.BeginAnimation(Canvas.TopProperty, null);
            SelHighlight.BeginAnimation(WidthProperty, null);
            SelHighlight.BeginAnimation(HeightProperty, null);
            Canvas.SetLeft(SelHighlight, x);
            Canvas.SetTop(SelHighlight, y);
            SelHighlight.Width = w;
            SelHighlight.Height = h;
            return;
        }

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var dur = TimeSpan.FromMilliseconds(130);
        SelHighlight.BeginAnimation(Canvas.LeftProperty, new DoubleAnimation(x, dur) { EasingFunction = ease });
        SelHighlight.BeginAnimation(Canvas.TopProperty, new DoubleAnimation(y, dur) { EasingFunction = ease });
        SelHighlight.BeginAnimation(WidthProperty, new DoubleAnimation(w, dur) { EasingFunction = ease });
        SelHighlight.BeginAnimation(HeightProperty, new DoubleAnimation(h, dur) { EasingFunction = ease });
    }

    /// <summary>Basılan tuşta kısa "içeri çök" animasyonu.</summary>
    private static void AnimatePress(Border key)
    {
        if (key.RenderTransform is not ScaleTransform scale) return;

        var anim = new DoubleAnimation(0.85, TimeSpan.FromMilliseconds(70))
        {
            AutoReverse = true,
            EasingFunction = new QuadraticEase()
        };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
    }

    #region Win32

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    #endregion
}
