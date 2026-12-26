# Changelog

All notable changes to Racing Hub are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and the project uses [Semantic Versioning](https://semver.org/).

## [0.5.0]

### Added
- **Redesigned interface** — graphite theme with blue accents, unified adaptive styles, light outline icons and a new navigation layout: Main, Base Settings, Periphery, Profiles and Pedals, with Diagnostics, Settings and About at the bottom.
- **Base Settings page** — tabs for FFB Effects, Engineering and Backup & Restore; the Effects page groups the effect controls on full-width panels; Engineering shows Power Limit as a percentage without nominal torque or N·m calculation.
- **Backup & Restore** — create a JSON backup of the available wheel base settings (including periphery) and restore from it. The file stores creation date, device model, firmware version and format version; app settings, Racing Pedals, license and firmware are excluded. Restore shows one confirmation, uses the normal safe write path and reports success or the list of parameters that could not be restored.
- **Preset search and simplified comparison** — search presets by name; differences are shown by colour only, without numeric counters; the comparison table uses the freed space; rename, duplicate and delete are in the context menu.
- **Profiles → Games** — game management moved from Settings to Profiles. Game rows show an icon extracted locally from the EXE (no launch, no network, neutral placeholder when unavailable), inline preset binding, inline Power Limit permission and a row menu; auto-apply is controlled above the list.
- **New installer branding** — the installer and shortcuts use the FFBeast Racing Hub name and existing RH icon; a dark graphite theme and branded wizard images keep the standard Inno Setup pages, buttons and progress; the Welcome page has a localized recommendation to close a running FFBeast Racing Hub.

### Changed
- The displayed application name is **FFBeast Racing Hub** in the window, dialogs, tray, notifications, shortcuts and installer; internal identifiers, the `%LOCALAPPDATA%\RacingHub` profile folder and the `RacingHub` autostart value are unchanged.
- Main page: the steering wheel uses the provided raster image, and the page shows the live angle, Center button, rotation range slider/field, quick preset selection and FFB graph; total FFB strength moved to Effects and Power Limit to Engineering.
- Pedals page: curve graphs are taller and pressure indicators are visible at 0%; Periphery keeps its existing Light/PRO layout with the new styling.
- Diagnostics and About pages use the new theme while keeping their functions; About shows FFBeast Racing Hub.
- Single-instance window activation recognizes both the new FFBeast Racing Hub title and the legacy Racing Hub title.
- Performance and interface stability improved: faster startup and large preset lists, smoother live updates and more reliable UI behavior; functional behavior and safety rules are unchanged.
- Portable and installer documentation and scripts now include `SHA256SUMS.txt` with both artifact hashes.
- FFBeast Racing Hub remains an independent project and is not an official FFBeast application.

### Fixed
- Invisible selected text in text fields was fixed.
- Clipped Save/Reset text on the Pedals page and clipped explanatory text in the preset dialog were fixed.
- Foreign-language labels in dialog tests and several RU/EN layout and localization issues were fixed.
- Keyboard access for toggle fields, High Contrast hover/pressed text contrast and other UI accessibility details were improved.
- UI test stability was improved with deterministic waits and safer real-input cleanup; the real-input suite remains mandatory.

### Compatibility
- User data from 0.4.0 (`settings.json`, `presets.json`, game bindings, Power Limit permissions and pedal curves) loads without manual migration; existing language and startup/tray settings are preserved.
- Settings format and profile path are unchanged; the local motor torque value is retained in `settings.json` for compatibility even though it is not edited in the 0.5.0 interface.
- Back up `%LOCALAPPDATA%\RacingHub` before downgrading to an older version: older builds may not understand newer parameters and may overwrite the settings file.

## [0.4.0] — 2026-12-20

### Added
- **Settings page** with application language, startup and tray options, wheel centering assignments, and games with preset bindings. The language selector moved here from the top bar; RU/EN still switch instantly without restart.
- **Tray and startup options** — independent options, off by default: start with Windows, start in tray, minimize to tray, close to tray. The tray icon (shown when any tray option is enabled) has Open, Center wheel and Exit items; double-click opens the window. Starting the app again restores the existing window, including one hidden in the tray; the explicit Exit waits for active operations to finish. Windows shutdown/sign-off is not blocked and does not send a hardware Save.
- **First-run welcome window** (compact, shown only when no existing user profile is found): suggests RU for Russian Windows and EN otherwise, offers the four startup/tray options (all off by default), and applies them on “Start”. Closing the welcome window keeps the main window open and completes setup with the language saved and options off. Existing profiles (including updates from 0.3.0) do not show it.
- **Wheel centering from keyboard and game controller** — assign a key combination and/or a controller button in Settings. Keyboard shortcuts require Ctrl/Alt/Shift plus a main key (single keys, single modifiers and system-reserved combinations are not assignable). Controller assignment accepts HID gamepad/joystick buttons and centers the wheel after a 2-second hold. Both work in the background and in the tray without suppressing input; centering runs only when the base is connected, telemetry is fresh and the wheel is stationary, and is cancelled on wheel movement or base disconnect/reconnect.
- **Games and preset bindings** — add games (name and EXE path) in Settings, edit or delete them, and bind presets to games through context menus. One preset can be bound to several games; one game can have one preset; replacing a binding asks for confirmation, and deleting a preset or game clears the corresponding bindings. A green dot shows a running registered game.
- **Auto-apply presets** (optional, off by default) — when a bound game starts, its preset is applied once through the normal safe write path. Auto-apply does not switch presets if another registered game is already running, does not apply to games already running when the app starts or the option is enabled, and skips without retrying when the base is disconnected, busy, locked, has pending edits or a dialog is open. Reasons and errors are written to Diagnostics; nothing is changed when the game exits.
- **Power Limit consent for automatic presets** — per game, preset and exact Power Limit value; off by default and saved between restarts. It can be granted when binding or managed/revoked from the preset menu. Without consent, auto-apply leaves Power Limit unchanged and applies the other allowed settings; with consent, Power Limit is written last after all checks. Changing the preset's Power Limit or the game's binding revokes the consent. No prompts are shown when a game starts.
- **Auto-apply notifications** — a standard Windows notification appears only when the window is minimized/in the tray and automatic application actually changed at least one setting. It shows the game and preset and notes when Power Limit was left unchanged. Errors and skips are only logged.
- **Settings storage protection** — `settings.json` is versioned, keeps one previous valid version as `.bak`, and a corrupted file is copied to quarantine with an explicit choice to restore the backup, use defaults or exit. A newer unsupported schema is not overwritten. Existing 0.3.0 settings load automatically. External changes to `presets.json` cancel the save and reload the library instead of overwriting it; a zero-byte pedal curve file is treated as corrupt. The window is not closed during active controller or pedal operations.
- **Power Limit confirmation when applying presets** — applying a preset that changes Power Limit asks first. You can keep the current limit and apply the other settings, or change the limit. Equality does not ask; cancelling cancels applying the preset. The saved preset is not modified.
- **Engineering warning** — changing any of five engineering settings (Braking Limit, Pole Pairs, Encoder CPR, P Gain or I Gain) shows one warning per connection. You can continue for all five or cancel; cancelling writes nothing, and the warning remains until reconnected.
- **Braking PWM on GPIO8 for PRO** — can be assigned on PRO with a warning before switching; other pins and other devices/versions remain restricted by the existing safety rules.
- **Update check diagnostics** — results and failure reasons are written to Diagnostics for automatic and manual checks; a second check while one is running does not create a duplicate request or log entry.
- **Windows installer** — alongside the portable ZIP, 0.4.0 is distributed as a per-user installer without administrator rights, with a Start menu shortcut and an optional desktop shortcut. It does not launch the app automatically after installation; uninstalling removes the app, shortcuts, uninstall entry and the autostart registration only when it points to the installed executable, and always keeps user data.

### Changed
- Save is confirmed only after the expected reboot/reconnect with the same device and matching settings. Timeouts, no detected disconnection, a different device, an incompatible controller or incomplete device data produce a clear error instead of an incorrect "Saved" message, and the UI is not left stuck. After a critical write error, editing and writing are locked; the app makes an automatic recovery attempt to restore the connection and unlocks only after verifying that the old connection is safely closed and the same device is confirmed. If safety cannot be confirmed, the lock remains until restart. The failed command is not retried automatically.
- Unusual values and other unusual settings no longer block repairing a valid setting: you can restore an unusual value (including Braking PWM), and other unusual settings do not block writes. SPI controls show the actual value when it is outside the known list, and unknown toggle states show a dash.
- Unsaved changes and changes staged to apply after Save/reboot are reported accurately. Cancelling a staged change or a no-op no longer shows a pending notice, and an old error clears when a new connection is established without an unfinished Save. After reconnect, the app shows the controller's actual state and does not automatically restore or resend anything.
- Pedal connection and calibration are more stable: timeouts/disconnects during writes or calibration are handled, corrupt or out-of-order data is ignored, reconnects show the actual state, and calibration retries/cancellations do not leave stale errors or staged-change states.
- Pedal controls no longer flicker during writes. Quick repeated edits are combined and the latest value is applied; settings are not reset or lost. Pending edits are applied after an operation finishes, conflicting actions show a busy notice, and Reset/Format/Save controls keep stable availability. Pedal and FFB telemetry avoids unnecessary redraws, and hidden or minimized pages skip redraws where possible.
- The steering wheel has a new look, including a new logo, hub, spokes and angle indicator.
- Calibration dialogs show the full circle, text and buttons at all stages in RU/EN. Editing a pedal curve does not reset the selected preset or overwrite the file while editing; save/delete dialogs are compact and consistent.
- Compatibility checks based on the firmware version number were removed. Editing, presets, unsaved changes and Save now depend on protocol, license and safety checks instead of a separate list of allowed versions; this does not extend compatibility to unverified firmware. Encoder/force direction can be edited on Light and PRO without a version-number restriction.
- Diagnostics no longer shows a separate "compatibility confirmed/unknown" status; only the actual firmware version is displayed. Write results are reported more accurately: accepted values are applied/verified; rejected values show the actual controller value without locking the app; the existing write lockout remains for unsafe conditions, including invalid targets or changes outside the intended operation. Preset application stops at the first parameter that cannot be applied, reports the reason and actual value, re-reads the device state and does not roll back automatically.
- The main window uses the standard Windows frame with a dark theme. Resizing is smoother on all pages, including Pedals, and the minimum client area of 1280×720 is calculated for the current DPI; pages fit without clipping at the minimum size.
- The Diagnostics journal is incremental and virtualized, staying responsive with large journals (up to 1000 entries).
- When no base data is available, preset comparison shows "—" instead of a false zero. When the pedals are disconnected, the Pedals page shows dashes instead of values and an empty curve graph; disconnecting does not reset settings or create records, and reconnecting restores values and the curve.
- Connection status in Diagnostics is green when connected and neutral gray when disconnected. When Light is disconnected, the Periphery page switches from the Z0 tab to GPIO, and the Z0 tab is not editable.
- While a pedal write is in progress, actions that require a ready device are held back by the device-ready guard: the curve editor cannot be edited, and Save, Reset curve and Reset all do not send anything. The pedal buttons keep stable availability during short status transitions without flickering and show a busy notice if pressed too early. Slider edits stay active and queued, and the latest value is applied after the write finishes. The preset list and delete are available only when the device is ready and no write is in progress. When a preset operation is already in progress, a busy message is shown instead of a generic error. The highlight for the selected curve mode follows the curve after connection, change or reconnection. When there is no data, the pedal curve graph shows the grid and axes instead of leaving an old curve visible.
- Pedal and calibration error messages are localized; technical details are written only to the Diagnostics log. Preset errors are localized.
- Local notifications on the Presets page (success, errors, warnings and neutral messages) hide automatically after 5 seconds; each new notification gets the full interval, a stale timer does not hide a newer one, and switching language clears the notification. Navigation or preset selection does not restart the timer.
- Keyboard/controller assignment capture is cancelled when the window is deactivated, minimized or hidden. If the tray icon cannot be created, the main window remains accessible; autostart registration failures are reported in the footer and Diagnostics.
- When the app is started again while already running, the existing window is restored and activated, including from the tray; a second instance is not created.

### Fixed
- The manual "Check updates" button now works.
- Closing the recovery dialog with X, Esc or Alt+F4 exits without changing files; restore/defaults are applied only by their explicit buttons.
- Flickering of availability on Center/Reboot/DFU actions and on Pedal Save/Reset/Reset/Format buttons during short operations was removed; conflicts are reported clearly and queued edits are not lost.
- A Diagnostics journal update race that could occur with a long journal during preset application was fixed.
- Various RU/EN localization and layout issues were fixed.

### Security
- Absolute paths are masked in diagnostic log entries about preset errors.

## [0.3.0] — 2026-12-13 (first public release)

### Added
- Update checking against GitHub Releases with a notification in the main menu and a dialog; no automatic download or installation.
- Support development dialog with a Monobank link.
- GitHub repository link and "Report a problem" in About.
- First public release distributed as a self-contained win-x64 ZIP.

## [0.3.0-beta.1] — 2026-12-13

### Added
- Improved keyboard access to the pedal curve editor (focus ring and keyboard navigation).
- Improved stability and lifecycle behavior for high-rate telemetry and connect/disconnect cycles.

## [0.3.0-alpha] — 2026-12-13

### Added
- Racing Pedals integration: dedicated page, connection/calibration, deadzone, curves, curve presets, status indicators, and COM port settings.

### Fixed
- Pedal page header/status/menu spacing, flicker of curve points/status/reset during writes, curve preset save selection, and delete/compact dialogs were corrected.

## [0.2.0-alpha] — 2026-12-13

### Added
- Presets page: create/edit/rename/duplicate/delete, import/export, comparison with the base, apply, quick select on Main, and an active-preset badge.

### Fixed
- Quick preset selection from Main now opens the confirmation and applies the preset; cancellation restores the previous state and reselecting the same preset works. Availability updates after library changes, and the active-preset badge reflects the actual settings. Apply results, including partial application and errors, are reported accurately.

## [0.1.0-alpha] — 2026-12-12

### Added
- Main application UI: editable supported parameters, wheel/FFB/Power Limit, FFB graph, Effects/Engineering/Periphery pages, Diagnostics with filters/journal/export, About, settings, Save/Reboot footer, RU/EN localization, and settings persistence.
