; Inno Setup script for the FancyTool Windows x64 installer.
; Compiled by ..\pack-win-installer.ps1, which injects every {#MyApp*} value below
; through ISPP /D switches, so paths and version stay in sync with the csproj.
; Invoke iscc by hand only for experimentation.

#define MyAppName "FancyTool"
#define MyAppExeName "FancyToolAva.exe"

[Setup]
; Stable GUID: keeps upgrades in-place instead of side-by-side installs. Regenerate
; only if this package must be treated as a different product.
AppId={{B8B448CF-0288-4FC7-BAEB-C7E4437830ED}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
VersionInfoVersion={#MyAppVersion}
VersionInfoProductName={#MyAppName}
DefaultDirName={autopf}\{#MyAppName}
DisableProgramGroupPage=yes
UninstallDisplayName={#MyAppName}
UninstallDisplayIcon={app}\{#MyAppExeName}
SetupIconFile={#MyAppIconFile}
LicenseFile={#MyAppLicenseFile}
OutputDir={#MyAppOutputDir}
OutputBaseFilename={#MyAppOutputBaseFilename}
Compression=lzma2/normal
SolidCompression=yes
WizardStyle=modern
; 与 WindowsInference.props 的 SupportedOSPlatformVersion 及 MSIX 清单一致。
MinVersion=10.0.18362
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
; Admin rights are not forced: the PrivilegesRequiredOverridesAllowed dialog lets a
; non-elevated user install under %LOCALAPPDATA%\Programs via {autopf}.
PrivilegesRequired=admin
PrivilegesRequiredOverridesAllowed=dialog
; Notify Explorer after the user PATH is updated in [Code].
ChangesEnvironment=yes

[Languages]
; Inno Setup 6 bundles no official Simplified Chinese .isl, so ChineseSimplified.isl
; (community translation, from jrsoftware.org/files/istrans) is vendored here.
; First entry is the fallback for messages a later file lacks. The wizard picks the
; language from the Windows UI locale and shows a dropdown since there is more than one.
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "chinesesimplified"; MessagesFile: "languages\ChineseSimplified.isl"

[CustomMessages]
english.CliPathWarning=The installer could not update your user PATH. Check the CLI directory in Environment Variables.
chinesesimplified.CliPathWarning=安装程序未能更新用户 PATH，请在环境变量中检查 CLI 目录。

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
; *.pdb (debug symbols, roughly half of the publish folder) and the Linux packaging
; artifacts copied into the publish output must not reach the target machine.
Source: "{#MyAppPublishDir}\*"; DestDir: "{app}"; Excludes: "*.pdb,packaging\*"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#MyAppName}}"; Flags: nowait postinstall skipifsilent

[Code]
const
  CliPathKey = 'Software\Sennpai Studio\FancyTool\Installer\CliPath';

function CliDirectory(): String;
begin
  Result := ExpandConstant('{app}\cli');
end;

function CliMarkerName(const Entry: String): String;
begin
  { 用完整目录区分安装位置。竖线不能出现在 Windows 文件名中。 }
  Result := Entry;
  StringChangeEx(Result, '\', '|', True);
end;

procedure WarnPathUpdate();
begin
  Log(CustomMessage('CliPathWarning'));
  SuppressibleMsgBox(CustomMessage('CliPathWarning'), mbError, MB_OK, IDOK);
end;

#include "CliPath.iss"

function PathUnchanged(const Expected: String; WasMissing: Boolean): Boolean;
var
  Current: String;
begin
  if WasMissing then
    Result := not RegValueExists(HKCU, 'Environment', 'Path')
  else
    Result := RegQueryStringValue(HKCU, 'Environment', 'Path', Current) and (Current = Expected);
end;

procedure AddCliToUserPath();
var
  OldPath, NewPath, Entry, Name, Marker: String;
  Missing: Boolean;
begin
  Entry := CliDirectory();
  if Pos(';', Entry) <> 0 then
  begin
    WarnPathUpdate();
    Exit;
  end;

  OldPath := '';
  Missing := not RegQueryStringValue(HKCU, 'Environment', 'Path', OldPath);
  if Missing then
  begin
    { 已有值无法读取时不能把它视为空字符串。 }
    if RegValueExists(HKCU, 'Environment', 'Path') then
    begin
      WarnPathUpdate();
      Exit;
    end;
  end;
  if not TryAppendCliPath(OldPath, Entry, Missing, NewPath, Marker) then
    Exit;

  { 只有安装器确实追加了条目，卸载时才有权移除。升级时保留原来的标记。 }
  Name := CliMarkerName(Entry);
  if not RegWriteStringValue(HKCU, CliPathKey, Name, Marker) then
  begin
    WarnPathUpdate();
    Exit;
  end;
  if not PathUnchanged(OldPath, Marker = 'missing') then
  begin
    RegDeleteValue(HKCU, CliPathKey, Name);
    WarnPathUpdate();
    Exit;
  end;
  if not RegWriteExpandStringValue(HKCU, 'Environment', 'Path', NewPath) then
  begin
    RegDeleteValue(HKCU, CliPathKey, Name);
    WarnPathUpdate();
  end;
end;

procedure RemoveCliFromUserPath();
var
  OldPath, NewPath, Entry, Name, Marker: String;
  Updated: Boolean;
begin
  Entry := CliDirectory();
  Name := CliMarkerName(Entry);
  if not RegQueryStringValue(HKCU, CliPathKey, Name, Marker) then
    Exit;
  if (Marker <> 'missing') and (Marker <> 'empty') and
     (Marker <> 'trailing') and (Marker <> 'separator') then
    Exit;
  if RegQueryStringValue(HKCU, 'Environment', 'Path', OldPath) then
  begin
    NewPath := WithoutInstalledEntry(OldPath, Entry, Marker);
    if NewPath <> OldPath then
    begin
      if not PathUnchanged(OldPath, False) then
      begin
        WarnPathUpdate();
        Exit;
      end;
      if (NewPath = '') and (Marker = 'missing') then
        Updated := RegDeleteValue(HKCU, 'Environment', 'Path')
      else
        Updated := RegWriteExpandStringValue(HKCU, 'Environment', 'Path', NewPath);
      if not Updated then
      begin
        WarnPathUpdate();
        Exit;
      end;
    end;
  end
  else if RegValueExists(HKCU, 'Environment', 'Path') then
  begin
    WarnPathUpdate();
    Exit;
  end;
  RegDeleteValue(HKCU, CliPathKey, Name);
  RegDeleteKeyIfEmpty(HKCU, CliPathKey);
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
    AddCliToUserPath();
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
    RemoveCliFromUserPath();
end;
