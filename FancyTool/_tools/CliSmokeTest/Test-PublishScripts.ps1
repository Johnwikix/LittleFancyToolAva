# 仅验证三个发布脚本的参数、目录所有权与失败收尾。不会调用安装器、写注册表或修改 PATH。
# 使用真实 dotnet publish / msbuild 处理极小的测试工程。生产包和 Inno Setup 本身仍需另行验证。
[CmdletBinding()]
param([Parameter(Mandatory)][string]$WorkDirectory)

$ErrorActionPreference = "Stop"
$project = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot "../..")).Path
$work = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($WorkDirectory)
$root = (New-Item -ItemType Directory -Path $work -ErrorAction Stop).FullName
$cli = Join-Path $root "FancyTool.Cli"
$dist = Join-Path $root "distribution files"
$artifacts = Join-Path $root "isolated build"
[IO.Directory]::CreateDirectory($cli) | Out-Null
[IO.Directory]::CreateDirectory((Join-Path $dist "stage/win-x64")) | Out-Null
foreach ($script in @("publish-win.ps1", "pack-win-installer.ps1", "publish-linux-deb.ps1")) {
    Copy-Item -LiteralPath (Join-Path $project $script) -Destination $root
}

function Assert-PublishResult([bool]$Condition, [string]$Description) {
    if (-not $Condition) { throw $Description }
    Write-Output "PASS $Description"
}

# 无本机 ISCC 时，至少守住发布负载、菜单、语言和卸载挂钩。这里不执行安装器代码。
$inno = Get-Content -LiteralPath (Join-Path $project 'packaging/fancy-tool-win.iss')
[xml]$platform = Get-Content -LiteralPath (Join-Path $project 'WindowsInference.props') -Raw
$minVersion = ([version]$platform.Project.PropertyGroup.SupportedOSPlatformVersion).ToString(3)
Assert-PublishResult ($inno -contains "MinVersion=$minVersion") 'Inno minimum Windows version matches the GUI'
$sections = @($inno | Where-Object { $_ -match '^\[\w+\]$' })
$expected = @('[Setup]', '[Languages]', '[CustomMessages]', '[Tasks]', '[Files]', '[Icons]', '[Run]', '[Code]')
Assert-PublishResult (@($expected | Where-Object { $_ -notin $sections }).Count -eq 0) 'Inno sections (static)'
Assert-PublishResult (@($inno -match '^Source: "\{#MyAppPublishDir\}\\\*".*recursesubdirs').Count -eq 1) 'Inno recursive payload (static)'
Assert-PublishResult (@($inno -match '^(english|chinesesimplified)\.CliPathWarning=').Count -eq 2) 'Inno bilingual PATH warning (static)'
Assert-PublishResult ($inno -contains 'ChangesEnvironment=yes' -and
    @($inno -match '^procedure CurUninstallStepChanged\(').Count -eq 1) 'Inno environment and uninstall hooks (static)'

# 只提供脚本会调用的 MSBuild 入口。CreateDeb 故意成功退出且不产包，复现误报旧包的情况。
$definition = @(
    '<Project>',
    '  <PropertyGroup><VersionPrefix>1.2.3.4</VersionPrefix></PropertyGroup>',
    '  <Target Name="Restore" />',
    '  <Target Name="Publish">',
    '    <MakeDir Directories="$(PublishDir)" />',
    '    <WriteLinesToFile File="$(PublishDir)/ENTRY" Lines="$(Configuration)|$(RuntimeIdentifier)|$(ArtifactsPath)" Overwrite="true" />',
    '  </Target>',
    '  <Target Name="CreateDeb">',
    '    <WriteLinesToFile File="$(MSBuildProjectDirectory)/deb-arguments.txt" Lines="$(PublishAot)|$(RuntimeIdentifier)|$(ArtifactsPath)|$(PackageMaintainer)|$(DebHomepage)" Overwrite="true" />',
    '  </Target>',
    '</Project>'
)
Set-Content -LiteralPath (Join-Path $root "FancyToolAva.csproj") -Value ($definition.Replace("ENTRY", "FancyToolAva.exe"))
Set-Content -LiteralPath (Join-Path $cli "FancyTool.Cli.csproj") -Value ($definition.Replace("ENTRY", "fancy-tool.exe"))

# 模拟编译器只校验收到的绝对路径并写小型标记文件。不得运行任何输出文件。
$compiler = Join-Path $root "compiler-fixture.ps1"
$fixture = {
    $parameters = @{}
    foreach ($arg in $args) {
        if ($arg -match '^/D([^=]+)=(.+)$') { $parameters[$Matches[1]] = $Matches[2] }
    }
    $payload = $parameters.MyAppPublishDir
    $output = $parameters.MyAppOutputDir
    if (-not [IO.Path]::IsPathFullyQualified($payload) -or -not [IO.Path]::IsPathFullyQualified($output)) { exit 9 }
    if (-not [IO.File]::Exists((Join-Path $payload 'FancyToolAva.exe'))) { exit 10 }
    if (-not [IO.File]::Exists((Join-Path $payload 'cli/fancy-tool.exe'))) { exit 11 }
    $mode = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'mode.txt'))
    if ($mode -eq "missing") { exit 0 }
    [IO.File]::WriteAllText((Join-Path $output ($parameters.MyAppOutputBaseFilename + '.exe')), 'fixture')
    if ($mode -eq "error") { exit 12 }
    exit 0
}
[IO.File]::WriteAllText($compiler, $fixture.ToString())
$oldStage = Join-Path $dist "stage/win-x64/user.txt"
$installer = Join-Path $dist "fancy-tool.1.2.3.4.win-x64.exe"
$deb = Join-Path $dist "previous.deb"
foreach ($file in @($oldStage, $installer, $deb)) { [IO.File]::WriteAllText($file, 'keep') }

Push-Location -LiteralPath $root
try {
    & ./publish-win.ps1 -ArtifactsPath $artifacts
    $published = Join-Path $artifacts "publish/FancyToolAva/release_win-x64"
    foreach ($item in @("FancyToolAva.exe", "cli/fancy-tool.exe")) {
        $content = [IO.File]::ReadAllText((Join-Path $published $item))
        Assert-PublishResult ($content.Trim() -eq "Release|win-x64|$artifacts") "isolated publish $item"
    }
    & ./publish-win.ps1 -SkipCli -Configuration Debug
    $standard = Join-Path $root "bin/Debug/net11.0-windows10.0.19041.0/win-x64/publish"
    Assert-PublishResult ([IO.File]::Exists((Join-Path $standard "FancyToolAva.exe"))) "default GUI directory"
    Assert-PublishResult (-not [IO.Directory]::Exists((Join-Path $standard "cli"))) "SkipCli"

    # 只临时设置测试进程的 PATH，发布成功后顺序、大小写和重复项都应保持原样。
    $originalPath = $env:PATH
    try {
        $longPath = $originalPath + [IO.Path]::PathSeparator + $root
        while ($longPath.Length -lt 9000) { $longPath += [IO.Path]::PathSeparator + $root }
        $env:PATH = $longPath
        & ./publish-win.ps1 -ArtifactsPath $artifacts
        Assert-PublishResult ([string]::Equals($env:PATH, $longPath, [StringComparison]::Ordinal)) 'restore long process PATH after publish'
    } finally {
        $env:PATH = $originalPath
    }

    foreach ($mode in @('error', 'missing', 'success')) {
        [IO.File]::WriteAllText((Join-Path $root 'mode.txt'), $mode)
        $failure = $null
        try {
            & ./pack-win-installer.ps1 -IsccPath $compiler -OutputDir "distribution files" -ArtifactsPath $artifacts
        } catch {
            $failure = $_.Exception.Message
        }
        if ($mode -eq 'success') {
            if ($failure) { throw $failure }
            Assert-PublishResult ([IO.File]::ReadAllText($installer) -eq 'fixture') "publish new installer after success"
        } else {
            Assert-PublishResult ($null -ne $failure) "reject compiler $mode"
            Assert-PublishResult ([IO.File]::ReadAllText($installer) -eq 'keep') "preserve installer on $mode"
        }
        Assert-PublishResult ([IO.File]::ReadAllText($oldStage) -eq 'keep') "preserve unrelated old staging directory on $mode"
        Assert-PublishResult (@(Get-ChildItem -LiteralPath $dist -Directory -Force -Filter '.fancytool-win-*').Count -eq 0) "clean installer staging on $mode"
    }

    $failure = $null
    try {
        & ./publish-linux-deb.ps1 -Managed -OutputDir "distribution files" -ArtifactsPath $artifacts -Maintainer 'QA team <test@example.invalid>'
    } catch {
        $failure = $_.Exception.Message
    }
    $debArgs = [IO.File]::ReadAllText((Join-Path $root "deb-arguments.txt")).Trim()
    Assert-PublishResult ($debArgs -eq "False|linux-x64|$artifacts|QA team <test@example.invalid>|https://github.com/Johnwikix/LittleFancyToolAva") "managed Linux build arguments and contact"
    Assert-PublishResult ($failure -like '*CreateDeb*非空*' -and [IO.File]::ReadAllText($deb) -eq 'keep') "reject stale Debian package"
    Assert-PublishResult (@(Get-ChildItem -LiteralPath $dist -Directory -Force -Filter '.fancytool-linux-*').Count -eq 0) "clean Debian staging on failure"
    foreach ($badContact in @("QA <test@example.invalid>`r`nVersion: 5", "Name only", "test@example.invalid")) {
        $rejected = $false
        try { & ./publish-linux-deb.ps1 -Managed -OutputDir $dist -Maintainer $badContact }
        catch { $rejected = $_.Exception.Message -like 'Maintainer*' }
        Assert-PublishResult $rejected 'reject invalid package contact'
    }
    if (-not $IsLinux) {
        $failure = $null
        try { & ./publish-linux-deb.ps1 -OutputDir $dist } catch { $failure = $_.Exception.Message }
        Assert-PublishResult ($failure -like '*-Managed*') "explain unsupported cross-OS NativeAOT"
    }
} finally {
    Pop-Location
}
