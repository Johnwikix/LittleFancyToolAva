#requires -Version 7.4
# 不依赖编译和 GUI。通过 -CheckChanges 同时检查 Git 中的修改和未跟踪文本。
[CmdletBinding()]
param([switch]$CheckChanges)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$project = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$repo = Split-Path -Parent $project
$issues = [Collections.Generic.List[string]]::new()
$utf8 = [Text.UTF8Encoding]::new($false, $true)

function Read-LanguageFile([string]$culture) {
    $file = Join-Path $project "i18n/$culture.json"
    $doc = [Text.Json.JsonDocument]::Parse([IO.File]::ReadAllText($file, $utf8), [Text.Json.JsonDocumentOptions]::new())
    $entries = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
    $groups = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    try {
        foreach ($group in $doc.RootElement.EnumerateObject()) {
            if (!$groups.Add($group.Name)) { $issues.Add("$culture 重复分类 $($group.Name)") }
            if ($group.Name -cin @('language','description','cultureName')) { continue }
            foreach ($item in $group.Value.EnumerateObject()) {
                $name = "$($group.Name).$($item.Name)"
                $value = $item.Value.GetString()
                if (!$entries.TryAdd($name, $value)) { $issues.Add("$culture 重复键 $name") }
                if ([string]::IsNullOrWhiteSpace($value)) { $issues.Add("$culture 空翻译 $name") }
                if ($value -match '\{\d') {
                    try { [void][Text.CompositeFormat]::Parse($value) }
                    catch { $issues.Add("$culture 占位符格式错误 $name") }
                }
            }
        }
    }
    finally { $doc.Dispose() }
    return $entries
}

function Get-ParameterIndexes([string]$message) {
    $placeholders = [regex]::Matches($message, '(?<!\{)\{(\d+)(?=[:,}])')
    return ($placeholders | ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique) -join ','
}

$zh = Read-LanguageFile 'zh-CN'
$en = Read-LanguageFile 'en-US'
$all = [Collections.Generic.HashSet[string]]::new($zh.Keys, [StringComparer]::Ordinal)
$all.UnionWith($en.Keys)
foreach ($name in $all) {
    if (!$zh.ContainsKey($name)) { $issues.Add("zh-CN 缺少 $name") }
    elseif (!$en.ContainsKey($name)) { $issues.Add("en-US 缺少 $name") }
    elseif ((Get-ParameterIndexes $zh[$name]) -cne (Get-ParameterIndexes $en[$name])) {
        $issues.Add("占位符序号不匹配 $name")
    }
}

$references = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
$groups = ($all | ForEach-Object { [regex]::Escape($_.Split('.')[0]) } | Sort-Object -Unique) -join '|'
$patterns = @(
    '\{lan:I18n\s+([\w.]+)',
    '(?:LocalizationRegistry\.Get|new LocalizedOption|GetResource)\(\s*"([\w.]+\.[\w]+)"',
    ('"((?:' + $groups + ')\.[A-Za-z][A-Za-z0-9_]*)"')
)
$strings = [IO.File]::ReadAllText((Join-Path $project 'Services/LocalizationStrings.cs'), $utf8)
$paths = & git -c core.quotepath=false -C $repo ls-files --cached --others --exclude-standard -- 'FancyTool/*.axaml' 'FancyTool/*.cs'
if ($LASTEXITCODE) { throw '无法列出项目文件' }
foreach ($path in $paths) {
    if ($path -match '/(_tools|External|bin|obj)/') { continue }
    $full = Join-Path $repo $path
    if (![IO.File]::Exists($full)) { continue }
    $code = [IO.File]::ReadAllText($full, $utf8)
    foreach ($pattern in $patterns) {
        foreach ($match in [regex]::Matches($code, $pattern)) {
            $name = $match.Groups[1].Value
            if ($name -ceq 'VideoTranscode.Speed_' -and $code.Substring($match.Index + $match.Length) -match '^\s*\+') { continue }
            [void]$references.Add($name)
            if (!$all.Contains($name)) { $issues.Add("$path 未定义 $name") }
        }
    }
    foreach ($match in [regex]::Matches($code, 'LocalizationStrings\.Current\["([\w.]+)"\]')) {
        if (!$strings.Contains('"' + $match.Groups[1].Value + '"')) {
            $issues.Add("$path 未注册 $($match.Groups[1].Value)")
        }
    }
    # 导航和首页从同一个工具编号拼接出三个键，源代码里没有完整的字符串。
    foreach ($match in [regex]::Matches($code, 'Tool<\w+>\(sp,\s*"(\w+)"')) {
        $id = $match.Groups[1].Value
        foreach ($name in @("Nav.Item_$id", "Home.Tile_$($id)_Name", "Home.Tile_$($id)_Desc")) {
            [void]$references.Add($name)
            if (!$all.Contains($name)) { $issues.Add("$path 未定义 $name") }
        }
    }
}

# 对拼接而成的键按实际名称展开，避免漏查配置选项和保存日志的失败路径。
$video = [IO.File]::ReadAllText((Join-Path $project 'ViewModels/VideoTranscodeViewModel.cs'), $utf8)
$labels = [regex]::Match($video, '(?s)PresetLabels\s*\{[^}]*\}\s*=\s*\[(.*?)\];')
if (!$labels.Success) { $issues.Add('未能解析视频编码速度选项') }
foreach ($item in [regex]::Matches($labels.Groups[1].Value, '"(\w+)"')) {
    [void]$references.Add('VideoTranscode.Speed_' + $item.Groups[1].Value)
}
foreach ($channel in @('Serial','Tcp','Udp','MergedLog')) {
    foreach ($id in @('Msg_NoDataToSave','Msg_SaveDialogTitle','Msg_SaveSuccess')) {
        [void]$references.Add("$channel.$id")
    }
}
foreach ($name in $references) {
    if (!$all.Contains($name)) { $issues.Add("未定义 $name") }
}

if ($CheckChanges) {
    $paths = @(& git -c core.quotepath=false -C $repo diff --name-only --diff-filter=ACMR HEAD --)
    if ($LASTEXITCODE) { throw '无法列出 Git 变更' }
    $paths += @(& git -c core.quotepath=false -C $repo ls-files --others --exclude-standard)
    if ($LASTEXITCODE) { throw '无法列出新增文件' }
    $checked = 0
    foreach ($path in $paths) {
        if ($path -notmatch '\.(cs|csproj|axaml|xml|json|ps1|py|md|props|targets|iss|appxmanifest|wapproj|slnx|resw|config|pubxml)$') { continue }
        $content = [IO.File]::ReadAllText((Join-Path $repo $path), $utf8)
        $checked++
        if ($content -match '(?<!\r)\n|\r(?!\n)') { $issues.Add("$path 非 CRLF 行尾") }
    }
    Write-Host "changedTextFiles=$checked"
}
Write-Host "zh-CN=$($zh.Count) en-US=$($en.Count) referenced=$($references.Count) issues=$($issues.Count)"
if ($issues.Count) {
    $issues | Sort-Object -Unique | ForEach-Object { Write-Host $_ }
    exit 1
}
