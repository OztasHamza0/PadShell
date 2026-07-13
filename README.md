# 🎮 PadShell

**Control your entire Windows desktop with a game controller — console-style.**
No keyboard, no mouse. Perfect for a PC hooked up to a TV.

PadShell lets you navigate Windows, click buttons, type, switch windows and manage
the system entirely with an Xbox or PlayStation controller. When you launch a game,
it steps completely out of the way so the controller signal goes straight to the game.

And when that game is a racing game, PadShell turns the pad itself into a
**[steering wheel](#-motion-steering)** — you grab it and turn it, and the car turns with it.

> **TR:** Windows'u tamamen bir oyun koluyla yönet — konsol gibi. Klavye/fare gerekmez,
> TV'ye bağlı bir bilgisayar için idealdir. Oyun açıldığında PadShell kenara çekilir,
> kol sinyali doğrudan oyuna gider. Yarış oyunlarında ise kolun kendisi
> **direksiyona** dönüşür: kolu çevirirsin, araba döner.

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
- **Motion steering** — hold the pad like a wheel and turn it; the car turns with it.
  A **true absolute angle**, not the usual gyro-rate trick. [Details below.](#-motion-steering)
- **Game library** — scans installed **Steam / Epic** games and any folder of cracked
  games, then launches them from the controller. Games remember their mode.
- **Profiles, themes, languages** — multiple profiles, dark/light theme,
  Turkish/English UI, button remapping, per-app mode rules, tray icon, auto-start.

---

## 🏎️ Motion steering

Driving an F1 game with a thumbstick is miserable. So PadShell reads the DualShock 4's
motion sensors, works out **how far you have physically turned the pad**, and feeds that
angle to a **virtual Xbox 360 pad** as left-stick X. The game just sees an ordinary
controller — there is nothing to configure in-game.

The hard part is that it is a **real, absolute angle**:

- **Hold the pad turned and the car stays turned.** Almost every gyro-to-stick tool out
  there maps angular *velocity* to the stick, so the moment you stop moving the pad the car
  straightens out by itself. Here the angle is what matters, exactly like a real wheel.
- **Turn past 180°** if you want. No 90° flip, no wrap-around.
- **Tilt the pad and the steering does not move.** Lean it forward, sideways, lift it off
  your lap — only rotation *about your wheel axis* counts; everything else is thrown away.
- **The zero point cannot drift.** While you are only turning the wheel, gravity gives the
  true angle, so any error the gyro built up is erased. Set the pad down, pick it up again,
  and it comes back to where it was.

### Using it

1. Open the **Racing** page and press **Calibrate**. Four steps, each advancing on its own —
   just do what the screen says. It measures *your* rotation axis, *your* zero, and how far
   *your* wrists actually turn, then sets full lock to that. A bad sweep is rejected, not
   silently accepted.
2. Pick your game in the profile list and tick **auto-enable**. Steering now switches itself
   on when the game comes to the front, and off when you leave it.
3. Drive. If it ever feels off-centre, hold the pad straight and **click the touchpad** —
   instant recenter. (The touchpad is not an Xbox button, so it never reaches the game.)

### Per-game feel

| Setting | What it does |
|---|---|
| **Full lock** | How far *you* physically turn to reach 100% steering. Wrists only go so far — set it to what is comfortable (F1 is happy around 60–90°). |
| **Deadzone** | Dead band around centre, so a shaky hand does not weave the car. |
| **Expo** | Softer near centre, sharper at the ends. |
| **Anti-deadzone** | Most games ignore the first ~10% of stick travel. This reclaims it — so the wheel bites the instant you turn. Use this **or** the game's own deadzone setting, never both. |
| **Gravity lock** | Keeps the zero point from drifting. Leave it on. |
| **Haptics** | The pad buzzes more the further you are from centre, with a click as you cross it. Feel, not force feedback — the pad's motors physically **cannot** push a wheel back to centre. |

**Requires [ViGEmBus](https://github.com/nefarius/ViGEmBus/releases)** (it provides the
virtual pad). Everything else in PadShell works without it.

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
5. (Optional, for racing) Install [ViGEmBus](https://github.com/nefarius/ViGEmBus/releases),
   then see [Motion steering](#-motion-steering).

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
| **Touchpad** (while steering) | Recenter the wheel |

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
[HidSharp](https://www.zer7.com/software/hidsharp) (PlayStation HID, IMU and rumble) ·
[ViGEm](https://github.com/nefarius/ViGEm.NET) (virtual pad for steering) ·
Win32 `SendInput`.

Steering maths lives in `Services/SteeringService.cs`: a Mahony filter fuses gyro and
accelerometer into a quaternion, a swing-twist decomposition about the measured wheel axis
extracts the steering and throws away the tilt, a zero-rate update kills the gyro's bias, and
a gravity lock pins the zero point so it cannot drift. The file explains *why* each piece is
there — every one of them exists because a measured failure demanded it.

---

## ⚠️ Notes

- The Windows **login / lock screen** runs on a protected "secure desktop" that no
  third-party app can reach — PadShell (like AMD, Steam, etc.) cannot operate there.
  For a console-style boot, use Windows auto-login, or a biometric login (fingerprint /
  Windows Hello), or a hardware controller-to-USB-HID adapter.
- If Steam is running it may capture the **PS button**; disable Steam's PlayStation
  controller support if there's a conflict.
- **Xbox pads** work in games as-is. **DualShock / DualSense** are read natively by PadShell,
  but a game that only speaks XInput still needs something to present the pad as an Xbox one —
  DS4Windows, or Steam Input. PadShell itself does this while **steering mode** is on (that is
  what the virtual pad is), so for a racing game you do not need DS4Windows at all. If you run
  both at once they will fight over the pad's rumble; close DS4Windows before racing.

## 📄 License

[MIT](LICENSE) © 2026 Hamza Öztaş
