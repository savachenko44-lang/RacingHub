<# 
.SYNOPSIS
  Builds the Racing Hub release package: locked restore, self-contained
  publish (win-x64), delivery-content verification, direct-launch smoke,
  portable ZIP and Inno Setup installer, each with SHA-256.

.DESCRIPTION
  Single packaging entry point used both locally (see docs/BUILDING.md)
  and by GitHub Actions (release-package job). Tests are NOT run here;
  run them beforehand (dotnet test). This script is build tooling only:
  it is never part of the produced ZIP or installer.

  The script:
  1. Resolves a dotnet whose --version matches global.json exactly.
  2. Locked restore of the solution and of RacingHub.App for win-x64.
  3. Publishes a self-contained win-x64 build into a clean folder.
  4. Verifies the runtimeconfig (includedFrameworks) and the full
     delivery set (product files, README/license docs, .NET runtime
     license texts copied from the restored runtime packages; presence
     is asserted, contents are not hash-compared by this script).
     The FakeUpdateVersion test metadata is never set: an inherited
     environment variable of that name is rejected and the MSBuild
     property is passed explicitly empty on publish.
  5. Smoke-tests the published RacingHub.exe by direct launch with
     RACINGHUB_NO_AUTOCONNECT=1 (no hardware session) and clean shutdown.
  6. Creates RacingHub-<Version>-win-x64.zip and its .sha256 file from
     the staged delivery folder.
  7. Compiles RacingHub-<Version>-win-x64-Setup.exe with Inno Setup 6.7.3
     (ISCC.exe) from the same staged folder, and writes its .sha256 file.
     Both artifacts therefore come from one and the same publish output.
     SHA256SUMS.txt contains both artifact hashes for the release upload.
     The version is read from RacingHub.App.csproj (single source).
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $false)]
    [string]$OutputDir = '',

    [Parameter(Mandatory = $false)]
    [string]$SourceDir = '',

    [Parameter(Mandatory = $false)]
    [string]$ExpectedTag = '',

    [Parameter(Mandatory = $false)]
    [string]$InnoCompiler = '',

    [Parameter(Mandatory = $false)]
    [switch]$SkipSmoke
)

$ErrorActionPreference = 'Stop'

function Invoke-DotnetStep {
    param([string]$Name, [string[]]$Arguments)
    Write-Host "==> $Name"
    & $script:DotnetExe @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "$Name failed with exit code $LASTEXITCODE."
    }
}

# --- Smoke helpers: first-run WelcomeDialog and window state ----------------
function Initialize-SmokeNative {
    if ('RacingHub.SmokeNative' -as [type]) { return }
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

namespace RacingHub
{
    public static class SmokeNative
    {
        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsWindowEnabled(IntPtr hWnd);
    }
}
'@
}

function Initialize-SmokeAutomation {
    if ('System.Windows.Automation.AutomationElement' -as [type]) { return }

    try {
        Add-Type -AssemblyName UIAutomationTypes -ErrorAction Stop
        Add-Type -AssemblyName UIAutomationClient -ErrorAction Stop
        if ('System.Windows.Automation.AutomationElement' -as [type]) { return }
    } catch {
        # Fall through to the WindowsDesktop shared framework below.
    }

    $dotnetRoot = Split-Path -Parent $script:DotnetExe
    $sharedRoot = Join-Path $dotnetRoot 'shared\Microsoft.WindowsDesktop.App'
    if (-not (Test-Path -LiteralPath $sharedRoot)) {
        throw 'UI Automation assemblies were not found (UIAutomationClient/UIAutomationTypes).'
    }
    $runtimeMajor = [Environment]::Version.Major
    $dirs = @(Get-ChildItem -LiteralPath $sharedRoot -Directory |
        Sort-Object { [version]$_.Name } -Descending)
    $preferred = @($dirs | Where-Object { $_.Name.Split('.')[0] -eq "$runtimeMajor" })
    $others = @($dirs | Where-Object { $_.Name.Split('.')[0] -ne "$runtimeMajor" })
    foreach ($dir in @($preferred + $others)) {
        $typesPath = Join-Path $dir.FullName 'UIAutomationTypes.dll'
        $clientPath = Join-Path $dir.FullName 'UIAutomationClient.dll'
        if (-not (Test-Path -LiteralPath $typesPath) -or -not (Test-Path -LiteralPath $clientPath)) {
            continue
        }
        try {
            [void][System.Reflection.Assembly]::LoadFrom($typesPath)
            [void][System.Reflection.Assembly]::LoadFrom($clientPath)
            if ('System.Windows.Automation.AutomationElement' -as [type]) { return }
        } catch {
            # Try another installed WindowsDesktop runtime.
        }
    }
    throw 'Failed to load UI Automation assemblies.'
}

function Find-SmokeWelcomeStartButton {
    param([int]$ProcessId, [IntPtr]$MainWindowHandle)

    $root = [System.Windows.Automation.AutomationElement]::RootElement
    $pidCondition = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::ProcessIdProperty, $ProcessId)
    $windows = $root.FindAll([System.Windows.Automation.TreeScope]::Children, $pidCondition)
    $windowCondition = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
        [System.Windows.Automation.ControlType]::Window)
    $candidates = @()
    foreach ($rootWindow in $windows) {
        if ([IntPtr]$rootWindow.Current.NativeWindowHandle -ne $MainWindowHandle) {
            $candidates += $rootWindow
        }
        # Owned modal windows can appear nested under the owner in the UIA tree.
        $nestedWindows = $rootWindow.FindAll(
            [System.Windows.Automation.TreeScope]::Descendants, $windowCondition)
        foreach ($nestedWindow in $nestedWindows) {
            if ([IntPtr]$nestedWindow.Current.NativeWindowHandle -ne $MainWindowHandle) {
                $candidates += $nestedWindow
            }
        }
    }

    foreach ($window in $candidates) {
        $startCondition = [System.Windows.Automation.PropertyCondition]::new(
            [System.Windows.Automation.AutomationElement]::AutomationIdProperty, 'StartButton')
        $start = $window.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $startCondition)
        if ($null -eq $start) {
            # Welcome_Start from Strings.resx / Strings.en.resx (ASCII-safe source).
            $startNames = @(
                [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('0J3QsNGH0LDRgtGMINGA0LDQsdC+0YLRgw==')),
                'Get started'
            )
            foreach ($name in $startNames) {
                $nameCondition = [System.Windows.Automation.PropertyCondition]::new(
                    [System.Windows.Automation.AutomationElement]::NameProperty, $name)
                $named = $window.FindAll([System.Windows.Automation.TreeScope]::Descendants, $nameCondition)
                foreach ($candidate in $named) {
                    if ($candidate.Current.ControlType -eq [System.Windows.Automation.ControlType]::Button) {
                        $start = $candidate
                        break
                    }
                }
                if ($null -ne $start) { break }
            }
        }
        if ($null -ne $start -and $start.Current.IsEnabled) {
            return @{
                WindowHandle = [IntPtr]$window.Current.NativeWindowHandle
                StartButton = $start
            }
        }
    }
    return $null
}

function Complete-SmokeFirstRunWelcome {
    param([System.Diagnostics.Process]$Process)

    Initialize-SmokeNative
    $Process.Refresh()
    $mainHandle = [IntPtr]$Process.MainWindowHandle
    if ($mainHandle -eq [IntPtr]::Zero) {
        throw 'RacingHub main window handle is unavailable during smoke.'
    }
    if ([RacingHub.SmokeNative]::IsWindowEnabled($mainHandle)) {
        return $false
    }

    Initialize-SmokeAutomation
    Write-Host '==> Smoke: first run detected, completing WelcomeDialog via UI Automation (Start button).'
    $deadline = (Get-Date).AddSeconds(30)
    $welcome = $null
    while ((Get-Date) -lt $deadline) {
        $Process.Refresh()
        if ($Process.HasExited) {
            throw "RacingHub.exe exited while waiting for the WelcomeDialog (code $($Process.ExitCode))."
        }
        $welcome = Find-SmokeWelcomeStartButton -ProcessId $Process.Id -MainWindowHandle $mainHandle
        if ($null -ne $welcome) { break }
        Start-Sleep -Milliseconds 200
    }
    if ($null -eq $welcome) {
        throw 'RacingHub main window is disabled but the WelcomeDialog Start button did not appear within 30 seconds.'
    }

    $invoke = $welcome.StartButton.GetCurrentPattern(
        [System.Windows.Automation.InvokePattern]::Pattern)
    $invoke.Invoke()

    $deadline = (Get-Date).AddSeconds(30)
    while ((Get-Date) -lt $deadline) {
        $Process.Refresh()
        if ($Process.HasExited) {
            throw "RacingHub.exe exited after completing the WelcomeDialog (code $($Process.ExitCode))."
        }
        $currentMain = [IntPtr]$Process.MainWindowHandle
        $dialogClosed = -not [RacingHub.SmokeNative]::IsWindow($welcome.WindowHandle)
        $mainEnabled = $currentMain -ne [IntPtr]::Zero -and
            [RacingHub.SmokeNative]::IsWindowEnabled($currentMain)
        if ($dialogClosed -and $mainEnabled) {
            return $true
        }
        Start-Sleep -Milliseconds 200
    }
    throw 'RacingHub main window did not become available after completing the WelcomeDialog within 30 seconds.'
}

# --- Resolve source directory and pinned SDK version -------------------------
if ([string]::IsNullOrWhiteSpace($SourceDir)) {
    $SourceDir = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
}
$SourceDir = [IO.Path]::GetFullPath($SourceDir)

$globalJson = Get-Content (Join-Path $SourceDir 'global.json') -Raw | ConvertFrom-Json
$pinnedSdk = [string]$globalJson.sdk.version
if ([string]::IsNullOrWhiteSpace($pinnedSdk)) {
    throw 'global.json does not declare sdk.version.'
}

# --- Resolve a dotnet executable that reports exactly the pinned version ---
$candidates = @()
if (-not [string]::IsNullOrWhiteSpace($env:DOTNET_EXE)) { $candidates += $env:DOTNET_EXE }
$pathDotnet = Get-Command dotnet -ErrorAction SilentlyContinue
if ($pathDotnet) { $candidates += $pathDotnet.Source }
$userDotnet = Join-Path $env:USERPROFILE '.dotnet\dotnet.exe'
if (Test-Path $userDotnet) { $candidates += $userDotnet }

$script:DotnetExe = $null
foreach ($candidate in (@($candidates) | Select-Object -Unique)) {
    $previousEap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $probe = & $candidate --version 2>&1
        $probeCode = $LASTEXITCODE
    } catch {
        $probe = $null
        $probeCode = -1
    }
    $ErrorActionPreference = $previousEap
    if ($probeCode -eq 0 -and ([string]$probe).Trim() -eq $pinnedSdk) {
        $script:DotnetExe = [IO.Path]::GetFullPath($candidate)
        break
    }
}
if (-not $script:DotnetExe) {
    throw "No dotnet with SDK version $pinnedSdk found (tried: $($candidates -join ', ')). " +
          "Install SDK $pinnedSdk or set DOTNET_EXE to its dotnet.exe."
}
Write-Host "Using dotnet: $script:DotnetExe ($pinnedSdk)"

# --- Resolve Inno Setup 6.7.3 command-line compiler (ISCC.exe) ----------------
$pinnedInnoVersion = '6.7.3'
$isccCandidates = @()
if (-not [string]::IsNullOrWhiteSpace($InnoCompiler)) { $isccCandidates += $InnoCompiler }
if (-not [string]::IsNullOrWhiteSpace($env:INNO_SETUP_ISCC)) { $isccCandidates += $env:INNO_SETUP_ISCC }
$pathIscc = Get-Command ISCC.exe -ErrorAction SilentlyContinue
if ($pathIscc) { $isccCandidates += $pathIscc.Source }
$userIscc = Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'
$isccCandidates += $userIscc
$programFilesX86 = ${env:ProgramFiles(x86)}
if (-not [string]::IsNullOrWhiteSpace($programFilesX86)) {
    $isccCandidates += (Join-Path $programFilesX86 'Inno Setup 6\ISCC.exe')
}
if (-not [string]::IsNullOrWhiteSpace($env:ProgramFiles)) {
    $isccCandidates += (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe')
}
$script:IsccExe = $null
$resolvedInnoVersion = ''
$lastInnoError = ''
foreach ($candidate in (@($isccCandidates) | Select-Object -Unique)) {
    if ([string]::IsNullOrWhiteSpace($candidate)) { continue }
    if (-not (Test-Path -LiteralPath $candidate -PathType Leaf)) { continue }
    $candidateFull = [IO.Path]::GetFullPath($candidate)
    $uninsPath = Join-Path (Split-Path $candidateFull -Parent) 'unins000.exe'
    if (-not (Test-Path -LiteralPath $uninsPath -PathType Leaf)) {
        $lastInnoError = "cannot determine Inno Setup version for '$candidateFull' (unins000.exe not found)"
        continue
    }
    $candidateVersion = ([string](Get-Item -LiteralPath $uninsPath).VersionInfo.ProductVersion).Trim()
    if ($candidateVersion -ne $pinnedInnoVersion) {
        $lastInnoError = "found Inno Setup '$candidateVersion' at '$candidateFull' (expected $pinnedInnoVersion)"
        continue
    }
    $script:IsccExe = $candidateFull
    $resolvedInnoVersion = $candidateVersion
    break
}
if (-not $script:IsccExe) {
    throw "No Inno Setup $pinnedInnoVersion compiler (ISCC.exe) found (tried: $((@($isccCandidates) | Select-Object -Unique) -join ', '))." +
          $(if ($lastInnoError) { " Last checked: $lastInnoError." } else { '' }) +
          " Install Inno Setup $pinnedInnoVersion from the official source or pass -InnoCompiler <path to ISCC.exe>."
}
Write-Host "Using ISCC: $script:IsccExe (Inno Setup $resolvedInnoVersion)"

# --- Version from the project (single source, no literal copy) ---------------
$csprojPath = Join-Path $SourceDir 'src\RacingHub.App\RacingHub.App.csproj'
$csprojRaw = Get-Content $csprojPath -Raw
$versionMatch = [regex]::Match($csprojRaw, '<Version>([^<]+)</Version>')
if (-not $versionMatch.Success) {
    throw "No <Version> found in $csprojPath."
}
$version = $versionMatch.Groups[1].Value.Trim()
$zipName = "RacingHub-$version-win-x64.zip"
$setupBaseName = "RacingHub-$version-win-x64-Setup"
$setupName = "$setupBaseName.exe"

$issPath = Join-Path $SourceDir 'scripts\RacingHub.iss'
if (-not (Test-Path -LiteralPath $issPath)) {
    throw "Installer script missing in source tree: $issPath"
}
$setupIcon = Join-Path $SourceDir 'src\RacingHub.App\RacingHub.ico'
if (-not (Test-Path -LiteralPath $setupIcon)) {
    throw "Installer icon missing in source tree: $setupIcon"
}

if (-not [string]::IsNullOrWhiteSpace($ExpectedTag) -and $ExpectedTag -cne "v$version") {
    throw "Tag '$ExpectedTag' does not match application version 'v$version' from RacingHub.App.csproj."
}

if (-not [string]::IsNullOrEmpty($env:FakeUpdateVersion)) {
    throw 'Environment variable FakeUpdateVersion is set; it would become MSBuild property and test metadata in the release build. Unset it and retry.'
}

# --- Output directory (publish folder is always cleaned) ---------------------
if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
    $OutputDir = Join-Path (Split-Path $SourceDir -Parent) "TestBuilds\RacingHub-$version-$stamp"
}
$OutputDir = [IO.Path]::GetFullPath($OutputDir)
$rootOfOutput = [IO.Path]::GetPathRoot($OutputDir)
if ([string]::Equals($OutputDir.TrimEnd('\'), $rootOfOutput.TrimEnd('\'), [StringComparison]::OrdinalIgnoreCase) -or
    [string]::Equals($OutputDir.TrimEnd('\'), $SourceDir.TrimEnd('\'), [StringComparison]::OrdinalIgnoreCase) -or
    $SourceDir.StartsWith($OutputDir + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw "Refusing unsafe OutputDir '$OutputDir'."
}
if ((Test-Path $OutputDir) -and ((Get-Item $OutputDir).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw "Refusing reparse-point OutputDir '$OutputDir'."
}
New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
$publishDir = Join-Path $OutputDir 'publish'
$zipRootDir = Join-Path $OutputDir 'zip-root'
foreach ($dir in @($publishDir, $zipRootDir)) {
    if (Test-Path $dir) {
        if ((Get-Item $dir).Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Refusing to clean reparse-point directory '$dir'."
        }
        Write-Host "Cleaning pre-existing directory: $dir"
        Remove-Item $dir -Recurse -Force
    }
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
}

# --- Delivery documents must exist in the source tree ------------------------
$docFiles = @('README.md', 'README_RU.md', 'CHANGELOG.md', 'CHANGELOG_RU.md', 'LICENSE', 'THIRD-PARTY-NOTICES.md')
foreach ($doc in $docFiles) {
    if (-not (Test-Path (Join-Path $SourceDir $doc))) {
        throw "Required delivery document missing in source tree: $doc"
    }
}

Push-Location $SourceDir
try {
    # --- Locked restore (solution + win-x64 RID graph for publish) ----------
    Invoke-DotnetStep 'Locked restore (solution)' @('restore', 'RacingHub.slnx', '--locked-mode')
    Invoke-DotnetStep 'Locked restore (App, win-x64)' @('restore', 'src\RacingHub.App\RacingHub.App.csproj', '-r', 'win-x64', '--locked-mode')
    # Lock files carry both portable and win-x64 graphs (RuntimeIdentifiers in
    # Directory.Build.props), so the publish below can use --no-restore.

    # --- Self-contained publish into the clean folder ------------------------
    # ContinuousIntegrationBuild: deterministic source paths in the shipped
    # binaries regardless of the checkout path (proven necessary by the E11
    # R1/R2 experiments; local debug builds are unaffected - publish only).
    Invoke-DotnetStep 'Publish (self-contained win-x64)' @(
        'publish', 'src\RacingHub.App\RacingHub.App.csproj',
        '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true',
        '-p:ContinuousIntegrationBuild=true',
        '-p:FakeUpdateVersion=',
        '--no-restore', '-o', $publishDir)

    # --- runtimeconfig must be self-contained --------------------------------
    $runtimeConfigPath = Join-Path $publishDir 'RacingHub.runtimeconfig.json'
    if (-not (Test-Path $runtimeConfigPath)) {
        throw "runtimeconfig not found: $runtimeConfigPath"
    }
    $runtimeConfig = Get-Content $runtimeConfigPath -Raw | ConvertFrom-Json
    $included = @($runtimeConfig.runtimeOptions.includedFrameworks)
    if ($included.Count -eq 0) {
        throw 'runtimeconfig has no includedFrameworks: build is not self-contained.'
    }
    $coreFx = $included | Where-Object { $_.name -eq 'Microsoft.NETCore.App' } | Select-Object -First 1
    if (-not $coreFx) {
        throw 'runtimeconfig includedFrameworks lacks Microsoft.NETCore.App.'
    }
    $runtimeVersion = [string]$coreFx.version
    Write-Host "Self-contained runtime: $($included.name -join ', ') @ $runtimeVersion"

    # E10 shortcut icon: stage the existing approved RH ICO next to the EXE
    # so shortcuts use a stable new icon path on upgrade (same file in ZIP
    # and installer; the icon design itself is unchanged).
    Copy-Item -LiteralPath $setupIcon -Destination (Join-Path $publishDir 'RacingHub.ico') -Force

    # FakeUpdateVersion test metadata is never set here: neither this script
    # nor the workflow passes -p:FakeUpdateVersion, and the property defaults
    # to empty (RacingHub.App.csproj). A binary substring scan would be a
    # false positive - the key literal legitimately exists in
    # E84ViewModels.cs (ResolveFakeUpdateVersion), so it is not used.

    # --- .NET runtime license texts from the restored runtime packages -------
    $localsOut = & $script:DotnetExe nuget locals global-packages --list
    if ($LASTEXITCODE -ne 0) { throw "dotnet nuget locals failed with exit code $LASTEXITCODE." }
    $globalPackages = $null
    foreach ($line in $localsOut) {
        if ($line -match 'global-packages:\s*(.+)$') { $globalPackages = $Matches[1].Trim() }
    }
    if ([string]::IsNullOrWhiteSpace($globalPackages)) {
        throw 'Could not determine the NuGet global-packages folder.'
    }
    $runtimeLicenses = @(
        @{ Package = "microsoft.netcore.app.runtime.win-x64\$runtimeVersion\LICENSE.TXT";                 Target = 'LICENSE.txt' },
        @{ Package = "microsoft.netcore.app.runtime.win-x64\$runtimeVersion\THIRD-PARTY-NOTICES.TXT";    Target = 'ThirdPartyNotices.txt' },
        @{ Package = "microsoft.windowsdesktop.app.runtime.win-x64\$runtimeVersion\LICENSE";            Target = 'LICENSE-WindowsDesktop.txt' }
    )
    foreach ($lic in $runtimeLicenses) {
        $source = Join-Path $globalPackages $lic.Package
        if (-not (Test-Path $source)) {
            throw "Runtime license not found (expected after restore): $source"
        }
        Copy-Item $source (Join-Path $zipRootDir $lic.Target) -Force
    }
    Write-Host "Runtime license texts (@ $runtimeVersion) staged from NuGet packages."

    # --- Stage ZIP root: publish output + documents ---------------------------
    Copy-Item (Join-Path $publishDir '*') $zipRootDir -Recurse -Force
    foreach ($doc in $docFiles) {
        Copy-Item (Join-Path $SourceDir $doc) (Join-Path $zipRootDir $doc) -Force
    }
    $required = @('RacingHub.exe', 'RacingHub.dll', 'RacingHub.ico', 'LICENSE.txt', 'ThirdPartyNotices.txt',
                  'LICENSE-WindowsDesktop.txt') + $docFiles
    foreach ($req in $required) {
        if (-not (Test-Path (Join-Path $zipRootDir $req))) {
            throw "Delivery content incomplete: $req missing in ZIP staging folder."
        }
    }

    # --- Smoke: direct launch of the published EXE, no hardware session ------
    if ($SkipSmoke) {
        Write-Warning 'Smoke test SKIPPED (-SkipSmoke).'
    } else {
        Write-Host '==> Smoke: direct launch (RACINGHUB_NO_AUTOCONNECT=1)'
        $runningBefore = @(Get-Process -Name RacingHub -ErrorAction SilentlyContinue)
        if ($runningBefore.Count -gt 0) {
            throw 'A RacingHub process is already running; close it before the smoke test.'
        }
        $previousNoAuto = $env:RACINGHUB_NO_AUTOCONNECT
        $env:RACINGHUB_NO_AUTOCONNECT = '1'
        $proc = $null
        try {
            $proc = Start-Process (Join-Path $publishDir 'RacingHub.exe') -PassThru
            $windowSeen = $false
            $deadline = (Get-Date).AddSeconds(30)
            while ((Get-Date) -lt $deadline) {
                $proc.Refresh()
                if ($proc.HasExited) {
                    throw "RacingHub.exe exited early with code $($proc.ExitCode)."
                }
                if ($proc.MainWindowHandle -ne 0 -and $proc.Responding) {
                    $windowSeen = $true
                    break
                }
                Start-Sleep -Milliseconds 500
            }
            if (-not $windowSeen) {
                throw 'RacingHub main window did not appear within 30 seconds.'
            }
            [void](Complete-SmokeFirstRunWelcome -Process $proc)
            if (-not $proc.CloseMainWindow()) {
                throw 'RacingHub.exe CloseMainWindow returned false (main window is unavailable or disabled).'
            }
            if (-not $proc.WaitForExit(15000)) {
                throw 'RacingHub.exe did not exit within 15 seconds after CloseMainWindow.'
            }
            $proc.Refresh()
            if ($proc.ExitCode -ne 0) {
                throw "RacingHub.exe exited with code $($proc.ExitCode)."
            }
        } finally {
            if ($proc -and -not $proc.HasExited) {
                Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
            }
            if ($null -eq $previousNoAuto) {
                Remove-Item Env:RACINGHUB_NO_AUTOCONNECT -ErrorAction SilentlyContinue
            } else {
                $env:RACINGHUB_NO_AUTOCONNECT = $previousNoAuto
            }
        }
        $leftovers = @(Get-Process -Name RacingHub -ErrorAction SilentlyContinue)
        if ($leftovers.Count -gt 0) {
            throw 'RacingHub processes remain after smoke shutdown.'
        }
        Write-Host 'Smoke passed: window appeared, graceful exit code 0, no leftover processes.'
    }

    # --- ZIP + SHA-256 ---------------------------------------------------------
    $zipPath = Join-Path $OutputDir $zipName
    if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
    Write-Host "==> Creating $zipName"
    Compress-Archive -Path (Join-Path $zipRootDir '*') -DestinationPath $zipPath -CompressionLevel Optimal

    $hash = (Get-FileHash $zipPath -Algorithm SHA256).Hash
    $shaPath = "$zipPath.sha256"
    [IO.File]::WriteAllText($shaPath, "$hash  $zipName`n", (New-Object Text.UTF8Encoding($false)))
    $recomputed = (Get-FileHash $zipPath -Algorithm SHA256).Hash
    if ($recomputed -ne $hash) {
        throw 'SHA-256 recomputation mismatch.'
    }

    # --- Delivery documents must be present in the actual archive -------------
    $verifyDir = Join-Path $OutputDir 'zip-verify'
    if (Test-Path $verifyDir) {
        Remove-Item $verifyDir -Recurse -Force
    }
    Expand-Archive -Path $zipPath -DestinationPath $verifyDir
    foreach ($doc in @('CHANGELOG.md', 'CHANGELOG_RU.md')) {
        if (-not (Test-Path (Join-Path $verifyDir $doc))) {
            throw "Delivery document missing in ZIP: $doc"
        }
    }
    Remove-Item $verifyDir -Recurse -Force

    # --- Inno Setup installer from the same staged folder -------------------
    $setupPath = Join-Path $OutputDir $setupName
    $setupShaPath = "$setupPath.sha256"
    foreach ($stale in @($setupPath, $setupShaPath)) {
        if (Test-Path -LiteralPath $stale) {
            Write-Host "Cleaning pre-existing artifact: $stale"
            Remove-Item -LiteralPath $stale -Force
        }
    }
    Write-Host "==> Compiling $setupName"
    $isccArguments = @(
        '/Qp',
        "/DVersion=$version",
        "/DStageDir=$zipRootDir",
        "/DOutputDir=$OutputDir",
        "/DOutputBaseFilename=$setupBaseName",
        "/DSetupIcon=$setupIcon",
        $issPath
    )
    & $script:IsccExe @isccArguments
    if ($LASTEXITCODE -ne 0) {
        throw "Inno Setup compilation failed with exit code $LASTEXITCODE."
    }
    if (-not (Test-Path -LiteralPath $setupPath)) {
        throw "Installer was not produced: $setupPath"
    }
    $setupInfo = Get-Item -LiteralPath $setupPath
    if ($setupInfo.Length -le 0) {
        throw "Installer is empty: $setupPath"
    }

    $setupHash = (Get-FileHash $setupPath -Algorithm SHA256).Hash
    [IO.File]::WriteAllText($setupShaPath, "$setupHash  $setupName`n", (New-Object Text.UTF8Encoding($false)))
    $recomputedSetup = (Get-FileHash $setupPath -Algorithm SHA256).Hash
    if ($recomputedSetup -ne $setupHash) {
        throw 'Installer SHA-256 recomputation mismatch.'
    }

    # --- Combined SHA256SUMS.txt (ZIP + installer) ---------------------------
    $sumsName = 'SHA256SUMS.txt'
    $sumsPath = Join-Path $OutputDir $sumsName
    $sumsLines = @(
        "$hash  $zipName",
        "$setupHash  $setupName"
    )
    [IO.File]::WriteAllLines($sumsPath, $sumsLines, (New-Object Text.UTF8Encoding($false)))
    $sumsText = [IO.File]::ReadAllText($sumsPath, (New-Object Text.UTF8Encoding($false)))
    foreach ($expectedLine in $sumsLines) {
        if (-not $sumsText.Contains($expectedLine)) {
            throw "SHA256SUMS.txt verification failed: missing '$expectedLine'."
        }
    }

    $gitHead = ''
    try {
        # Do not pipe git into Select-Object -First 1: stopping the pipeline
        # early makes git exit with a non-zero code in Windows PowerShell 5.1.
        $gitLines = @(& git -C $SourceDir rev-parse HEAD 2>$null)
        if ($LASTEXITCODE -eq 0 -and $gitLines.Count -gt 0) {
            $gitHead = ([string]$gitLines[0]).Trim()
        }
    } catch { $gitHead = '' }
    $info = @(
        "date=$((Get-Date).ToString('o'))",
        "version=$version",
        "zip=$zipName",
        "sha256=$hash",
        "installer=$setupName",
        "installer_sha256=$setupHash",
        "sha256sums=$sumsName",
        "iscc=$script:IsccExe",
        "dotnet=$script:DotnetExe",
        "sdk=$pinnedSdk",
        "runtime=$runtimeVersion",
        "runtimeconfig_includedFrameworks=$(($included.name) -join ',')",
        "source=$SourceDir",
        "git_head=$gitHead",
        "expected_tag=$ExpectedTag",
        "smoke=$(if ($SkipSmoke) { 'SKIPPED' } else { 'PASS' })"
    )
    [IO.File]::WriteAllLines((Join-Path $OutputDir 'build-info.txt'), $info, (New-Object Text.UTF8Encoding($false)))

    Write-Host ''
    Write-Host "ZIP:       $zipPath"
    Write-Host "SHA256:    $shaPath"
    Write-Host "HASH:      $hash"
    Write-Host "INSTALLER: $setupPath"
    Write-Host "SHA256:    $setupShaPath"
    Write-Host "HASH:      $setupHash"
    Write-Host "SUMS:      $sumsPath"
    Write-Host "PUBLISH:   $publishDir"
}
finally {
    Pop-Location
}
