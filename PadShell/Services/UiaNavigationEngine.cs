using System.Diagnostics;
using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Conditions;
using FlaUI.Core.Definitions;
using FlaUI.Core.EventHandlers;
using FlaUI.UIA3;

namespace PadShell.Services;

/// <summary>Navigasyon hedefi: canlı UIA element referansı + taramada okunan bilgiler.</summary>
public sealed class NavElement
{
    public required AutomationElement Element { get; init; }
    public required System.Drawing.Rectangle Rect { get; init; }
    public required ControlType ControlType { get; init; }
    public string Name { get; init; } = "";

    public double CenterX => Rect.X + Rect.Width / 2.0;
    public double CenterY => Rect.Y + Rect.Height / 2.0;
}

public sealed record ScanResult(
    IntPtr Hwnd,
    IReadOnlyList<NavElement> Elements,
    TimeSpan Duration,
    bool Truncated);

/// <summary>
/// FlaUI (UIA3) ile aktif penceredeki tıklanabilir/odaklanabilir elementleri tarar,
/// spatial navigation için komşu seçimi yapar ve elementleri UIA pattern'leriyle
/// (gerekirse fare fallback'iyle) aktive eder.
/// Tarama pahalı olduğundan her zaman arka plan thread'inde çağrılmalı;
/// CacheRequest ile tüm özellikler tek round-trip'te çekilir.
/// </summary>
public sealed class UiaNavigationEngine : IDisposable
{
    private const int MaxElements = 400; // tarama bütçesi — Chromium ağaçları devasa olabilir

    private readonly UIA3Automation _automation = new();
    private FocusChangedEventHandlerBase? _focusHandler;

    private static readonly ControlType[] NavigableTypes =
    {
        ControlType.Button, ControlType.Edit, ControlType.CheckBox, ControlType.RadioButton,
        ControlType.Hyperlink, ControlType.ListItem, ControlType.TabItem, ControlType.MenuItem,
        ControlType.ComboBox, ControlType.TreeItem, ControlType.SplitButton
    };

    public Task<ScanResult> ScanAsync(IntPtr hwnd) => Task.Run(() => Scan(hwnd));

    private ScanResult Scan(IntPtr hwnd)
    {
        var sw = Stopwatch.StartNew();
        var elements = new List<NavElement>();
        bool truncated = false;

        try
        {
            AutomationElement root = _automation.FromHandle(hwnd);
            System.Drawing.Rectangle winRect = root.Properties.BoundingRectangle.ValueOrDefault;

            ConditionFactory cf = _automation.ConditionFactory;
            ConditionBase condition = cf.ByControlType(NavigableTypes[0]);
            for (int i = 1; i < NavigableTypes.Length; i++)
                condition = condition.Or(cf.ByControlType(NavigableTypes[i]));

            // CacheRequest: özellikler tek seferde çekilir, element başına
            // process'ler arası round-trip yapılmaz (performansın anahtarı)
            var cache = new CacheRequest
            {
                TreeScope = TreeScope.Element,
                AutomationElementMode = AutomationElementMode.Full // Invoke için canlı referans lazım
            };
            cache.Add(_automation.PropertyLibrary.Element.BoundingRectangle);
            cache.Add(_automation.PropertyLibrary.Element.ControlType);
            cache.Add(_automation.PropertyLibrary.Element.Name);
            cache.Add(_automation.PropertyLibrary.Element.IsOffscreen);

            AutomationElement[] found;
            using (cache.Activate())
            {
                found = root.FindAll(TreeScope.Descendants, condition);

                foreach (AutomationElement el in found)
                {
                    if (elements.Count >= MaxElements) { truncated = true; break; }

                    try
                    {
                        if (el.Properties.IsOffscreen.ValueOrDefault) continue;

                        System.Drawing.Rectangle rect = el.Properties.BoundingRectangle.ValueOrDefault;
                        if (rect.Width <= 0 || rect.Height <= 0) continue;
                        if (!winRect.IsEmpty && !rect.IntersectsWith(winRect)) continue;

                        elements.Add(new NavElement
                        {
                            Element = el,
                            Rect = rect,
                            ControlType = el.Properties.ControlType.ValueOrDefault,
                            Name = el.Properties.Name.ValueOrDefault ?? ""
                        });
                    }
                    catch
                    {
                        // element tarama sırasında yok olmuş olabilir — atla
                    }
                }
            }
        }
        catch
        {
            // pencere kapanmış/erişilemez olabilir — boş sonuç döndür
        }

        sw.Stop();
        return new ScanResult(hwnd, elements, sw.Elapsed, truncated);
    }

    /// <summary>
    /// Verilen yöndeki en iyi komşuyu seçer: yön konisi + dik sapma cezası.
    /// Komşu yoksa mevcut index döner. dirX/dirY eksenel birim yön olmalıdır.
    /// </summary>
    public static int FindNeighbor(IReadOnlyList<NavElement> elements, int fromIndex, int dirX, int dirY)
    {
        NavElement current = elements[fromIndex];
        double bestScore = double.MaxValue;
        int bestIndex = fromIndex;

        for (int i = 0; i < elements.Count; i++)
        {
            if (i == fromIndex) continue;

            double vx = elements[i].CenterX - current.CenterX;
            double vy = elements[i].CenterY - current.CenterY;

            double projection = vx * dirX + vy * dirY;      // yön boyunca mesafe
            if (projection < 1) continue;                    // geride/aynı hizada olanlar elenir

            double orthogonal = Math.Abs(vx * dirY) + Math.Abs(vy * dirX); // dik sapma
            if (orthogonal > projection * 2.5) continue;     // koni dışı (çapraz kaymayı önler)

            double score = projection + orthogonal * 2;      // dik sapma daha ağır cezalandırılır
            if (score < bestScore)
            {
                bestScore = score;
                bestIndex = i;
            }
        }

        return bestIndex;
    }

    /// <summary>Verilen ekran noktasına en yakın elementin index'ini döner (-1 = liste boş).</summary>
    public static int FindNearest(IReadOnlyList<NavElement> elements, double x, double y)
    {
        double best = double.MaxValue;
        int bestIndex = -1;
        for (int i = 0; i < elements.Count; i++)
        {
            double dx = elements[i].CenterX - x;
            double dy = elements[i].CenterY - y;
            double dist = dx * dx + dy * dy;
            if (dist < best)
            {
                best = dist;
                bestIndex = i;
            }
        }
        return bestIndex;
    }

    /// <summary>
    /// Element yazı yazılabilir bir alan mı? Düz Edit'in yanında Chromium'un web
    /// kutuları da yakalanır: örn. YouTube araması role=combobox olarak bildirilir —
    /// yazılabilir olduğunu ValuePattern'in varlığı ve salt-okunur olmaması söyler.
    /// </summary>
    public static bool IsTextInput(AutomationElement element, ControlType controlType)
    {
        if (controlType == ControlType.Edit) return true;

        if (controlType == ControlType.ComboBox)
        {
            try
            {
                var value = element.Patterns.Value.PatternOrDefault;
                if (value != null && !value.IsReadOnly.ValueOrDefault) return true;
            }
            catch
            {
                // pattern okunamadı — yazı alanı sayma
            }
        }

        return false;
    }

    /// <summary>
    /// Elementi aktive eder. Öncelik: yazı alanıysa focus → Invoke → SelectionItem →
    /// Toggle → ExpandCollapse → gerçek fare tıklaması (pattern desteklemeyen
    /// custom-render uygulamalar için fallback).
    /// </summary>
    public (string Method, bool IsTextInputField) Activate(NavElement navElement)
    {
        try
        {
            if (IsTextInput(navElement.Element, navElement.ControlType))
            {
                // Yazı alanı gerçek focus ister — sanal klavye buna bağlanır
                navElement.Element.Focus();
                return ("focus (text field)", true);
            }

            var invoke = navElement.Element.Patterns.Invoke.PatternOrDefault;
            if (invoke != null) { invoke.Invoke(); return ("InvokePattern", false); }

            var selectionItem = navElement.Element.Patterns.SelectionItem.PatternOrDefault;
            if (selectionItem != null) { selectionItem.Select(); return ("SelectionItemPattern", false); }

            var toggle = navElement.Element.Patterns.Toggle.PatternOrDefault;
            if (toggle != null) { toggle.Toggle(); return ("TogglePattern", false); }

            var expand = navElement.Element.Patterns.ExpandCollapse.PatternOrDefault;
            if (expand != null) { expand.Expand(); return ("ExpandCollapsePattern", false); }
        }
        catch
        {
            // pattern çağrısı başarısız — fare fallback'ine düş
        }

        // Fallback: elementin merkezine gerçek fare tıklaması
        int cx = (int)navElement.CenterX;
        int cy = (int)navElement.CenterY;
        VirtualInputSender.MoveMouseAbsolute(cx, cy);
        VirtualInputSender.MouseLeft(down: true);
        VirtualInputSender.MouseLeft(down: false);
        return ("mouse fallback", false);
    }

    /// <summary>
    /// Sistem genelinde focus değişimlerini izler; yeni odaklanan elementin yazı
    /// alanı (Edit) olup olmadığını bildirir. Callback UIA'nın kendi thread'inde
    /// gelir — UI'a dokunacak aboneler Dispatcher'a marshal etmelidir.
    /// </summary>
    public void StartFocusTracking(Action<bool> onFocusChanged)
    {
        _focusHandler = _automation.RegisterFocusChangedEvent(element =>
        {
            try
            {
                ControlType controlType = element.Properties.ControlType.ValueOrDefault;
                onFocusChanged(IsTextInput(element, controlType));
            }
            catch
            {
                // element focus event'i işlenene kadar yok olmuş olabilir
            }
        });
    }

    /// <summary>
    /// Şu anda GERÇEKTEN odakta olan element bir yazı alanı mı? Chromium fare
    /// hover'ında sahte focus-changed olayları yayınlar (gerçek odak yerinde
    /// durduğu halde) — kapatma kararından önce bu metotla doğrulanır.
    /// </summary>
    public bool FocusedElementIsTextInput()
    {
        try
        {
            AutomationElement? focused = _automation.FocusedElement();
            if (focused == null) return false;
            return IsTextInput(focused, focused.Properties.ControlType.ValueOrDefault);
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (_focusHandler != null)
            _automation.UnregisterFocusChangedEvent(_focusHandler);
        _automation.Dispose();
    }
}
