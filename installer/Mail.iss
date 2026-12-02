#ifndef AppVersion
  #error AppVersion must be supplied by the build.
#endif

#ifndef PublishDir
  #error PublishDir must point to the self-contained Windows publish directory.
#endif

[Setup]
AppId={{26C33FDA-A773-4839-9A69-602F91AAE1E0}
AppName=Mail
AppVersion={#AppVersion}
AppPublisher=SysadminAnywhere
DefaultDirName={localappdata}\Programs\SysadminAnywhere\Mail
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputBaseFilename=Mail-{#AppVersion}-win-x64-setup
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
UninstallDisplayIcon={app}\Mail.App.exe

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\Mail"; Filename: "{app}\Mail.App.exe"
