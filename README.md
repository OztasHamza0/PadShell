# 🎮 PadShell

**Control your entire Windows desktop with a game controller — console-style.**
No keyboard, no mouse. Perfect for a PC hooked up to a TV.

PadShell lets you navigate Windows, click buttons, type, switch windows and manage
the system entirely with an Xbox or PlayStation controller. When you launch a game,
it steps completely out of the way so the controller signal goes straight to the game.

> **TR:** Windows'u tamamen bir oyun koluyla yönet — konsol gibi. Klavye/fare gerekmez,
> TV'ye bağlı bir bilgisayar için idealdir. Oyun açıldığında PadShell kenara çekilir,
> kol sinyali doğrudan oyuna gider.

---

## ✨ Features

- **Two modes, automatic switching** — *Desktop Mode* turns controller input into UI
  navigation and a virtual mouse/keyboard; *Game Mode* goes fully passive so games get
  raw controller input with zero added latency. Switching is automatic (detects
  fullscreen games via the OS signal) with a manual fallback (**Select + Start**).
- **Xbox *and* PlayStation controllers** — XInput (Xbox) plus **direct HID reading of
  DualShock 4 / DualSense** (USB & Bluetooth), so PS controllers work even without
  DS4Windows. Button symbols adapt to the connected pad (✕ ○ □ △ vs A B X Y).
- **Button-by-button navigation** — D-pad moves between clickable UI elements (buttons,
  links, text fields) with a highlight box, powered by UI Automation. A = click,
  B = back.
- **Virtual mouse** — left stick moves the cursor (hold LT = precise, RT = fast),
  right stick scrolls, L3 = double click.
- **On-screen gamepad keyboard** — Turkish/English layouts, opens automatically when you
  enter a text field with the controller (configurable), or manually with **PS + R3**.
- **Radial quick menu** — hold the **PS button** to open a customizable radial menu:
  switch window, task view, desktop, keyboard, PadShell, sleep, restart, shut down.
  Works inside games too.
- **Media & system shortcuts** — hold **Select**: LT/RT = volume, LB/RB = track,
  A = play/pause, B = mute, X = show desktop, Y = task view.
- **Alt-Tab** — hold LB + tap RB.
- **Game library** — scans installed **Steam / Epic** games and any folder of cracked
  games, then launches them from the controller. Games remember their mode.
- **Profiles, themes, languages** — multiple profiles, dark/light theme,
  Turkish/English UI, button remapping, per-app mode rules, tray icon, auto-start.

---

## 📸 Screenshots

| Radial quick menu | Controls guide | Settings |
|---|---|---|
| ![Radial menu](photos/radial-menu.png) | ![Controls guide](photos/controls-guide.png) | ![Settings](photos/settings.png) |

---

## 🚀 Getting started

1. Download `PadShell.exe` from the [Releases](../../releases) page (single self-contained
   file — no installation needed) **or** build from source (below).
2. Run it. It lives in the system tray (green = Desktop, red = Game, grey = off).
3. Plug in a controller. For PlayStation pads, connect directly (USB/Bluetooth) —
   no DS4Windows required.
4. (Optional, for a TV box) Settings → **Start with Windows** + **Start minimized to tray**.

### Controls at a glance

| Input | Action |
|---|---|
| D-pad | Navigate clickable items |
| A / ✕ | Select · left click · type |
| B / ○ | Back · right click · backspace |
| Left stick | Move cursor (LT = precise, RT = fast) |
| Right stick | Scroll · L3 = double click |
| Hold LB + RB | Alt-Tab |
| Hold **PS** | Radial quick menu (works in games) |
| Hold **Select** + LT/RT · LB/RB · A/B/X/Y | Volume · track · media/system |
| Hold **Select + Start** (1s) | Toggle Desktop / Game mode |

The full, controller-symbol-aware guide is inside the app (**Controls Guide** tab).

---

## 🔨 Build from source

Requires the **.NET 10 SDK** on Windows.

```bash
git clone https://github.com/OztasHamza0/PadShell.git
cd PadShell
dotnet build PadShell/PadShell.csproj
dotnet run --project PadShell/PadShell.csproj
```

Publish a single-file, self-contained executable:

```bash
dotnet publish PadShell/PadShell.csproj -c Release -r win-x64 --self-contained \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish
```

### Tech

C# / .NET 10 · WPF · [FlaUI](https://github.com/FlaUI/FlaUI) (UI Automation) ·
[Vortice.XInput](https://github.com/amerkoleci/Vortice.Windows) ·
[HidSharp](https://www.zer7.com/software/hidsharp) (PlayStation HID) · Win32 `SendInput`.

---

## ⚠️ Notes

- The Windows **login / lock screen** runs on a protected "secure desktop" that no
  third-party app can reach — PadShell (like AMD, Steam, etc.) cannot operate there.
  For a console-style boot, use Windows auto-login, or a biometric login (fingerprint /
  Windows Hello), or a hardware controller-to-USB-HID adapter.
- If Steam is running it may capture the **PS button**; disable Steam's PlayStation
  controller support if there's a conflict.
- DualShock/DualSense require connecting **directly** (not through DS4Windows' HidHide),
  or DS4Windows in **Xbox 360 (X360)** output mode.

## 📄 License

[MIT](LICENSE) © 2026 Hamza Öztaş
