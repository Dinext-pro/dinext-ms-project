#define AddInRegistryKey "Software\Microsoft\Office\MS Project\Addins\Dinext.Project.AddIn"

[Setup]
AppId={{877EF5F5-D7F8-45B7-8CC6-43F92115F78F}
AppName=Dinext for Microsoft Project
AppVersion={#ProductVersion}
AppPublisher=Dinext
DefaultDirName={localappdata}\Dinext\ProjectAddIn
DisableDirPage=yes
DisableProgramGroupPage=yes
DisableReadyPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x86compatible
ArchitecturesInstallIn64BitMode=x64compatible
RestartApplications=no
OutputDir={#ReleaseDirectory}
OutputBaseFilename=Dinext-Project-AddIn-{#ProductVersion}
Compression=lzma2
SolidCompression=yes

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "ru"; MessagesFile: "compiler:Languages\Russian.isl"

[CustomMessages]
en.ProjectRequired=Install Microsoft Project Desktop 2019, 2021 or 2024 (32-bit or 64-bit) before installing the Dinext add-in.
ru.ProjectRequired=Перед установкой надстройки Dinext установите Microsoft Project Desktop 2019, 2021 или 2024 (32- или 64-разрядный).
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

#include "ProjectCompatibility.iss"

function ManifestUri(Param: String): String;
begin
  Result := ExpandConstant('{app}\Dinext.Project.AddIn.vsto');
  StringChangeEx(Result, '%', '%25', True);
  StringChangeEx(Result, '#', '%23', True);
  StringChangeEx(Result, ' ', '%20', True);
  StringChangeEx(Result, '\', '/', True);
  Result := 'file:///' + Result + '|vstolocal';
end;

function HasProjectInRegistry(Root: Integer): Boolean;
var
  Platform, Products: String;
begin
  Result := False;
  if not RegQueryStringValue(Root, OfficeConfiguration, 'Platform', Platform) or
     not RegQueryStringValue(Root, OfficeConfiguration, 'ProductReleaseIds', Products) then
    Exit;
  Result := SupportsProjectRelease(Platform, Products);
end;

function HasFrameworkInRegistry(Root: Integer): Boolean;
var
  Release: Cardinal;
begin
  Result := RegQueryDWordValue(Root, FrameworkSetup, 'Release', Release) and (Release >= 528040);
end;

function HasVstoInRegistry(Root: Integer): Boolean;
var
  RuntimeVersion: String;
begin
  Result := RegQueryStringValue(Root, VstoRuntimeSetup + '\v4', 'Version', RuntimeVersion) or
    RegQueryStringValue(Root, VstoRuntimeSetup + '\v4R', 'Version', RuntimeVersion);
end;

function InitializeSetup(): Boolean;
var
  HasProject, HasFramework, HasRuntime: Boolean;
  Requirement: String;
begin
  HasProject := HasProjectInRegistry(HKLM32);
  HasFramework := HasFrameworkInRegistry(HKLM32);
  HasRuntime := HasVstoInRegistry(HKLM32);
  if IsWin64 then
  begin
    HasProject := HasProject or HasProjectInRegistry(HKLM64);
    HasFramework := HasFramework or HasFrameworkInRegistry(HKLM64);
    HasRuntime := HasRuntime or HasVstoInRegistry(HKLM64);
  end;

  Requirement := '';
  if not HasProject then
    Requirement := 'ProjectRequired'
  else if not HasFramework then
    Requirement := 'FrameworkRequired'
  else if not HasRuntime then
    Requirement := 'RuntimeRequired';

  Result := Requirement = '';
  if not Result then
    SuppressibleMsgBox(CustomMessage(Requirement), mbError, MB_OK, IDOK);
end;
