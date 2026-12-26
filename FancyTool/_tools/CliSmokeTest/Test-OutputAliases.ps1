# 同一文件经不同路径出现时，显式覆盖也不能写回输入。
# 在支持链接的本地卷运行。脚本只在新建的工作目录中创建测试文件。
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Cli,
    [Parameter(Mandatory)][string]$WorkDirectory
)

$ErrorActionPreference = 'Stop'
$exe = (Get-Item -LiteralPath $Cli).FullName
$work = (New-Item -ItemType Directory -Path $WorkDirectory -ErrorAction Stop).FullName
$source = Join-Path $work 'source'
$alias = Join-Path $work 'alias'
$original = Join-Path $source 'inner/long input name.txt'
$linked = Join-Path $alias 'inner/long input name.txt'
$hardlink = Join-Path $work 'other-name.txt'
$distinct = Join-Path $work 'other/long input name.txt'
[IO.Directory]::CreateDirectory((Split-Path -Parent $original)) | Out-Null
[IO.Directory]::CreateDirectory((Split-Path -Parent $distinct)) | Out-Null
[IO.File]::WriteAllText($original, 'unchanged')
[IO.File]::WriteAllText($distinct, 'unchanged')
New-Item -ItemType HardLink -Path $hardlink -Target $original | Out-Null
$expected = (Get-FileHash -LiteralPath $original).Hash
$common = @('-k', '0123456789abcdef', '--iv', '0123456789abcdef', '--lang', 'en', '--force', '--json')

function Test-OutputPath([string] $From, [string] $To, [string] $Case, [bool] $Allow = $false) {
    $response = & $exe aes encrypt -i $From -o $To @common | ConvertFrom-Json
    if ((Get-FileHash -LiteralPath $original).Hash -ne $expected) { throw "源文件被修改 $Case" }
    if ($Allow) {
        if ($LASTEXITCODE -ne 0 -or (Get-FileHash -LiteralPath $To).Hash -eq $expected) {
            throw "不同文件未按要求替换 $Case"
        }
    } elseif ($LASTEXITCODE -ne 1 -or $response.error -notlike '*different files*') {
        throw "未正确识别同一文件 $Case $($response.error)"
    }
    Write-Output "PASS $Case"
}

$oldData = $env:FANCYTOOL_DATA_DIRECTORY
$oldHome = $env:FANCYTOOL_SKILL_HOME
$linkType = if ($IsWindows) { 'Junction' } else { 'SymbolicLink' }
$created = New-Item -ItemType $linkType -Path $alias -Target $source
try {
    $env:FANCYTOOL_DATA_DIRECTORY = Join-Path $work 'data'
    $env:FANCYTOOL_SKILL_HOME = Join-Path $work 'home'
    Test-OutputPath $original $linked 'linked parent as output'
    Test-OutputPath $linked $original 'linked parent as input'
    Test-OutputPath $original $hardlink 'hard link with a different file name'
    Test-OutputPath $original $distinct 'distinct files with the same name and contents' $true

    $other = Split-Path -Parent $distinct
    foreach ($pair in @(@($source, $other, $linked), @($other, $alias, $original))) {
        $result = & $exe file compare -s $pair[0] -d $pair[1] --csv $pair[2] --force --json --lang en | ConvertFrom-Json
        if ($LASTEXITCODE -ne 2 -or $result.error -notlike '*cannot overwrite*' -or
            (Get-FileHash -LiteralPath $original).Hash -ne $expected) { throw 'CSV 覆盖了参与比较的文件' }
    }
    Write-Output 'PASS CSV protects source and target through a linked directory'
    $csv = Join-Path $work 'results.csv'
    [IO.File]::WriteAllText($csv, 'previous')
    & $exe file compare -s $source -d $other --csv $csv --force --quiet --json | Out-Null
    if ($LASTEXITCODE -ne 0 -or ![IO.File]::ReadAllText($csv).StartsWith('relativePath,')) { throw '无法写入目录外 CSV' }
    Write-Output 'PASS CSV replacement outside both comparison directories'

    if ($IsWindows) {
        Test-OutputPath $original ("\\?\" + $original) 'extended Windows path'
        # 只读取已有短文件名和卷 GUID，不启用 8.3，也不挂载驱动器。
        if (!('FancyToolAliasProbe' -as [type])) {
            Add-Type -TypeDefinition @"
using System.Runtime.InteropServices;
using System.Text;
public static class FancyToolAliasProbe {
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    public static extern uint GetShortPathName(string path, StringBuilder result, int capacity);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    public static extern bool GetVolumeNameForVolumeMountPoint(string root, StringBuilder result, int capacity);
}
"@
        }
        $short = [Text.StringBuilder]::new(32768)
        $count = [FancyToolAliasProbe]::GetShortPathName($original, $short, $short.Capacity)
        if ($count -gt 0 -and $count -lt $short.Capacity -and $short.ToString() -cne $original) {
            Test-OutputPath $original $short.ToString() 'existing 8.3 alias'
        } else { Write-Output 'SKIP no existing 8.3 alias' }

        $root = [IO.Path]::GetPathRoot($original)
        $volume = [Text.StringBuilder]::new(128)
        if ([FancyToolAliasProbe]::GetVolumeNameForVolumeMountPoint($root, $volume, $volume.Capacity)) {
            $volumePath = $volume.ToString() + $original.Substring($root.Length)
            Test-OutputPath $original $volumePath 'volume GUID alias'
        } else { Write-Output 'SKIP volume GUID unavailable' }
    }
} finally {
    $env:FANCYTOOL_DATA_DIRECTORY = $oldData
    $env:FANCYTOOL_SKILL_HOME = $oldHome
    $item = Get-Item -LiteralPath $alias -Force
    if ($item.FullName -ceq $created.FullName -and $item.Parent.FullName -ceq $work -and
        $item.LinkType -eq $linkType -and $item.Target -ceq $source) {
        Remove-Item -LiteralPath $item.FullName -Force
    } else { throw "测试链接已变化，已保留 $alias" }
}
