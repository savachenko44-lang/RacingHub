# FFBeast Racing Hub

[![CI](https://github.com/savachenko44-lang/RacingHub/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/savachenko44-lang/RacingHub/actions/workflows/ci.yml)

**English** | [Русский](README_RU.md)

FFBeast Racing Hub is a free application with open source code for configuring
FFBeast steering wheel bases on Windows. Connect your base, adjust its
settings, watch the wheel angle and force feedback live, and keep several
ready-made setups as presets you can switch between in seconds. The app also
works with Racing Pedals load-cell pedals (see below).

FFBeast Racing Hub is an independent project by Sava. It is not an official
FFBeast application and is not affiliated with FFBeast.

![Main page](docs/screenshots/main.png)

*Screenshots show demonstration data on simulated devices.*

## What FFBeast Racing Hub can do

- **Modern interface** — a graphite theme with blue accents, unified adaptive
  control styles, light outline icons and a new navigation structure: Main,
  Base Settings, Periphery, Profiles, Pedals on top, with Diagnostics,
  Settings and About at the bottom. The interface is available in Russian and
  English and switches language instantly without a restart.
- **Main page** — live steering wheel angle with the wheel image, a Center
  button, rotation range with a slider and an exact numeric field, quick preset
  selection and a force feedback graph for the last 20 seconds. Total FFB
  strength is on the Effects tab, while Power Limit is in Engineering settings.
- **Base Settings**
  - *FFB Effects* — force feedback parameters: total force, built-in spring,
    static and dynamic damping, soft stop and DirectX effects.
  - *Engineering* — motor, encoder, direction and calibration settings for
    advanced users; Power Limit is set as a percentage. Changing any of five
    high-risk settings (Braking Limit, Pole Pairs, Encoder CPR, P Gain, I Gain)
    shows one warning per connection.
  - *Backup & Restore* — create a JSON backup of the available wheel base
    settings and restore from it. A confirmation is shown before restoring and
    the result afterwards: success or a list of parameters that were not
    restored. The backup contains wheel base and periphery settings; app
    settings, Racing Pedals, license and firmware are not included. Restore
    uses the normal safe write path and does not save to controller flash
    automatically — use Save & Reboot for that.
- **Periphery** — GPIO pins, SPI extension settings, button modes and analog
  axes for buttons and extra controls wired to the controller. Available tabs
  depend on the controller capabilities and license; Light uses the Z0 panel.
  Braking PWM can be assigned to GPIO8 on PRO with a warning; other pins keep
  their existing safety restrictions.
- **Profiles → Presets**
  - Search the preset list by name.
  - Compare every preset field with the current base settings; differences
    are highlighted by colour, without numeric counters.
  - Switch presets in one click, including quick selection on the main page;
    the app automatically recognizes the active preset.
  - Create, update from the base, apply, import and export presets as files.
    Rename, duplicate and delete are in the preset card context menu on right
    click.
  - If a preset changes Power Limit, the app asks whether to keep the current
    limit and apply the other settings or to change it; cancelling cancels
    applying the preset, and the saved preset is not modified.
- **Profiles → Games**
  - Add games (name and EXE path), edit or delete them; the game icon is
    extracted from the EXE locally (the EXE is not launched, no network is
    used), with a neutral placeholder when no resource is available.
  - Bind a preset directly in the game row; one preset can be bound to several
    games, one game has one preset. Replacing a binding asks for confirmation,
    and deleting a game or preset clears its bindings. A green dot shows a
    running configured game.
  - Optional *Auto-apply presets* (off by default): when a bound game starts,
    its preset is applied once automatically. Auto-apply skips when another
    configured game is already running, the base is not connected or busy, or
    another operation or dialog is active; reasons are written to Diagnostics.
    It does not retry or roll back.
  - Power Limit is changed by auto-apply only with explicit permission for a
    specific game, preset and value. Without it, other settings are applied
    and Power Limit stays unchanged. Changing the preset's Power Limit or the
    game's preset binding revokes the permission. A Windows notification reports
    a successful auto-apply while the window is minimized or in the tray.
  - Game management exists only in Profiles → Games; Settings no longer
    contains it.
- **Pedals** — the Racing Pedals page appears when a compatible pedal
  controller is connected; calibration, dead zones, nine-point curves and
  curve presets work as in 0.4.0, with the updated styling and taller curve
  graphs.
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
- **Diagnostics** — connection status, firmware and license info, and a
  journal of recent events (up to 1000 entries). Write results, preset stops
  and update-check results (including failure reasons) are recorded;
  technical details are kept here, and absolute file paths are masked in
  Diagnostics entries about preset errors. You can copy a full report to
  share when asking for help.
- **Application settings, tray and autostart** — Russian and English switched
  instantly without restarting; independent options (off by default): start
  with Windows, start in tray, minimize to tray, close to tray. The tray icon
  has Open, Center wheel and Exit items; double-click opens the window.
  Starting the app again restores the existing window, including one hidden in
  the tray. A compact welcome window appears only when no existing user
  profile is found; updates keep the saved language and settings.
- **Wheel centering from keyboard or controller** — assign a key combination
  (Ctrl/Alt/Shift + key; single keys, single modifiers and system-reserved
  combinations are not allowed) or a game controller button (hold for
  2 seconds) in Settings. Works while FFBeast Racing Hub is in the background
  or tray and does not suppress input; centering is allowed only when the base
  is connected, telemetry is up to date and the wheel is stationary, and is
  cancelled on wheel movement or base disconnect/reconnect.
- **Protected settings and files** — if the settings file is damaged, the app
  keeps it and offers an explicit choice to restore the previous backup, use
  defaults or exit; a newer incompatible settings file is never overwritten.
  If the preset library was changed outside the app, the app detects it
  instead of overwriting it. Existing 0.4.0 settings load automatically. The
  window is not closed while controller or pedal operations are active.
- **About** — version, GitHub link, update check, development support,
  third-party licenses and the project independence statement.

![FFB Effects](docs/screenshots/effects.png)

![Profiles: presets](docs/screenshots/presets.png)

![Profiles: games](docs/screenshots/games.png)

![Backup & Restore](docs/screenshots/backup.png)

![Settings](docs/screenshots/settings.png)

## Supported hardware

- **FFBeast wheel bases (Light and PRO licenses).** Available settings depend
  on the controller's capabilities and license. FFBeast Racing Hub does not
  restrict parameter editing based on the firmware version number.
  Compatibility with all firmware versions is not guaranteed.
- Every write is verified by reading the value back, and the controller's
  actual value is always shown to you. Settings your license does not support
  are shown disabled or locked — FFBeast Racing Hub never bypasses the
  controller's own restrictions. Editing, presets and Save depend on
  protocol, license and safety checks.
- **Windows 11 (64-bit)** is the tested operating system. Windows 10 has not
  been tested. The minimum window client area is 1280×720 DIP and is calculated
  for the current display scaling; resizing is smooth, and the main window
  uses the standard dark Windows frame.

## Racing Pedals (optional)

Racing Pedals is an independent, optional module: brake and throttle pedals
with load cells (they measure the force you apply, not just the position),
built around an STM32F103 controller with two HX711 modules and running
firmware **2.0.0**. The pedals connect over USB as a standard game controller
and work with or without FFBeast Racing Hub.

When compatible pedals are connected, FFBeast Racing Hub shows a dedicated
page where you can:

- calibrate both pedals — zero point, brake maximum and throttle maximum, guided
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
Version 0.5.0 is available in two variants built from the same application
build:

- **Installer** — `RacingHub-0.5.0-win-x64-Setup.exe`. Installs FFBeast Racing
  Hub for the current user without administrator rights, creates a Start menu
  shortcut and optionally a desktop shortcut, and can be removed through
  Windows "Installed apps". The app is not launched automatically after
  installation.
- **Portable** — `RacingHub-0.5.0-win-x64.zip`. Unzip it into any folder and
  run `RacingHub.exe`; no installation is needed and everything required is
  inside the archive.

FFBeast Racing Hub executables and the installer **have no digital signature**,
so Windows SmartScreen may show a warning on first launch. If you trust the
download, choose **More info → Run anyway**. Each release publishes SHA-256
checksums (`.sha256` files and `SHA256SUMS.txt` next to the downloads) so you
can verify file integrity; a checksum confirms the file is intact, not the
publisher's identity.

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
kept).

**Warning:** manually deleting `%LOCALAPPDATA%\RacingHub` permanently removes
your settings, presets, game bindings and pedal curves. Create a backup copy
first.

## Updating from 0.4.0

1. Close Racing Hub / FFBeast Racing Hub.
2. Download the 0.5.0 installer or portable ZIP.
3. Install 0.5.0 with `Setup.exe` over 0.4.0, or extract the portable ZIP into
   a new folder (a new folder is recommended for the portable version). Both
   variants share the same user data, so you can switch between them freely.
4. Launch FFBeast Racing Hub 0.5.0. Existing settings, presets, game bindings
   and pedal curves are loaded automatically — no manual migration is needed.
   Your language and other settings are preserved, and the first-run welcome
   window is not shown for an existing profile.
5. If "Start with Windows" was enabled in 0.4.0, launch the new version once:
   the autostart entry is updated to the current executable path. After
   updating the portable version or switching to the installer, the old
   portable folder can be deleted.

**Important:** before running an older version after upgrading to 0.5.0, back
up your application settings (the files in `%LOCALAPPDATA%\RacingHub`). Older
versions may not know newer parameters and may overwrite the settings file.

## Updates

FFBeast Racing Hub checks GitHub Releases for a newer stable version
automatically when it starts, and you can check manually at any time on the
About page. If a newer version exists, a small notice appears in the menu above
"Diagnostics". The app only informs you — it never downloads or installs
anything on its own; updating is always a manual download from the release
page. Detailed changes and installation instructions are in the release notes
(`docs/RELEASE_NOTES_0.5.0.md` in the source repository).

## Support the project and feedback

FFBeast Racing Hub is free and open source. If it is useful to you, you can
support its development voluntarily via Monobank (the "Support development"
button on the About page):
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
