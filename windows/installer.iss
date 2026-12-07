; Nova Enhance for Windows — per-user installer (no admin rights needed; good for company PCs).
; Built by the GitHub workflow:  ISCC.exe /DAppVersion=1.0.N /DBuildNo=N /DSourceDir=... installer.iss

#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#ifndef ShownNo
  #define ShownNo "00"
#endif
#ifndef BuildNo
  #define BuildNo "0"
#endif
#ifndef SourceDir
  #define SourceDir "out"
#endif

[Setup]
AppId={{4B7E2C1A-9D3F-4E8B-A6C2-5F1D0E9B7A33}
AppName=Nova Enhance
AppVersion={#AppVersion}
AppVerName=Nova Enhance for Windows 2.0 (build {#ShownNo})
VersionInfoVersion={#AppVersion}
AppPublisher=A.HAMROUNI
AppCopyright=Designed by A.HAMROUNI
DefaultDirName={autopf}\Nova Enhance
DefaultGroupName=Nova Enhance
DisableProgramGroupPage=yes
DisableDirPage=yes
PrivilegesRequired=lowest
OutputBaseFilename=NovaEnhance-Windows-2.0-build-{#ShownNo}-Setup
SetupIconFile=NovaEnhance\nova.ico
UninstallDisplayIcon={app}\NovaEnhance.exe
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64
ArchitecturesInstallIn64BitMode=x64
MinVersion=10.0
CloseApplications=force
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Shortcuts:"
Name: "startup"; Description: "Start Nova automatically when Windows starts"; GroupDescription: "Startup:"

[Files]
; The whole published app as loose files (no self-extracting single-file exe — that is what antivirus fights).
; Includes NovaEnhance.exe, its runtime DLLs, and out\openconnect (the LGPL OpenConnect VPN engine, unchanged).
; The two Office-tab DLLs are excluded here and copied after install (see [Code]) so an AV hold can't abort Setup.
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs; Excludes: "NovaRibbon64.dll,NovaRibbon32.dll"
; ✦ The Nova tab for every Office program (Office loads its own copy per build, so these are never locked).
Source: "{#SourceDir}\NovaRibbon64.dll"; Flags: dontcopy
Source: "{#SourceDir}\NovaRibbon32.dll"; Flags: dontcopy

[Icons]
Name: "{group}\Nova Enhance"; Filename: "{app}\NovaEnhance.exe"
Name: "{autodesktop}\Nova Enhance"; Filename: "{app}\NovaEnhance.exe"; Tasks: desktopicon
; Start with Windows via a Startup-folder shortcut, NOT the HKCU\Run key that antivirus blocks.
Name: "{userstartup}\Nova Enhance"; Filename: "{app}\NovaEnhance.exe"; Parameters: "--tray"; Tasks: startup

; No [Registry] section on purpose: the installer writes NOTHING to the registry, so there is nothing for an
; antivirus to block mid-install (this is what caused "RegSetValueEx code 5"). Nova manages its own autostart
; shortcut and context-menu entries at runtime; the context-menu keys are cleaned up on uninstall in [Code].

[Run]
Filename: "{app}\NovaEnhance.exe"; Description: "Start Nova Enhance"; Flags: nowait postinstall skipifsilent
Filename: "{app}\NovaEnhance.exe"; Parameters: "--tray"; Flags: nowait; Check: WizardSilent

[UninstallRun]
Filename: "taskkill.exe"; Parameters: "/F /IM NovaEnhance.exe"; Flags: runhidden; RunOnceId: "StopNova"

[UninstallDelete]
Type: files; Name: "{app}\NovaRibbon64.dll"
Type: files; Name: "{app}\NovaRibbon32.dll"

[Code]
procedure CopyRibbon(Name: String);
begin
  try
    ExtractTemporaryFile(Name);
    if not FileCopy(ExpandConstant('{tmp}\' + Name), ExpandConstant('{app}\' + Name), False) then
      Log('Nova tab file not copied: ' + Name);
  except
    Log('Nova tab file skipped: ' + Name + ' — ' + GetExceptionMessage);
  end;
end;

// ⏻ Close Nova before the files are replaced: ask it (it ends within 5 s), then make sure (an older Nova that does not know --quit).
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Code: Integer;
begin
  Result := '';
  if FileExists(ExpandConstant('{app}\NovaEnhance.exe')) then
  begin
    Exec(ExpandConstant('{app}\NovaEnhance.exe'), '--quit', '', SW_HIDE, ewWaitUntilTerminated, Code);
    Sleep(6000);
    Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM NovaEnhance.exe', '', SW_HIDE, ewWaitUntilTerminated, Code);
    Sleep(800);
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    CopyRibbon('NovaRibbon64.dll');
    CopyRibbon('NovaRibbon32.dll');
  end;
end;

function InitializeSetup(): Boolean;
var Code: Integer;
begin
  Exec('taskkill.exe', '/F /IM NovaEnhance.exe', '', SW_HIDE, ewWaitUntilTerminated, Code);
  Result := True;
end;

// Clean up the right-click "Search with Nova" menu keys on uninstall (Nova creates them at runtime; the
// installer writes no registry at all, so we remove them here instead of with [Registry] uninsdeletekey flags).
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
  begin
    RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Classes\Directory\shell\NovaEnhance.Search');
    RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Classes\Directory\Background\shell\NovaEnhance.Search');
    RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Classes\Drive\shell\NovaEnhance.Search');
  end;
end;
