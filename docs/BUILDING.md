# Building Racing Hub from source

Requirements:

- .NET SDK **10.0.405** exactly — pinned by `global.json` (`rollForward: disable`).
  `dotnet --version` in the repository root must print `10.0.405`; if your
  `dotnet` resolves to another SDK, point `DOTNET_EXE` at the pinned SDK's
  `dotnet.exe` (the packaging script also probes `%USERPROFILE%\.dotnet\dotnet.exe`).
- Windows 10/11 x64 (the application is a Windows-only WPF app). The shipped
  build is self-contained: end users do **not** need any .NET runtime installed.
- **Inno Setup 6.7.3** (command-line compiler `ISCC.exe`) for building the
  Windows installer variant. It is build tooling only and is not included in
  the application or its artifacts. Install it from the official Inno Setup
  source — for example `winget install --id JRSoftware.InnoSetup --exact
  --version 6.7.3` — or provide a compatible 6.7.3 installation at
  `%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe`. The version is pinned for
  reproducible release builds; do not install other tools for packaging.

NuGet restore is locked to the committed `packages.lock.json` files
(`RestorePackagesWithLockFile` is enabled in `Directory.Build.props`;
`RuntimeIdentifiers=win-x64` there keeps portable + win-x64 graphs in a
single lock file, so plain builds and the win-x64 publish both restore
locked). Package versions are pinned in the `.csproj` files; do not update
them as a side effect of a build — a locked restore fails (`NU1004`) if a
lock file drifts, which is intentional.

## Build and test

From the repository root:

```powershell
dotnet restore RacingHub.slnx --locked-mode
dotnet build RacingHub.slnx -c Release --no-restore
dotnet test RacingHub.slnx -c Release --no-build --no-restore
```

NuGet restore uses the single source configured in `nuget.config`
(nuget.org). No administrator rights are required at runtime; the app
stores its data under `%LOCALAPPDATA%\RacingHub`.

**Перед тестами обязательно:** изоляция тестовых данных от реального
профиля и резервная копия `%LOCALAPPDATA%\RacingHub` вне рабочего каталога
приложения — см. `AGENTS.md` и `docs/TESTING.md` (основание: инцидент
2026-12-19, `docs/INCIDENT_2026-12-19_SETTINGS_PROFILE_LOSS.md`).

Note: the local solution (16 projects) includes internal hardware-trial
tools under `tools/`. The public repository carries a reduced composition
(11 projects: only `FFBeast.Probe.Minimal` from `tools/`, required by its
tests) — the same commands work there against its own `RacingHub.slnx`.

## Publish a release (two delivery variants)

FFBeast Racing Hub 0.5.0 is delivered in two variants built from **one and the
same verified `publish` folder** (never two separate application builds):

- **Installer** — `RacingHub-<Version>-win-x64-Setup.exe` (Inno Setup 6.7.3);
- **Portable** — `RacingHub-<Version>-win-x64.zip`.

Both are self-contained win-x64 builds that include the .NET runtime. Both
store user data in the shared folder `%LOCALAPPDATA%\RacingHub`; no separate
portable profile or migration mechanism exists.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\package-release.ps1 -OutputDir <folder>
```

The packaging script (also used by CI) performs, in order:

1. locked restore of the solution and of `RacingHub.App` for `win-x64`;
2. self-contained publish (`-r win-x64 --self-contained true`,
   deterministic source paths) into a clean `publish` folder;
3. staging of the delivery set in `zip-root`: publish output plus
   `README.md` / `README_RU.md` / `CHANGELOG.md` / `CHANGELOG_RU.md` /
   `LICENSE` / `THIRD-PARTY-NOTICES.md` and the .NET runtime license texts
   (`LICENSE.txt`, `ThirdPartyNotices.txt`, `LICENSE-WindowsDesktop.txt`)
   copied from the restored runtime packages; verification of the
   `runtimeconfig` `includedFrameworks` and the complete delivery set;
4. a smoke test of the published `RacingHub.exe`: direct launch with
   `RACINGHUB_NO_AUTOCONNECT=1` (no hardware session), clean shutdown,
   no leftover processes (close any running RacingHub first). The smoke
   test writes to the real `%LOCALAPPDATA%\RacingHub` profile on exit, so
   local release packaging must follow the profile backup rules in
   `AGENTS.md` / `docs/TESTING.md` or be run with `-SkipSmoke` and a
   separate manual launch check;
5. creation of `RacingHub-<Version>-win-x64.zip` from the same `zip-root`,
   its `.sha256` file and archive-content verification (version read from
   `src/RacingHub.App/RacingHub.App.csproj`);
6. compilation of the installer with Inno Setup 6.7.3 (`ISCC.exe`) from
   the same `zip-root`, producing `RacingHub-<Version>-win-x64-Setup.exe`
   and its `.sha256` file, plus `SHA256SUMS.txt` containing the hashes of both
   delivery artifacts.

### Installer requirements (`RacingHub.iss`)

- Stable `AppId` shared by all versions; `AppName=FFBeast Racing Hub`
  (displayed name in shortcuts and Installed apps); version passed by
  `scripts/package-release.ps1` from `RacingHub.App.csproj` (no duplicate
  hard-coded version in the script). Internal folder, executable, `AppId`
  and autostart value names stay unchanged for compatibility with 0.4.0.
- Per-user installation without administrator rights
  (`PrivilegesRequired=lowest`, default folder
  `%LOCALAPPDATA%\Programs\RacingHub`), x64.
- Installer UI in Russian and English.
- Shortcut icons: the approved `RacingHub.ico` is staged next to the EXE
  (`RacingHub.ico` in `publish`/ZIP), and `[Icons]`/`UninstallDisplayIcon`
  reference `{app}\RacingHub.ico` so a 0.4.0 → 0.5.0 in-place upgrade uses a
  new icon path instead of a stale cached `RacingHub.exe,0` entry.
  `UsePreviousGroup=no` plus `[InstallDelete]` remove legacy 0.4.0 shortcuts
  (`Racing Hub.lnk` on the desktop and legacy Start menu folder shortcuts).
- Installer branding (0.5.0): built-in `WizardStyle=modern dark` with
  `WizardBackColor=#0C0E11`, the standard Inno Setup pages/buttons/progress
  retained; approved wizard images live in `scripts\assets\installer\` and are
  referenced through the script-relative `SourcePath` (`WizardImageFile`:
  336×643 and 534×1022; `WizardSmallImageFile`: 97×97 and 159×159; PNG
  32-bit RGBA). The Welcome page uses localized `WelcomeLabel2` overrides in
  `[Messages]` (RU/EN) that ask to close FFBeast Racing Hub if it is running;
  the existing `AppMutex` running-app check is unchanged.
- Start menu shortcut; desktop shortcut optional (user choice).
- Files are taken from the same `zip-root` as the portable ZIP (same publish
  output, documentation and runtime licenses).
- Detects a running Racing Hub and does not forcibly kill it; if the app
  cannot be closed (for example, an active hardware operation), the installer
  reports the condition and lets the user close it instead of losing data.
- Does not create an autostart entry and does not launch the app automatically
  after installation.
- Uninstall removes the application files, shortcuts and the uninstall entry;
  removes `HKCU\Software\Microsoft\Windows\CurrentVersion\Run\RacingHub` only
  when its value points to the installed `RacingHub.exe`. The user profile
  `%LOCALAPPDATA%\RacingHub` is **never** deleted or modified by the installer
  or uninstaller.
- No digital signature, same as the application executable.

The script is build tooling and is **not** included in the ZIP or installer.
Tests are not run by the script — run the required suite beforehand (for
0.5.0, the full Debug/Release suite on the final product code is required and
recorded separately; packaging-only changes do not replace it). The application
executable and installer are not digitally signed; SHA-256 proves file
integrity, not publisher identity. Reproducibility: the packaging script
publishes with deterministic source paths (`ContinuousIntegrationBuild`), and
with the pinned SDK, lock files and Inno Setup 6.7.3 the product binaries are
identical across checkout paths (verified locally for git checkouts; plain
`dotnet build` outputs above are normal local builds and may embed checkout
paths). A build from a `.git`-less source archive embeds absolute paths and
will differ. GitHub-runner reproducibility is not yet verified — the first
live CI run happens at the 0.4.0 public transfer. ZIP/installer container bytes
may differ between runs (entry timestamps/compression metadata) even when all
contained files are identical. The script also writes `SHA256SUMS.txt` (both
artifact hashes, UTF-8 without BOM) and `build-info.txt` (versions, SDK,
`git_head`, `expected_tag`, both hashes, `sha256sums`, smoke status) next to
the artifacts in the output folder; `build-info.txt` is build metadata only
and is not part of the delivered files. `SHA256SUMS.txt` is included in the
CI-uploaded artifact alongside the `.exe`, `.zip` and their `.sha256` files.
Release artifacts must be built from a clean committed tree with
`-ExpectedTag v<Version>`; do not package uncommitted changes for a release.

## Continuous integration

`.github/workflows/ci.yml` (GitHub Actions, `windows-2025` runner,
`contents: read` permission, no secrets, no hardware):

- **push / pull request (main):** locked restore → Release build →
  full test suite. Test console output is uploaded as an artifact
  (14 days) only when the run fails.
- **version tag `v*` or manual `workflow_dispatch` with packaging enabled:**
  additionally verifies/provides Inno Setup 6.7.3, runs
  `scripts/package-release.ps1`, and uploads both variants with their
  SHA-256 files and `SHA256SUMS.txt` as an artifact (90 days). On tags the artifact is named
  `RacingHub-<Version>-win-x64`, otherwise it carries the short commit
  SHA (`...-<sha7>`). The tag must match `v<Version>` from the project
  file, otherwise packaging fails before publishing.

The workflow **never creates or publishes a GitHub Release**. Release
publication stays manual: download the tag-run artifact, verify the SHA-256
of both files, and attach the files to a Release created by the owner.
Installer behavior (clean install, update, uninstall, autostart, portable
launch) is verified separately by the owner's manual acceptance checklist; the
packaging script and CI only build and hash the artifacts.
