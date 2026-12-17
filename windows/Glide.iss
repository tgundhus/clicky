#ifndef SourceFolder
  #error Build from windows/package-glide.ps1 -WithInstaller
#endif
#define BuildName GetStringFileInfo(SourceFolder + "\Glide.exe", "ProductVersion")

[Setup]
AppId={{72C4F79A-0F69-45FC-90B8-10747B472A6E}
AppName=Glide
AppVersion={#BuildName}
AppVerName=Glide {#BuildName}
AppPublisher=Glide
AppMutex=Local\Glide.Windows.Running
VersionInfoVersion={#GetVersionNumbersString(SourceFolder + "\Glide.exe")}
VersionInfoDescription=Glide for Windows
DefaultDirName={localappdata}\Programs\Glide
DefaultGroupName=Glide
PrivilegesRequired=lowest
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
MinVersion=10.0.22000
DisableProgramGroupPage=yes
DisableDirPage=auto
UsePreviousAppDir=yes
AllowNoIcons=yes
WizardStyle=modern dynamic
SetupIconFile=Clicky\Glide.ico
UninstallDisplayIcon={app}\Glide.exe
OutputBaseFilename=Glide-Setup-x64
Compression=lzma2/fast
SolidCompression=yes
CloseApplications=no
RestartApplications=no
Uninstallable=not ExtractOnly
CreateUninstallRegKey=not ExtractOnly
SetupLogging=no

[Tasks]
Name: "desktopicon"; Description: "Create a &desktop shortcut"; Flags: unchecked

[Files]
Source: "{#SourceFolder}\*"; Excludes: "veya-english-int8.zip"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs
Source: "{#VeyaFolder}\model.onnx"; DestDir: "{app}\models\veya\english"; Flags: ignoreversion
Source: "{#VeyaFolder}\model.onnx.data"; DestDir: "{app}\models\veya\english"; Flags: ignoreversion
Source: "{#VeyaFolder}\rl_agent_config.json"; DestDir: "{app}\models\veya\english"; Flags: ignoreversion
Source: "{#VeyaFolder}\tokenizer\tokenizer.json"; DestDir: "{app}\models\veya\english\tokenizer"; Flags: ignoreversion
Source: "{#VoiceFile}"; DestDir: "{app}\models"; DestName: "ggml-large-v3-turbo-q8_0.bin"; Flags: ignoreversion nocompression

[Icons]
Name: "{userprograms}\Glide"; Filename: "{app}\Glide.exe"; WorkingDir: "{app}"; Check: not ExtractOnly
Name: "{userdesktop}\Glide"; Filename: "{app}\Glide.exe"; WorkingDir: "{app}"; Tasks: desktopicon; Check: not ExtractOnly

[Run]
Filename: "{app}\Glide.exe"; WorkingDir: "{app}"; Description: "Open Glide"; Flags: nowait postinstall skipifsilent; Check: not ExtractOnly

[UninstallDelete]
; Veya writes these two derived files alongside the installed tokenizer.
Type: files; Name: "{app}\models\veya\english\tokenizer\tokenizer.nopost.json"
Type: files; Name: "{app}\models\veya\english\tokenizer\tokenizer.nopost.json.meta"

[Code]
function ExtractOnly: Boolean;
begin
  { Isolated package verification uses /EXTRACTONLY=1 /VERYSILENT /DIR=... }
  Result := WizardSilent and (ExpandConstant('{param:EXTRACTONLY|0}') = '1');
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Target: String;
begin
  Result := '';
  if ExpandConstant('{param:EXTRACTONLY|0}') = '1' then begin
    { Never fall back to a previous installation, even if /DIR is omitted
      or a second command-line option overrides it. }
    Target := ExpandConstant('{param:DIR|}');
    if (not ExtractOnly) or (Target = '') or
        (CompareText(Target, WizardDirValue) <> 0) or
        DirExists(WizardDirValue) or FileExists(WizardDirValue) then
      Result := 'Extract-only mode requires a new directory specified by /DIR in silent mode.';
  end;
end;
