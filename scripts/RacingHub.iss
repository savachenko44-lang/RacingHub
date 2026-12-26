; FFBeast Racing Hub installer script (Inno Setup 6.7.3).
;
; Built by scripts/package-release.ps1 from the same staged folder
; (zip-root) as the portable ZIP, so both delivery variants share one
; Release build and the same files, documentation and runtime licenses.
;
; Required preprocessor defines (passed by the packaging script):
;   /DVersion=<application version>        e.g. 0.5.0
;   /DStageDir=<staged delivery folder>    publish + docs + runtime licenses
;   /DOutputDir=<artifacts folder>
;   /DOutputBaseFilename=<setup base name>
;   /DSetupIcon=<path to RacingHub.ico>

#ifndef Version
  #error Version define is required (pass /DVersion=<version>)
#endif
#ifndef StageDir
  #error StageDir define is required (pass /DStageDir=<folder>)
#endif
#ifndef OutputDir
  #error OutputDir define is required (pass /DOutputDir=<folder>)
#endif
#ifndef OutputBaseFilename
  #define OutputBaseFilename "RacingHub-" + Version + "-win-x64-Setup"
#endif
#ifndef SetupIcon
  #define SetupIcon "..\src\RacingHub.App\RacingHub.ico"
#endif

; Installer artwork lives next to this script; SourcePath keeps the paths
; relative to the script regardless of the compiler working directory (local
; checkout or CI runner).
#define InstallerAssetsDir SourcePath + "\assets\installer"

#define AppName "FFBeast Racing Hub"
#define AppExeName "RacingHub.exe"
#define AppPublisher "Sava"

[Setup]
; Stable per-user application identity: keep this AppId unchanged in all
; future versions so Inno Setup upgrades the existing installation in place.
AppId={{7C3E4B2A-9F6D-4A8E-B5C1-2D7F8E9A1B3C}
AppName={#AppName}
AppVersion={#Version}
AppVerName={#AppName} {#Version}
AppPublisher={#AppPublisher}
VersionInfoVersion={#Version}.0
VersionInfoProductVersion={#Version}.0
DefaultDirName={localappdata}\Programs\RacingHub
DefaultGroupName={#AppName}
; E10: on upgrade from 0.4.0 ("Racing Hub") do not reuse the old Start
; menu folder; create the new FFBeast Racing Hub folder and clean up the
; legacy shortcuts below via [InstallDelete].
UsePreviousGroup=no
DisableWelcomePage=no
DisableDirPage=no
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#OutputDir}
OutputBaseFilename={#OutputBaseFilename}
SetupIconFile={#SetupIcon}
UninstallDisplayIcon={app}\RacingHub.ico
Compression=lzma2
SolidCompression=yes
; Built-in Inno Setup dark wizard style with the standard pages, buttons and
; progress bar. Graphite page/background color matches the FFBeast Racing Hub
; theme; image variants cover 100-150% and 175-250% DPI scaling.
WizardStyle=modern dark
WizardBackColor=#0C0E11
WizardImageBackColor=#0C0E11
WizardSmallImageBackColor=none
WizardImageFile={#InstallerAssetsDir}\RacingHub-Wizard-336x643.png,{#InstallerAssetsDir}\RacingHub-Wizard-534x1022.png
WizardSmallImageFile={#InstallerAssetsDir}\RacingHub-WizardSmall-97x97.png,{#InstallerAssetsDir}\RacingHub-WizardSmall-159x159.png
; Do not forcibly terminate a running FFBeast Racing Hub: the app's own single-
; instance mutex makes Setup ask the user to close it, and Restart Manager
; (CloseApplications) only requests a normal close for apps holding files.
AppMutex=Local\RacingHub-SingleInstance
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

[Messages]
; E10: keep the standard Welcome text, replacing only the recommendation to
; close other applications with closing a running FFBeast Racing Hub. The
; existing AppMutex running-app check is unchanged.
english.WelcomeLabel2=This will install [name/ver] on your computer.%n%nBefore continuing with the installation, close FFBeast Racing Hub if it is running.
russian.WelcomeLabel2=Программа установит [name/ver] на ваш компьютер.%n%nПеред продолжением установки закройте FFBeast Racing Hub, если приложение запущено.

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[InstallDelete]
; E10: remove legacy 0.4.0 shortcuts left by an in-place upgrade. The old
; Start menu folder is removed only when it becomes empty.
Type: files; Name: "{userdesktop}\Racing Hub.lnk"
Type: files; Name: "{userprograms}\Racing Hub\*.lnk"
Type: dirifempty; Name: "{userprograms}\Racing Hub"

[Files]
Source: "{#StageDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
; E10: point shortcut/Apps icons at the installed RacingHub.ico file (the
; same approved RH icon, staged next to the EXE). This gives Windows a new
; icon path after the 0.4.0 -> 0.5.0 in-place upgrade instead of reusing a
; stale shell cache entry for the old RacingHub.exe icon.
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExeName}"; IconFilename: "{app}\RacingHub.ico"
Name: "{group}\{cm:UninstallProgram,{#AppName}}"; Filename: "{uninstallexe}"; IconFilename: "{app}\RacingHub.ico"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; Tasks: desktopicon; IconFilename: "{app}\RacingHub.ico"

; No [Run] entry: the application is never started automatically after install.

[Code]
function RemoveMatchingAutostartValue: Boolean;
var
  ExistingValue: string;
  ExePath: string;
  Deleted: Boolean;
begin
  Result := True;
  if RegQueryStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run',
                         'RacingHub', ExistingValue) then
  begin
    ExePath := ExpandConstant('{app}\RacingHub.exe');
    if (CompareText(ExistingValue, '"' + ExePath + '"') = 0) or
       (CompareText(ExistingValue, ExePath) = 0) then
    begin
      Deleted := RegDeleteValue(HKCU,
        'Software\Microsoft\Windows\CurrentVersion\Run', 'RacingHub');
      Result := Deleted;
    end;
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
    RemoveMatchingAutostartValue;
end;
