[Setup]
AppName=Dinext Project installer compatibility tests
AppVersion=1.0
CreateAppDir=no
Uninstallable=no
PrivilegesRequired=lowest
OutputBaseFilename=Test-ProjectAddInCompatibility

[Code]
#include "..\..\installer\ProjectCompatibility.iss"

var
  Cases, Failures: Integer;

procedure CheckCompatibility(Platform, Products: String; Expected: Boolean);
begin
  Cases := Cases + 1;
  if SupportsProjectRelease(Platform, Products) <> Expected then
  begin
    Failures := Failures + 1;
    Log('Unexpected compatibility: ' + Platform + ' / ' + Products);
  end;
end;

procedure CheckProduct(Products: String);
begin
  CheckCompatibility('x86', Products, True);
  CheckCompatibility('x64', Products, True);
end;

function InitializeSetup(): Boolean;
begin
  CheckProduct('ProjectPro2019Retail');
  CheckProduct('ProjectPro2019Volume');
  CheckProduct('ProjectStd2019Retail');
  CheckProduct('ProjectStd2019Volume');
  CheckProduct('ProjectPro2021Retail');
  CheckProduct('ProjectPro2021Volume');
  CheckProduct('ProjectStd2021Retail');
  CheckProduct('ProjectStd2021Volume');
  CheckProduct('ProjectPro2024Retail');
  CheckProduct('ProjectPro2024Volume');
  CheckProduct('ProjectStd2024Retail');
  CheckProduct('ProjectStd2024Volume');
  CheckCompatibility('X64', 'VisioPro2024Volume, projectstd2024volume ,O365ProPlusRetail', True);
  CheckCompatibility('arm64', 'ProjectPro2024Retail', False);
  CheckCompatibility('', 'ProjectPro2024Retail', False);
  CheckCompatibility('x64', '', False);
  CheckCompatibility('x64', 'ProjectProRetail,ProjectStdRetail', False);
  CheckCompatibility('x64', 'ProjectPro2016Volume', False);
  CheckCompatibility('x64', 'ProjectPro2024RetailPreview,VisioStd2024Retail', False);
  Log('Compatibility cases: ' + IntToStr(Cases) + ', failures: ' + IntToStr(Failures));
  Result := False;
end;
