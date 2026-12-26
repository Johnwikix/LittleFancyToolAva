{ 生产安装器与 Inno 命令行烟测共用的 PATH 字符串处理。这里不访问注册表。 }
function PathContains(const Path, Entry: String): Boolean;
var
  Start, I: Integer;
  Item: String;
begin
  Result := False;
  Start := 1;
  for I := 1 to Length(Path) + 1 do
  begin
    if (I > Length(Path)) or (Copy(Path, I, 1) = ';') then
    begin
      Item := RemoveBackslashUnlessRoot(RemoveQuotes(Trim(Copy(Path, Start, I - Start))));
      if CompareText(Item, Entry) = 0 then
      begin
        Result := True;
        Exit;
      end;
      Start := I + 1;
    end;
  end;
end;

function TryAppendCliPath(const OldPath, Entry: String; Missing: Boolean;
  var NewPath, Marker: String): Boolean;
begin
  Result := False;
  NewPath := OldPath;
  Marker := '';
  if (Entry = '') or (Pos(';', Entry) <> 0) or PathContains(OldPath, Entry) then
    Exit;

  if Missing then
    Marker := 'missing'
  else if OldPath = '' then
    Marker := 'empty'
  else if OldPath[Length(OldPath)] = ';' then
    Marker := 'trailing'
  else
  begin
    Marker := 'separator';
    NewPath := NewPath + ';';
  end;

  NewPath := NewPath + Entry;
  Result := True;
end;

function WithoutInstalledEntry(const OldPath, Entry, Marker: String): String;
var
  P: Integer;
begin
  Result := OldPath;
  { 保留用户手工编辑、加引号或改写过的条目。只有原始完整字符串匹配时才删除一项。 }
  P := Pos(';' + Entry + ';', ';' + OldPath + ';');
  if P = 0 then
    Exit;
  { P 是原 PATH 中条目的 1 基起点。末尾分号可能原本就存在，不能整体 Trim。 }
  if P + Length(Entry) <= Length(OldPath) then
    Delete(Result, P, Length(Entry) + 1)
  else if (P > 1) and (Marker <> 'trailing') then
    Delete(Result, P - 1, Length(Entry) + 1)
  else
    Delete(Result, P, Length(Entry));
end;
