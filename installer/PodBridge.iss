; Inno Setup 6 script. Run installer\build.ps1 rather than compiling this by hand.
; /DTestBuild=1 makes a throwaway variant that can be installed next to a real copy.

#ifndef Version
  #define Version "0.0.0"
#endif

#define RepoUrl "https://github.com/11fanatic11/PodBridge"
#ifdef TestBuild
  #define AppName "PodBridge Installer Test"
  #define AppGuid "{{3F0C6E52-7C8B-4A6E-9B0E-TEST00000001}"
  #define RunValue "PodBridge-InstallerTest"
  #define OutputName "PodBridge-Setup-test"
#else
  #define AppName "PodBridge"
  #define AppGuid "{{B7A9D3C4-5E21-4F88-9C6A-2D1E8F4B7A10}"
  #define RunValue "PodBridge"
  #define OutputName "PodBridge-Setup-" + Version
#endif

[Setup]
AppId={#AppGuid}
AppName={#AppName}
AppVersion={#Version}
AppPublisher=Fanatic
AppPublisherURL=https://fanaticdev.xyz
AppContact=fanatic@fanaticdev.xyz
AppCopyright=Copyright (c) 2026 Fanatic
AppSupportURL={#RepoUrl}/issues
AppUpdatesURL={#RepoUrl}/releases
VersionInfoVersion={#Version}

; Per-user install: no administrator prompt.
PrivilegesRequired=lowest
DefaultDirName={localappdata}\Programs\{#AppName}
DisableProgramGroupPage=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763

LicenseFile=..\LICENSE
SetupIconFile=..\App\Assets\PodBridge.ico
UninstallDisplayIcon={app}\PodBridge.exe
WizardStyle=modern
Compression=lzma2/max
SolidCompression=yes
OutputDir=..\artifacts
OutputBaseFilename={#OutputName}
#ifndef TestBuild
; Ask the user to quit a running PodBridge (it hides in the tray) before replacing files.
AppMutex=PodBridge.SingleInstance
#endif

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "..\artifacts\publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{userprograms}\{#AppName}"; Filename: "{app}\PodBridge.exe"
Name: "{userdesktop}\{#AppName}"; Filename: "{app}\PodBridge.exe"; Tasks: desktopicon

[Registry]
; The app writes this value itself when "Start PodBridge when I sign in" is ticked; remove it on uninstall.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueName: "{#RunValue}"; ValueType: none; Flags: uninsdeletevalue dontcreatekey

[Run]
Filename: "{app}\PodBridge.exe"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent
