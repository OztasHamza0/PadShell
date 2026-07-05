using System.Runtime.InteropServices;

namespace PadShell.Services;

/// <summary>
/// Fiziksel fare tıklamalarını VE klavye basışlarını izler (WH_MOUSE_LL + WH_KEYBOARD_LL).
/// SendInput ile bizim enjekte ettiğimiz sanal olaylar INJECTED bayrağı taşıdığı için
/// sayılmaz — böylece "bu odak değişimi gerçek fiziksel girişten mi kaynaklandı?"
/// sorusu kesin cevaplanır. Sanal klavye sadece KONTROLCÜ etkileşiminde açılsın diye:
/// fiziksel fare tıklaması ya da fiziksel klavye basışı (örn. Windows tuşu → arama)
/// sonrası açılmaz. Game Mode'da kancalar tamamen kaldırılır (Stop/Start).
/// UI thread'inde kurulmalıdır (mesaj döngüsü gerektirir).
/// </summary>
public sealed class PhysicalInputMonitor : IDisposable
{
    private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

    // GC delegate'leri toplamasın diye alanlarda tutulur
    private HookProc? _mouseProc;
    private HookProc? _keyboardProc;
    private IntPtr _mouseHook;
    private IntPtr _keyboardHook;

    private long _lastPhysicalClickTick;
    private long _lastPhysicalKeyTick;

    public void Start()
    {
        IntPtr module = GetModuleHandle(null);
        if (_mouseHook == IntPtr.Zero)
        {
            _mouseProc = MouseCallback;
            _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, module, 0);
        }
        if (_keyboardHook == IntPtr.Zero)
        {
            _keyboardProc = KeyboardCallback;
            _keyboardHook = SetWindowsHookEx(WH_KEYBOARD_LL, _keyboardProc, module, 0);
        }
    }

    public void Stop()
    {
        if (_mouseHook != IntPtr.Zero) { UnhookWindowsHookEx(_mouseHook); _mouseHook = IntPtr.Zero; }
        if (_keyboardHook != IntPtr.Zero) { UnhookWindowsHookEx(_keyboardHook); _keyboardHook = IntPtr.Zero; }
    }

    /// <summary>Son windowMs içinde GERÇEK fareyle tıklama yapıldı mı?</summary>
    public bool ClickedRecently(int windowMs) =>
        Environment.TickCount64 - Interlocked.Read(ref _lastPhysicalClickTick) < windowMs;

    /// <summary>Son windowMs içinde GERÇEK klavyeyle tuşa basıldı mı?</summary>
    public bool KeyPressedRecently(int windowMs) =>
        Environment.TickCount64 - Interlocked.Read(ref _lastPhysicalKeyTick) < windowMs;

    /// <summary>Fiziksel fare tıklaması VEYA klavye basışı — sanal klavye açma kararı için.</summary>
    public bool AnyRecently(int windowMs) =>
        ClickedRecently(windowMs) || KeyPressedRecently(windowMs);

    private IntPtr MouseCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            int msg = (int)wParam;
            if (msg is WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN)
            {
                var info = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                if ((info.flags & LLMHF_INJECTED) == 0) // enjekte değil = fiziksel fare
                    Interlocked.Exchange(ref _lastPhysicalClickTick, Environment.TickCount64);
            }
        }
        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private IntPtr KeyboardCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            int msg = (int)wParam;
            if (msg is WM_KEYDOWN or WM_SYSKEYDOWN)
            {
                var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                if ((info.flags & LLKHF_INJECTED) == 0) // enjekte değil = fiziksel klavye
                    Interlocked.Exchange(ref _lastPhysicalKeyTick, Environment.TickCount64);
            }
        }
        return CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
    }

    public void Dispose() => Stop();

    #region Win32

    private const int WH_MOUSE_LL = 14;
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_RBUTTONDOWN = 0x0204;
    private const int WM_MBUTTONDOWN = 0x0207;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const uint LLMHF_INJECTED = 0x00000001;
    private const uint LLKHF_INJECTED = 0x00000010;

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public int X;
        public int Y;
        public uint mouseData;
        public uint flags;
        public uint time;
        public UIntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public UIntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    #endregion
}
