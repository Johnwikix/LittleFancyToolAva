; 仅编译并执行 CliPath.iss 中的纯函数。InitializeSetup 始终终止，不安装文件或写注册表。
[Setup]
AppName=FancyTool Path Test
AppVersion=1.0
OutputBaseFilename=TestCliPath
PrivilegesRequired=lowest
Uninstallable=no
CreateAppDir=no
UsePreviousLanguage=no
DisableWelcomePage=yes
DisableReadyPage=yes
DisableFinishedPage=yes

[Code]
#include "..\..\packaging\CliPath.iss"

const
  Entry = 'C:\Program Files\妙妙工具\cli';

var
  Count: Integer;
  Failures: Integer;

procedure Check(Ok: Boolean; const Scenario: String);
begin
  Count := Count + 1;
  if Ok then
    Log('TEST PASS ' + Scenario)
  else
  begin
    Log('TEST FAIL ' + Scenario);
    Failures := Failures + 1;
  end;
end;

procedure RoundTrip(const OldPath, Separator, ExpectedMarker: String; Missing: Boolean);
var
  NewPath, Marker, Updated, AnotherMarker: String;
  Added: Boolean;
begin
  Added := TryAppendCliPath(OldPath, Entry, Missing, NewPath, Marker);
  Check(Added and (NewPath = OldPath + Separator + Entry) and (Marker = ExpectedMarker),
    'append ' + ExpectedMarker);
  Check(not TryAppendCliPath(NewPath, Entry, False, Updated, AnotherMarker)
    and (Updated = NewPath) and (AnotherMarker = ''), 'upgrade ' + ExpectedMarker);
  Check(WithoutInstalledEntry(NewPath, Entry, Marker) = OldPath, 'remove ' + ExpectedMarker);
end;

function InitializeSetup(): Boolean;
var
  Updated, Marker, Quoted, Edited: String;
begin
  Result := False;
  RoundTrip('', '', 'missing', True);
  RoundTrip('', '', 'empty', False);
  RoundTrip('C:\bin', ';', 'separator', False);
  RoundTrip('C:\bin;', '', 'trailing', False);
  RoundTrip(';;C:\bin;;', '', 'trailing', False);
  Quoted := '  "' + Lowercase(Entry) + '\"  ';
  Check(not TryAppendCliPath(Quoted + ';C:\bin', Entry, False, Updated, Marker),
    'preexisting first item with casing, spaces, quotes and slash');
  Check(not TryAppendCliPath('C:\bin;' + Entry + ';D:\tools', Entry, False, Updated, Marker),
    'preexisting middle item');
  Check(not TryAppendCliPath('C:\bin', 'C:\ambiguous;dir', False, Updated, Marker),
    'invalid separator');
  Check(not PathContains(Entry + '2;C:\bin', Entry), 'similar name');
  Check(WithoutInstalledEntry(Entry + ';D:\tools', Entry, 'missing') = 'D:\tools', 'remove first item');
  Check(WithoutInstalledEntry('C:\bin;' + Entry + ';D:\tools', Entry, 'separator') = 'C:\bin;D:\tools',
    'remove middle item');
  Edited := 'C:\bin;' + Quoted;
  Check(WithoutInstalledEntry(Edited, Entry, 'separator') = Edited, 'preserve manual edit');
  Check(WithoutInstalledEntry('C:\bin;' + Entry + ';' + Entry, Entry, 'separator') = 'C:\bin;' + Entry,
    'remove only one item');
  Check(WithoutInstalledEntry('C:\bin', Entry, 'separator') = 'C:\bin', 'already absent');
  Log('TEST END count=' + IntToStr(Count) + ' failures=' + IntToStr(Failures));
end;
