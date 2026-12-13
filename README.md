# Racing Hub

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
    advanced users, with confirmations where a mistake matters.
  - *Periphery* — GPIO pins, SPI extension settings, button modes and analog
    axes for buttons and extra controls wired to the controller.
![FFB Effects](docs/screenshots/effects.png)

- **Live force feedback graph** — a real-time chart of the force the wheel
  is producing while you drive (and a live wheel position display).
- **Presets for every occasion**
  - See exactly how a preset differs from your current base settings before
    applying it.
  - Switch presets in one click, including quick selection on the main page.
  - The app automatically recognizes which preset is currently active.
  - Create, update, rename, delete, import and export presets as files —
    handy for sharing setups with friends or keeping per-game configurations.
- **Save & Reboot** — changes are applied right away; press *Save & Reboot*
  in the footer whenever you want them stored in the controller for good.
  The footer always shows whether you have unsaved changes.
- **Diagnostics page** — connection status, firmware and license info, and a
  journal of recent events. You can copy a full report to share when asking
  for help.
- **Two interface languages** — English and Russian, switched instantly
  without restarting the app.
- **Optional Racing Pedals support** — see the next section.

![Presets](docs/screenshots/presets.png)

## Supported hardware

- **FFBeast wheel bases (Light and PRO licenses)** with firmware
  **RC.26.1.1**. Support for both licenses was verified on real hardware.
- Available settings depend on your license and firmware version. Settings
  your configuration does not support are shown disabled or locked — Racing
  Hub never bypasses the controller's own restrictions.
- **Windows 11 (64-bit)** is the tested operating system. Windows 10 has not
  been tested. The window needs at least 1280×720.

## Racing Pedals (optional)

Racing Pedals is an independent, optional module: brake and throttle pedals
with load cells (they measure the force you apply, not just the position),
built around an STM32F103 controller with two HX711 modules and running
firmware **2.0.0**. The pedals connect over USB as a standard game controller
and work with or without Racing Hub.

When compatible pedals are connected, Racing Hub shows a dedicated page where
you can:

- calibrate both pedals — zero point, brake maximum and gas maximum, guided
  step by step on screen;
- adjust the dead zones for brake and throttle;
- shape the pedal response with nine-point curves or ready-made curve presets
  (sprint, trail braking, linear gas and others), and save your own presets.

The standalone pedal application, the firmware itself, wiring diagrams and
build instructions are in a separate repository:
<https://github.com/savachenko44-lang/racing-pedals-stm32>

![Racing Pedals](docs/screenshots/pedals.png)

## Download and run

1. Download the latest release archive from
   [GitHub Releases](https://github.com/savachenko44-lang/RacingHub/releases).
2. Unzip it into any folder and run `RacingHub.exe`. No installation is
   needed — everything required is already inside the archive.
3. The executable has no digital signature, so Windows SmartScreen may show
   a warning on first launch. If you trust the download, choose
   **More info → Run anyway**. Each release also publishes a SHA-256
   checksum so you can verify the archive.

Your settings, presets and pedal curves are stored in
`%LOCALAPPDATA%\RacingHub`. To remove the application, delete the unzipped
folder — and that data folder too if you want a completely clean slate.

## Updates

Racing Hub checks GitHub Releases for a newer stable version automatically
when it starts, and you can check manually at any time on the About page.
If a newer version exists, a small notice appears in the menu above
"Diagnostics". The app only informs you — it never downloads or installs
anything on its own; updating is always your own click on the release page.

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
