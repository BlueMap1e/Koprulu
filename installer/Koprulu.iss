#ifndef AppVersion
  #define AppVersion "1.3.0"
#endif
#ifndef SourceExe
  #define SourceExe "..\publish\Koprulu-win-x64\Koprulu.exe"
#endif
#ifndef OutputDir
  #define OutputDir "..\publish"
#endif

[Setup]
AppId={{8F6E6A2C-9E2D-4C8B-B17A-7F1B6D4E9C3A}
AppName=Koprulu
AppVersion={#AppVersion}
AppVerName=Koprulu {#AppVersion}
AppPublisher=BlueMaple
AppPublisherURL=https://github.com/BlueMap1e/Koprulu
AppSupportURL=https://github.com/BlueMap1e/Koprulu/issues
DefaultDirName={autopf}\Koprulu
DefaultGroupName=Koprulu
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
SetupIconFile=..\Koprulu.App\Assets\koprulu.ico
UninstallDisplayIcon={app}\Koprulu.exe
LicenseFile=..\LICENSE
OutputDir={#OutputDir}
OutputBaseFilename=Koprulu-Setup-win-x64
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
ShowLanguageDialog=auto

[Languages]
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#SourceExe}"; DestDir: "{app}"; DestName: "Koprulu.exe"; Flags: ignoreversion
Source: "..\LICENSE"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\README.md"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\Koprulu"; Filename: "{app}\Koprulu.exe"
Name: "{group}\{cm:UninstallProgram,Koprulu}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\Koprulu"; Filename: "{app}\Koprulu.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\Koprulu.exe"; Description: "{cm:LaunchProgram,Koprulu}"; Flags: nowait postinstall skipifsilent
