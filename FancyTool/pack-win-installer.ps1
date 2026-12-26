# 使用本机 Inno Setup 编译自包含安装包。版本与图标来自 GUI 工程。
# -ArtifactsPath 会透传给 publish-win.ps1，不影响最终发行目录。
param(
    [ValidateNotNullOrEmpty()][string]$Configuration = "Release",
    [ValidateNotNullOrEmpty()][string]$OutputDir = "$PSScriptRoot\dist",
    [string]$IsccPath,
    [string]$ArtifactsPath
)

$ErrorActionPreference = "Stop"
$project = Join-Path $PSScriptRoot "FancyToolAva.csproj"
$iss = Join-Path $PSScriptRoot "packaging\fancy-tool-win.iss"
if (-not $IsccPath) {
    $found = Get-Command iscc.exe -CommandType Application -ErrorAction SilentlyContinue
    $candidates = @(
        "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
        "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
        "$env:ProgramFiles\Inno Setup 6\ISCC.exe"
    )
    $IsccPath = if ($found) {
        $found.Source
    } else {
        $candidates | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
    }
}
if (-not $IsccPath -or -not (Test-Path -LiteralPath $IsccPath -PathType Leaf)) {
    throw "未找到 ISCC.exe。请安装 Inno Setup 6，或使用 -IsccPath 指定编译器。"
}
$IsccPath = (Get-Item -LiteralPath $IsccPath).FullName
[xml]$definition = Get-Content -LiteralPath $project -Raw
$version = $definition.Project.PropertyGroup.VersionPrefix | Where-Object { $_ } | Select-Object -First 1
if ($version -notmatch '^\d+(\.\d+){1,3}$') { throw "工程版本号无效：$version" }

$OutputDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDir)
$OutputDir = [IO.Path]::TrimEndingDirectorySeparator([IO.Directory]::CreateDirectory($OutputDir).FullName)
$stage = Join-Path $OutputDir (".fancytool-win-" + [Guid]::NewGuid().ToString("N"))
$owned = New-Item -ItemType Directory -Path $stage -ErrorAction Stop
try {
    # 应用负载、编译输出均用独立新目录，避免把旧包、调试文件或其他版本混入安装包。
    $payload = Join-Path $stage "app"
    $installer = Join-Path $stage "installer"
    [IO.Directory]::CreateDirectory($installer) | Out-Null
    & "$PSScriptRoot\publish-win.ps1" -Configuration $Configuration -Output $payload -ArtifactsPath $ArtifactsPath
    foreach ($name in @("FancyToolAva.exe", "cli\fancy-tool.exe")) {
        $entry = Join-Path $payload $name
        if (-not [IO.File]::Exists($entry) -or [IO.FileInfo]::new($entry).Length -eq 0) {
            throw "未生成有效的发布入口：$entry"
        }
    }

    $baseName = "fancy-tool.$version.win-x64"
    $arguments = @(
        "/DMyAppVersion=$version",
        "/DMyAppPublishDir=$payload",
        "/DMyAppOutputDir=$installer",
        "/DMyAppOutputBaseFilename=$baseName",
        "/DMyAppIconFile=$(Join-Path $PSScriptRoot 'Assets\storeIcon.ico')",
        "/DMyAppLicenseFile=$(Join-Path (Split-Path $PSScriptRoot -Parent) 'LICENSE')",
        $iss
    )
    & $IsccPath @arguments
    if ($LASTEXITCODE -ne 0) { throw "ISCC.exe 失败，退出码 $LASTEXITCODE。" }

    $file = Get-Item -LiteralPath (Join-Path $installer "$baseName.exe")
    if ($file.PSIsContainer -or $file.Length -eq 0) { throw "未生成有效的安装包。" }
    $destination = Join-Path $OutputDir $file.Name
    [IO.File]::Move($file.FullName, $destination, $true)
    Write-Host ("已生成 {0}（{1:N0} MB）" -f $destination, ($file.Length / 1MB))
} finally {
    # 只清理本次独占创建的直接子目录，永远不要删除用户已有的 stage\win-x64。
    $current = Get-Item -LiteralPath $stage -Force -ErrorAction SilentlyContinue
    if ($current -and $current.FullName -ceq $owned.FullName -and $current.Parent.FullName -ceq $OutputDir -and
        -not ($current.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $current.FullName -Recurse -Force
    } elseif ($current) {
        Write-Warning "临时目录已发生变化，保留待检查：$stage"
    }
}
