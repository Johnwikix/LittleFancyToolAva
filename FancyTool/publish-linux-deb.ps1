# 通过当前 SDK 的 Packaging.Targets / CreateDeb 生成 Linux x64 包。
# Linux 默认自包含 NativeAOT；其他系统显式传 -Managed 使用托管自包含发布。
param(
    [ValidateNotNullOrEmpty()][string]$Configuration = "Release",
    [ValidateNotNullOrEmpty()][string]$OutputDir = "$PSScriptRoot/dist",
    [switch]$Managed,
    [string]$ArtifactsPath,
    [string]$Maintainer = $env:FANCYTOOL_DEB_MAINTAINER
)

$ErrorActionPreference = "Stop"
if (-not $Managed -and -not $IsLinux) {
    throw "NativeAOT 不支持从当前系统跨 OS 发布 Linux 版本。请在 Linux 构建，或传入 -Managed 生成托管自包含 .deb。"
}

$OutputDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDir)
$OutputDir = [IO.Path]::TrimEndingDirectorySeparator([IO.Directory]::CreateDirectory($OutputDir).FullName)
$project = Join-Path $PSScriptRoot "FancyToolAva.csproj"
$properties = @(
    "-p:Configuration=$Configuration",
    "-p:RuntimeIdentifier=linux-x64",
    "-p:SelfContained=true",
    "-p:PublishAot=$(-not $Managed)"
)
if (![string]::IsNullOrWhiteSpace($Maintainer)) {
    # 只接受一行发布者信息，不能让控制文件字段或 MSBuild 参数混入名称。
    $contact = $null
    if ($Maintainer -match '[\x00-\x1f\x7f]' -or
        ![Net.Mail.MailAddress]::TryCreate($Maintainer, [ref]$contact) -or
        [string]::IsNullOrWhiteSpace($contact.DisplayName)) {
        throw 'Maintainer 需要一行“名称 <邮箱>”。'
    }
    $value = $Maintainer.Trim().Replace('%', '%25').Replace(',', '%2C').Replace(';', '%3B').Replace('"', '%22').Replace('$', '%24')
    $properties += "-p:PackageMaintainer=$value"
} else {
    Write-Warning '当前使用开发包默认维护人。对外发布前请传入 -Maintainer 或设置 FANCYTOOL_DEB_MAINTAINER。'
}
$properties += '-p:DebHomepage=https://github.com/Johnwikix/LittleFancyToolAva'
if ($ArtifactsPath) {
    $ArtifactsPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ArtifactsPath)
    $properties += "-p:UseArtifactsOutput=true", "-p:ArtifactsPath=$ArtifactsPath"
}

# 发布文件与 .deb 都必须来自本次构建。输出目录里的旧包或时间戳不能作为成功依据。
$stage = Join-Path $OutputDir (".fancytool-linux-" + [Guid]::NewGuid().ToString("N"))
$owned = New-Item -ItemType Directory -Path $stage -ErrorAction Stop
try {
    $publishDir = Join-Path $stage "published"
    # 使用同一组全局属性还原并构建，避免还原出的 RID、TFM、运行时包与发布不一致。
    & dotnet msbuild $project -restore -t:CreateDeb @properties "-p:PackageDir=$stage" "-p:PublishDir=$publishDir"
    if ($LASTEXITCODE -ne 0) { throw "CreateDeb 失败，退出码 $LASTEXITCODE。" }

    $packages = @(Get-ChildItem -LiteralPath $stage -File -Filter '*.deb')
    if ($packages.Count -ne 1 -or $packages[0].Length -eq 0) {
        throw "CreateDeb 应在本次构建中生成一个非空 .deb，实际找到 $($packages.Count) 个文件。"
    }
    $destination = Join-Path $OutputDir $packages[0].Name
    [IO.File]::Move($packages[0].FullName, $destination, $true)
    Write-Host "已生成 $destination"
} finally {
    # 只清理本次独占创建的直接子目录。拒绝递归进入替换后的重解析点。
    $current = Get-Item -LiteralPath $stage -Force -ErrorAction SilentlyContinue
    if ($current -and $current.FullName -ceq $owned.FullName -and $current.Parent.FullName -ceq $OutputDir -and
        -not ($current.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $current.FullName -Recurse -Force
    } elseif ($current) {
        Write-Warning "临时目录已发生变化，保留待检查：$stage"
    }
}
