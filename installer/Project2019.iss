#define AddInRegistryKey "Software\Microsoft\Office\MS Project\Addins\Dinext.Project.AddIn"

[Setup]
AppId={{877EF5F5-D7F8-45B7-8CC6-43F92115F78F}
AppName=Dinext for Microsoft Project 2019
AppVersion={#ProductVersion}
AppPublisher=Dinext
DefaultDirName={localappdata}\Dinext\ProjectAddIn
DisableDirPage=yes
DisableProgramGroupPage=yes
DisableReadyPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
RestartApplications=no
OutputDir={#ReleaseDirectory}
OutputBaseFilename=Dinext-Project-2019-{#ProductVersion}
Compression=lzma2
SolidCompression=yes

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "ru"; MessagesFile: "compiler:Languages\Russian.isl"

[CustomMessages]
en.ProjectRequired=Install 64-bit Microsoft Project 2019 before installing the Dinext add-in.
ru.ProjectRequired=Перед установкой надстройки Dinext установите 64-разрядный Microsoft Project 2019.
en.FrameworkRequired=Install Microsoft .NET Framework 4.8 or later before installing the Dinext add-in.
ru.FrameworkRequired=Перед установкой надстройки Dinext установите Microsoft .NET Framework 4.8 или новее.
en.RuntimeRequired=Install Microsoft Visual Studio 2010 Tools for Office Runtime before installing the Dinext add-in.
ru.RuntimeRequired=Перед установкой надстройки Dinext установите Microsoft Visual Studio 2010 Tools for Office Runtime.

[Files]
Source: "{#AddInDirectory}\*"; DestDir: "{app}"; Excludes: "*.pdb"; Flags: ignoreversion recursesubdirs

[Registry]
Root: HKCU; Subkey: "{#AddInRegistryKey}"; ValueName: "Manifest"; ValueType: string; ValueData: "{code:ManifestUri}"; Flags: uninsdeletevalue uninsdeletekeyifempty
Root: HKCU; Subkey: "{#AddInRegistryKey}"; ValueName: "FriendlyName"; ValueType: string; ValueData: "Dinext Project"; Flags: uninsdeletevalue
Root: HKCU; Subkey: "{#AddInRegistryKey}"; ValueName: "Description"; ValueType: string; ValueData: "Dinext project schedule integration"; Flags: uninsdeletevalue
Root: HKCU; Subkey: "{#AddInRegistryKey}"; ValueName: "LoadBehavior"; ValueType: dword; ValueData: "3"; Flags: uninsdeletevalue

[Code]
const
  OfficeConfiguration = 'SOFTWARE\Microsoft\Office\ClickToRun\Configuration';
  FrameworkSetup = 'SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full';
  VstoRuntimeSetup = 'SOFTWARE\Microsoft\VSTO Runtime Setup';

function ManifestUri(Param: String): String;
begin
  Result := ExpandConstant('{app}\Dinext.Project.AddIn.vsto');
  StringChangeEx(Result, '%', '%25', True);
  StringChangeEx(Result, '#', '%23', True);
  StringChangeEx(Result, ' ', '%20', True);
  StringChangeEx(Result, '\', '/', True);
  Result := 'file:///' + Result + '|vstolocal';
end;

function HasProject2019(): Boolean;
var
  Platform, Products: String;
begin
  Result := False;
  if not RegQueryStringValue(HKLM64, OfficeConfiguration, 'Platform', Platform) or
     (LowerCase(Platform) <> 'x64') or
     not RegQueryStringValue(HKLM64, OfficeConfiguration, 'ProductReleaseIds', Products) then
    Exit;

  Products := ',' + LowerCase(Products) + ',';
  Result :=
    (Pos(',projectpro2019retail,', Products) > 0) or (Pos(',projectpro2019volume,', Products) > 0) or
    (Pos(',projectstd2019retail,', Products) > 0) or (Pos(',projectstd2019volume,', Products) > 0);
end;

function InitializeSetup(): Boolean;
var
  Release: Cardinal;
  RuntimeVersion: String;
  Requirement: String;
begin
  Requirement := '';
  if not HasProject2019() then
    Requirement := 'ProjectRequired'
  else if not RegQueryDWordValue(HKLM64, FrameworkSetup, 'Release', Release) or (Release < 528040) then
    Requirement := 'FrameworkRequired'
  else if not (
    RegQueryStringValue(HKLM64, VstoRuntimeSetup + '\v4', 'Version', RuntimeVersion) or
    RegQueryStringValue(HKLM64, VstoRuntimeSetup + '\v4R', 'Version', RuntimeVersion) or
    RegQueryStringValue(HKLM32, VstoRuntimeSetup + '\v4R', 'Version', RuntimeVersion)
  ) then
    Requirement := 'RuntimeRequired';

  Result := Requirement = '';
  if not Result then
    SuppressibleMsgBox(CustomMessage(Requirement), mbError, MB_OK, IDOK);
end;
