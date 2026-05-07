#define MyAppName "TranslateBall"
#define MyAppVersion "0.1.0"
#define MyAppPublisher "TranslateBall"
#define SourceDir "..\publish\TranslateBall"

[Setup]
AppId={{7B387793-ACF5-45C4-BA05-9E763466645E}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
OutputDir=..\installer-output
OutputBaseFilename=TranslateBallSetup
Compression=lzma2
SolidCompression=yes
ArchitecturesAllowed=x64
ArchitecturesInstallIn64BitMode=x64
DisableProgramGroupPage=yes

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\TranslateBall"; Filename: "{app}\DesktopHost.exe"
Name: "{group}\Uninstall TranslateBall"; Filename: "{uninstallexe}"

[Run]
Filename: "{app}\DesktopHost.exe"; Description: "Launch TranslateBall"; Flags: nowait postinstall skipifsilent

[Code]
function WebView2RuntimeInstalled(): Boolean;
var
  Version: String;
begin
  Result :=
    RegQueryStringValue(HKLM, 'SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}', 'pv', Version) or
    RegQueryStringValue(HKLM, 'SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}', 'pv', Version);
end;

function InitializeSetup(): Boolean;
begin
  Result := True;
  if not WebView2RuntimeInstalled() then begin
    MsgBox('Microsoft Edge WebView2 Runtime is required. Install it from Microsoft before installing TranslateBall.', mbCriticalError, MB_OK);
    Result := False;
  end;
end;
