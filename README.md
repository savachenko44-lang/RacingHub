# Racing Hub

[![CI](https://github.com/savachenko44-lang/RacingHub/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/savachenko44-lang/RacingHub/actions/workflows/ci.yml)

**English** | [Русский](README_RU.md)

Racing Hub is a free application with open source code for configuring
FFBeast steering wheel bases on Windows. Connect your base, adjust its
settings, watch the wheel angle and force feedback live, and keep several
ready-made setups as presets you can switch between in seconds. Racing Hub
also works with Racing Pedals load-cell pedals (see below).

Racing Hub is an independent project by Sava. It is not an official FFBeast
application and is not affiliated with FFBeast.

![Main settings](docs/screenshots/main.png)

*Screenshots show demonstration data on simulated devices.*

## What Racing Hub can do

- **All wheel base settings in one place**
  - *Main Settings* — the live steering angle, total force feedback strength,
    power limit, and rotation angle (360° / 540° / 720° / 900° or any value
    you type in), plus a Center button that redefines the wheel center.
  - *FFB Effects* — twelve detailed effects parameters (spring, damping,
    friction, periodic effects and more).
  - *Engineering* — motor, encoder, direction and calibration settings for
    advanced users, with one warning per connection for the five high-risk
    settings (Braking Limit, Pole Pairs, Encoder CPR, P Gain, I Gain).
  - *Periphery* — GPIO pins, SPI extension settings, button modes and analog
    axes for buttons and extra controls wired to the controller. Braking PWM
    can be assigned to GPIO8 on PRO with a warning; other pins keep their
    existing safety restrictions.
![FFB Effects](docs/screenshots/effects.png)

- **Live force feedback graph** — a real-time chart of the force the wheel
  is producing while you drive (and a live wheel position display).
- **Presets for every occasion**
  - See exactly how a preset differs from your current base settings before
    applying it.
  - Switch presets in one click, including quick selection on the main page.
  - The app automatically recognizes which preset is currently active.
  - Create, update, rename, duplicate, delete, import and export presets as
    files — handy for sharing setups with friends or keeping per-game
    configurations. Rename/duplicate/delete are in the preset card context
    menu.
  - If a preset changes Power Limit, the app asks whether to keep the current
    limit and apply the other settings or to change it; cancelling cancels
    applying the preset, and the saved preset is not modified.
- **Games and automatic presets**
  - Add games (name and EXE path) in Settings, edit or delete them, and bind
    presets through context menus. One preset can be bound to several games;
    one game has one preset. Replacing a binding asks for confirmation, and
    deleting a game or preset clears its bindings. A green dot shows a
    running configured game.
  - Optional *Auto-apply presets* (off by default): when a bound game starts,
    its preset is applied once automatically. Auto-apply skips when another
    configured game is already running, the base is not connected or busy,
    or another operation or dialog is active; reasons are written to
    Diagnostics. It does not retry or roll back.
  - Power Limit is changed by auto-apply only with explicit permission for a
    specific game, preset and value. Without it, other settings are applied
    and Power Limit stays unchanged. Changing the preset's limit or the bound
    game cancels the permission. A Windows notification reports a successful
    auto-apply while the window is minimized or in the tray.
- **Save & Reboot** — changes are applied right away; press *Save & Reboot*
  in the footer whenever you want them stored in the controller for good.
  The footer always shows whether you have unsaved changes, including changes
  staged for after Save/reboot. Save is confirmed only after the expected
  reboot/reconnect with the same device and matching settings; timeouts or a
  different device show a clear error instead of a false "Saved". After a
  critical write error, editing is locked until a safe recovery is confirmed
  (or until restart); the failed command is never retried automatically.
  Unusual values can be repaired without being blocked, and after reconnect
  the app shows the controller's actual state without resending anything.
- **Diagnostics page** — connection status, firmware and license info, and a
  journal of recent events (up to 1000 entries). Write results, preset stops
  and update-check results (including failure reasons) are recorded;
  technical details are kept here, and absolute file paths are masked in
  Diagnostics entries about preset errors. You can copy a full report to
  share when asking for help.
- **Application settings, tray and autostart** — a dedicated Settings page
  with English and Russian switched instantly without restarting; independent
  options (off by default): start with Windows, start in the tray, minimize
  to tray, close to tray. The tray icon (shown when any tray option is on)
  has Open, Center wheel and Exit; double-click opens the window. Starting
  the app again restores the existing window, including one hidden in the
  tray. A compact welcome window appears only when no existing user profile
  is found; updates keep the saved language and settings.
- **Wheel centering from keyboard or controller** — assign a key combination
  (Ctrl/Alt/Shift + key; single keys, single modifiers and system-reserved
  combinations are not allowed) or a game controller button (hold for
  2 seconds) in Settings. Works while Racing Hub is in the background or
  tray and does not suppress input; centering is allowed only when the base
  is connected, telemetry is up to date and the wheel is stationary, and is
  cancelled on wheel movement or base disconnect/reconnect.
![Settings](docs/screenshots/settings.png)
- **Protected settings and files** — if the settings file is damaged, the app
  keeps it and offers an explicit choice to restore the previous backup, use
  defaults or exit; a newer incompatible settings file is never overwritten.
  If the preset library was changed outside the app, the app detects it
  instead of overwriting it. Existing 0.3.0 settings load automatically. The
  window is not closed while controller or pedal operations are active.
- **Interface and performance** — the steering wheel has a new look (logo,
  hub, spokes, angle indicator), calibration dialogs are complete in RU/EN,
  and window resizing is smoother. Error messages are localized while
  technical details stay in Diagnostics.
- **Optional Racing Pedals support** — see the next section.

![Presets](docs/screenshots/presets.png)

## Supported hardware

- **FFBeast wheel bases (Light and PRO licenses).** Support for both licenses has been verified on real hardware.
- Available settings depend on the controller's capabilities and license. Racing Hub does not restrict parameter editing based on the firmware version number. Compatibility with all firmware versions is not guaranteed.
- Every write is verified by reading the value back, and the controller's actual value is always shown to you. Settings your license does not support are shown disabled or locked — Racing Hub never bypasses the controller's own restrictions. Editing, presets and Save depend on protocol, license and safety checks.
- **Windows 11 (64-bit)** is the tested operating system. Windows 10 has not
  been tested. The minimum window client area is 1280×720 and is calculated
  for the current display scaling; resizing is smooth, and the main window
  uses the standard dark Windows frame.

## Racing Pedals (optional)

Racing Pedals is an independent, optional module: brake and throttle pedals
with load cells (they measure the force you apply, not just the position),
built around an STM32F103 controller with two HX711 modules and running
firmware **2.0.0**. The pedals connect over USB as a standard game controller
and work with or without Racing Hub.

When compatible pedals are connected, Racing Hub shows a dedicated page where
you can:

- calibrate both pedals — zero point, brake maximum and gas maximum, guided
  step by step on screen in RU/EN;
- adjust the dead zones for brake and throttle;
- shape the pedal response with nine-point curves or ready-made curve presets
  (sprint, trail braking, linear gas and others), and save your own presets.

Connection, calibration and curve editing are handled safely: timeouts and
disconnects during writes or calibration are handled, corrupt or out-of-order
data is ignored, and reconnects show the actual state without resetting
settings. Controls do not flicker during writes; rapid edits are queued and
the latest value is applied. When the pedals are disconnected, the page shows
dashes and an empty curve graph; reconnecting restores the values and curve.
A damaged or zero-byte curve file is not silently overwritten, and editing a
curve does not reset the selected preset.

The standalone pedal application, the firmware itself, wiring diagrams and
build instructions are in a separate repository:
<https://github.com/savachenko44-lang/racing-pedals-stm32>

![Racing Pedals](docs/screenshots/pedals.png)

## Installation and launch

Download the latest release from
[GitHub Releases](https://github.com/savachenko44-lang/RacingHub/releases).
Version 0.4.0 is available in two variants built from the same application
build:

- **Installer** — `RacingHub-0.4.0-win-x64-Setup.exe`. Installs Racing Hub
  for the current user without administrator rights, creates a Start menu
  shortcut and optionally a desktop shortcut, and can be removed through
  Windows "Installed apps". The app is not launched automatically after
  installation.
- **Portable** — `RacingHub-0.4.0-win-x64.zip`. Unzip it into any folder and
  run `RacingHub.exe`; no installation is needed and everything required is
  inside the archive.

Racing Hub executables and the installer **have no digital signature**, so
Windows SmartScreen may show a warning on first launch. If you trust the
download, choose **More info → Run anyway**. Each release publishes SHA-256
checksums (`.sha256` files next to the downloads) so you can verify file
integrity; a checksum confirms the file is intact, not the publisher's
identity.

### User data

Both variants store settings, presets, game bindings, pedal curves and other
user data in the same folder:

```
%LOCALAPPDATA%\RacingHub
```

This data is preserved when you update or uninstall the application. To
remove the portable version, delete its folder. To remove the installed
version, uninstall it through Windows (the app files, shortcuts and the
autostart entry pointing to the installed copy are removed; user data is
kept). To start with a completely clean slate, delete
`%LOCALAPPDATA%\RacingHub` manually.

## Updating from 0.3.0

1. Close Racing Hub.
2. Download the 0.4.0 installer or portable ZIP.
3. Install 0.4.0 with `Setup.exe`, or extract the portable ZIP into a new
   folder (a new folder is recommended for the portable version). Both
   variants share the same user data, so you can switch between them freely.
4. Launch Racing Hub 0.4.0. Existing settings, presets and pedal curves are
   loaded automatically — no manual migration is needed. Your language and
   other settings are preserved, and the first-run welcome window is not
   shown for an existing profile.
5. If "Start with Windows" was enabled in 0.3.0, launch the new version once:
   the autostart entry is updated to the current executable path. After
   updating the portable version or switching to the installer, the old
   portable folder can be deleted.

**Important:** after upgrading to Racing Hub 0.4.0, do not run older versions without backing up your application settings. Older versions may overwrite the settings file and remove parameters introduced in 0.4.0.

## Updates

Racing Hub checks GitHub Releases for a newer stable version automatically
when it starts, and you can check manually at any time on the About page.
If a newer version exists, a small notice appears in the menu above
"Diagnostics". The app only informs you — it never downloads or installs
anything on its own; updating is always a manual download from the release
page. Detailed changes and installation instructions are in the release
notes (`docs/RELEASE_NOTES_0.4.0.md` in the source repository).

## Support the project and feedback

Racing Hub is free and open source. If it is useful to you, you can support
its development voluntarily via Monobank (the "Support development" button
on the About page):
<https://send.monobank.ua/jar/6XMtasksAb>

Found a bug or have a question? Please use
[GitHub Issues](https://github.com/savachenko44-lang/RacingHub/issues) or the
**Report a problem** button on the Diagnostics page. Nothing is ever sent
automatically — you always write the report yourself.

## License and credits

MIT — see [LICENSE](LICENSE). Third-party components and their licenses are
listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

Official FFBeast documentation: <https://ffbeast.github.io/docs/>

---
*Developed by Sava*
