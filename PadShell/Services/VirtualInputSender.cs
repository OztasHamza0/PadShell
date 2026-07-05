using System.Runtime.InteropServices;

namespace PadShell.Services;

/// <summary>Sık kullanılan sanal tuş kodları.</summary>
public static class VirtualKeys
{
    public const ushort Back = 0x08;
    public const ushort Tab = 0x09;
    public const ushort Return = 0x0D;
    public const ushort Escape = 0x1B;
    public const ushort Alt = 0x12;  // VK_MENU
    public const ushort Win = 0x5B;  // VK_LWIN
    public const ushort D = 0x44;
    public const ushort VolumeMute = 0xAD;
    public const ushort VolumeDown = 0xAE;
    public const ushort VolumeUp = 0xAF;
    public const ushort MediaNext = 0xB0;
    public const ushort MediaPrev = 0xB1;
    public const ushort MediaPlayPause = 0xB3;
}

/// <summary>
/// Win32 SendInput ile sanal fare/klavye olayları gönderir.
/// Sadece Desktop Mode'da çağrılmalı — Game Mode'da hiçbir enjeksiyon yapılmaz.
/// Tüm metotlar thread-safe'tir (SendInput herhangi bir thread'den çağrılabilir).
/// </summary>
public static class VirtualInputSender
{
    /// <summary>Fareyi mevcut konumundan göreli olarak taşır.</summary>
    public static void MoveMouse(int dx, int dy)
        => SendMouse(dx, dy, 0, MOUSEEVENTF_MOVE);

    public static void MouseLeft(bool down)
        => SendMouse(0, 0, 0, down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP);

    public static void MouseRight(bool down)
        => SendMouse(0, 0, 0, down ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP);

    /// <summary>Dikey tekerlek. 120 = bir çentik; küçük değerler hassas kaydırma sağlar.</summary>
    public static void Wheel(int delta)
        => SendMouse(0, 0, unchecked((uint)delta), MOUSEEVENTF_WHEEL);

    /// <summary>Yatay tekerlek. Pozitif = sağa.</summary>
    public static void HorizontalWheel(int delta)
        => SendMouse(0, 0, unchecked((uint)delta), MOUSEEVENTF_HWHEEL);

    /// <summary>İmleci ekran koordinatına (piksel) taşır — UIA fallback tıklamaları için.</summary>
    public static void MoveMouseAbsolute(int screenX, int screenY)
    {
        int vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int vw = GetSystemMetrics(SM_CXVIRTUALSCREEN);
        int vh = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        if (vw <= 1 || vh <= 1) return;

        // Mutlak mod 0..65535 normalize koordinat ister (sanal masaüstü genelinde)
        int nx = (int)((screenX - vx) * 65535.0 / (vw - 1));
        int ny = (int)((screenY - vy) * 65535.0 / (vh - 1));
        SendMouse(nx, ny, 0, MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK);
    }

    public static void KeyDown(ushort vk) => SendKey(vk, up: false);

    public static void KeyUp(ushort vk) => SendKey(vk, up: true);

    public static void KeyTap(ushort vk)
    {
        KeyDown(vk);
        KeyUp(vk);
    }

    /// <summary>
    /// Karakteri KEYEVENTF_UNICODE ile gönderir — aktif klavye düzeninden
    /// bağımsız çalışır (Türkçe karakterler dahil her Unicode karakter).
    /// </summary>
    public static void SendUnicodeChar(char c)
    {
        var inputs = new INPUT[2];
        inputs[0] = new INPUT
        {
            type = INPUT_KEYBOARD,
            u = new InputUnion
            {
                ki = new KEYBDINPUT { wVk = 0, wScan = c, dwFlags = KEYEVENTF_UNICODE }
            }
        };
        inputs[1] = new INPUT
        {
            type = INPUT_KEYBOARD,
            u = new InputUnion
            {
                ki = new KEYBDINPUT { wVk = 0, wScan = c, dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP }
            }
        };
        SendInput(2, inputs, Marshal.SizeOf<INPUT>());
    }

    private static void SendKey(ushort vk, bool up)
    {
        var input = new INPUT
        {
            type = INPUT_KEYBOARD,
            u = new InputUnion
            {
                ki = new KEYBDINPUT
                {
                    wVk = vk,
                    wScan = 0,
                    dwFlags = up ? KEYEVENTF_KEYUP : 0,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero
                }
            }
        };
        SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
    }

    private static void SendMouse(int dx, int dy, uint mouseData, uint flags)
    {
        var input = new INPUT
        {
            type = INPUT_MOUSE,
            u = new InputUnion
            {
                mi = new MOUSEINPUT
                {
                    dx = dx,
                    dy = dy,
                    mouseData = mouseData,
                    dwFlags = flags,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero
                }
            }
        };
        SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
    }

    #region Win32

    private const uint INPUT_MOUSE = 0;
    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_UNICODE = 0x0004;
    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;
    private const uint MOUSEEVENTF_HWHEEL = 0x1000;
    private const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;
    private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;
    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion u;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    #endregion
}
