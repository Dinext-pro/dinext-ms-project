const
  SupportedProjectIds =
    ',projectpro2019retail,projectpro2019volume,projectstd2019retail,projectstd2019volume,' +
    'projectpro2021retail,projectpro2021volume,projectstd2021retail,projectstd2021volume,' +
    'projectpro2024retail,projectpro2024volume,projectstd2024retail,projectstd2024volume,';

function SupportsProjectRelease(Platform, Products: String): Boolean;
var
  ProductId: String;
  Separator: Integer;
begin
  Result := False;
  Platform := LowerCase(Trim(Platform));
  if (Platform <> 'x86') and (Platform <> 'x64') then
    Exit;

  repeat
    Separator := Pos(',', Products);
    if Separator = 0 then
      ProductId := Products
    else
    begin
      ProductId := Copy(Products, 1, Separator - 1);
      Delete(Products, 1, Separator);
    end;

    if Pos(',' + LowerCase(Trim(ProductId)) + ',', SupportedProjectIds) > 0 then
    begin
      Result := True;
      Exit;
    end;
  until Separator = 0;
end;
