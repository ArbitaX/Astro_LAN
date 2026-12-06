#ifndef AppVersion
  #define AppVersion "0.1.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\publish\win-x64"
#endif

[Setup]
AppId={{8D6F7C4E-2B5A-4E91-9A3C-5E1B2F4A7D10}
AppName=Astro LAN
AppVersion={#AppVersion}
AppPublisher=Astro LAN
DefaultDirName={autopf}\Astro LAN
DefaultGroupName=Astro LAN
DisableProgramGroupPage=yes
OutputDir=..\publish\installer
OutputBaseFilename=AstroLAN-Setup-{#AppVersion}-win-x64
SetupIconFile=..\src\AstroLan.UI\Assets\astro-lan.ico
Compression=lzma2/ultra64
SolidCompression=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
; .NET 10 needs Windows 10 version 1607 (build 14393) or newer.
MinVersion=10.0.14393
UninstallDisplayIcon={app}\AstroLan.UI.exe

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\Astro LAN"; Filename: "{app}\AstroLan.UI.exe"
Name: "{autodesktop}\Astro LAN"; Filename: "{app}\AstroLan.UI.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\AstroLan.UI.exe"; Description: "{cm:LaunchProgram,Astro LAN}"; Flags: nowait postinstall skipifsilent
