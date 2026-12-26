# Windows x64 GUI 以 NativeAOT 发布；托管自包含 CLI 始终位于同一个发行目录的 cli 子目录。
# -ArtifactsPath 隔离所有工程的 bin / obj，供并行构建与复现使用。
param(
    [ValidateNotNullOrEmpty()][string]$Configuration = "Release",
    [string]$Output,
    [switch]$SkipCli,
    [string]$ArtifactsPath
)

$ErrorActionPreference = "Stop"
$framework = "net11.0-windows10.0.19041.0"
$common = @(
    "-c", $Configuration,
    "-f", $framework,
    "-r", "win-x64",
    "-p:PublishSelfContained=true"
)
if ($ArtifactsPath) {
    $ArtifactsPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ArtifactsPath)
    $common += "--artifacts-path", $ArtifactsPath
}

# 对两个工程明确指定相同的发行根目录。不传 -o 时 SDK 默认各自发布到所属工程的 bin 下。
if ($Output) {
    $Output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Output)
} else {
    if ($Configuration -in '.', '..' -or $Configuration.IndexOfAny([IO.Path]::GetInvalidFileNameChars()) -ge 0) {
        throw "无效的配置名称：$Configuration"
    }
    $Output = if ($ArtifactsPath) {
        Join-Path $ArtifactsPath "publish\FancyToolAva\$($Configuration.ToLowerInvariant())_win-x64"
    } else {
        Join-Path $PSScriptRoot "bin\$Configuration\$framework\win-x64\publish"
    }
}

$originalPath = $env:PATH
try {
    # 本机和 CI 的 PATH 可能超过 cmd.exe 上限。VC 环境探测在 cmd 内调用 where，
    # 变量被整个忽略时即使 C++ 已安装也会报找不到链接器。只精简本次发布进程。
    if ($IsWindows -and $originalPath.Length -ge 8191) {
        $dotnetFolder = Split-Path -Parent (Get-Command dotnet.exe -CommandType Application).Source
        $env:PATH = @(
            "$env:SystemRoot\System32", $env:SystemRoot, "$env:SystemRoot\System32\Wbem",
            "$env:SystemRoot\System32\WindowsPowerShell\v1.0", $dotnetFolder, $PSHOME
        ) -join ';'
    }

    & dotnet publish (Join-Path $PSScriptRoot "FancyToolAva.csproj") @common -o $Output
    if ($LASTEXITCODE -ne 0) { throw "GUI 发布失败，退出码 $LASTEXITCODE。" }

    if (-not $SkipCli) {
        $cliProject = Join-Path $PSScriptRoot "FancyTool.Cli\FancyTool.Cli.csproj"
        $cliDir = Join-Path $Output "cli"
        & dotnet publish $cliProject @common -p:PublishAot=false -p:FancyToolMsixBuild=false -o $cliDir
        if ($LASTEXITCODE -ne 0) { throw "CLI 发布失败，退出码 $LASTEXITCODE。" }
    }
} finally {
    $env:PATH = $originalPath
}
