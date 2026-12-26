# 核对本项目自建的 x64 MSIX、MSIXBundle 或 MSIXUpload。只读清单和文件，不执行、安装或签名。
# WorkDirectory 用于顺序解开嵌套压缩包，归还文件句柄时由系统删除临时文件。
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PackagePath,
    [Parameter(Mandatory)][string]$PublishDirectory,
    [Parameter(Mandatory)][string]$WorkDirectory
)

$ErrorActionPreference = 'Stop'
$package = (Get-Item -LiteralPath $PackagePath).FullName
$publish = (Get-Item -LiteralPath $PublishDirectory).FullName
$work = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($WorkDirectory)
[IO.Directory]::CreateDirectory($work) | Out-Null

function Test-AppPayload([IO.Compression.ZipArchive]$Archive) {
    $reader = [IO.StreamReader]::new($Archive.GetEntry('AppxManifest.xml').Open())
    try { [xml]$manifest = $reader.ReadToEnd() } finally { $reader.Dispose() }
    [xml]$source = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'Package.appxmanifest') -Raw
    $identity = $manifest.Package.Identity
    if ($identity.Name -cne $source.Package.Identity.Name -or
        $identity.Publisher -cne $source.Package.Identity.Publisher -or $identity.ProcessorArchitecture -ne 'x64') {
        throw '包标识、发布者或架构与源清单不符。'
    }
    $apps = @($manifest.Package.Applications.Application)
    if ($apps.Count -ne 1) { throw "期望仅包含单个 Application 入口，实际 $($apps.Count) 个。" }
    $gui = $apps | Where-Object Id -eq 'App'
    if (!$gui -or $gui.VisualElements.AppListEntry -eq 'none') { throw '主应用入口缺失或被设置为无外设（AppListEntry=none）。' }
    $alias = $gui.Extensions.Extension | Where-Object Category -eq 'windows.appExecutionAlias'
    if ($gui.Executable -cne 'FancyToolAva\FancyToolAva.exe' -or
        !$alias -or $alias.Executable -cne 'cli\fancy-tool.exe' -or
        $alias.EntryPoint -cne 'Windows.FullTrustApplication' -or
        $alias.AppExecutionAlias.ExecutionAlias.Alias -cne 'fancy-tool.exe') {
        throw '应用入口或命令行执行别名缺失或错误。'
    }

    # 发布目录中的 cli\ 要重定位到包根。公开发布包不含调试符号。
    $expected = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
    foreach ($file in Get-ChildItem -LiteralPath $publish -File -Recurse -Force) {
        if ($file.Extension -eq '.pdb') { continue }
        $name = [IO.Path]::GetRelativePath($publish, $file.FullName).Replace('\', '/')
        if (!$name.StartsWith('cli/', [StringComparison]::Ordinal)) { $name = "FancyToolAva/$name" }
        $expected.Add($name, $file.FullName)
    }
    foreach ($name in @('FancyToolAva/FancyToolAva.exe', 'FancyToolAva/FancyToolAva.dll', 'cli/fancy-tool.exe', 'cli/fancy-tool.dll')) {
        if (!$expected.ContainsKey($name)) { throw "缺少发布入口 $name" }
    }
    $payload = @($Archive.Entries | Where-Object { $_.FullName -match '^(FancyToolAva|cli)/' -and $_.Name })
    foreach ($entry in $payload) {
        $name = $entry.FullName
        if (!$expected.ContainsKey($name)) { throw "包内存在重复或非本次发布的文件 $name" }
        $expectedHash = (Get-FileHash -LiteralPath $expected[$name] -Algorithm SHA256).Hash
        $inputStream = $entry.Open()
        try { $actual = (Get-FileHash -InputStream $inputStream -Algorithm SHA256).Hash } finally { $inputStream.Dispose() }
        if ($expectedHash -ne $actual) { throw "包内文件与发布目录的 SHA-256 不符 $name" }
        $expected.Remove($name) | Out-Null
    }
    if ($expected.Count) { throw "包内缺少 $($expected.Count) 个文件，包括 $($expected.Keys | Select-Object -First 1)" }
    [PSCustomObject]@{
        package = [IO.Path]::GetFileName($package)
        identity = $identity.Name
        version = $identity.Version
        minVersions = @($manifest.Package.Dependencies.TargetDeviceFamily.MinVersion)
        gui = $gui.Executable
        cli = $alias.Executable
        alias = $alias.AppExecutionAlias.ExecutionAlias.Alias
        filesVerified = $payload.Count
        cliFiles = @($payload | Where-Object { $_.FullName.StartsWith('cli/') }).Count
    }
}

function Test-PackageStream([IO.Stream]$Stream, [int]$Depth) {
    $archive = [IO.Compression.ZipArchive]::new($Stream, [IO.Compression.ZipArchiveMode]::Read, $true)
    try {
        if ($archive.GetEntry('AppxManifest.xml')) {
            Test-AppPayload $archive
            return
        }
        $nested = @($archive.Entries | Where-Object { $_.Name -match '\.msix(bundle)?$' })
        if ($Depth -ge 2 -or $nested.Count -ne 1) { throw '需要单个 x64 应用的 MSIX、MSIXBundle 或 MSIXUpload。' }
        # 写入随机新文件，避免把数百 MB 的非可寻址压缩流整体读入内存，也不采用包内路径。
        $temporary = Join-Path $work ('.ft-msix-' + [Guid]::NewGuid().ToString('N'))
        $file = [IO.FileStream]::new($temporary, [IO.FileMode]::CreateNew, [IO.FileAccess]::ReadWrite,
            [IO.FileShare]::None, 65536, [IO.FileOptions]::DeleteOnClose)
        try {
            $entry = $nested[0].Open()
            try { $entry.CopyTo($file) } finally { $entry.Dispose() }
            $file.Position = 0
            Test-PackageStream $file ($Depth + 1)
        } finally { $file.Dispose() }
    } finally { $archive.Dispose() }
}

$outer = [IO.File]::OpenRead($package)
try { Test-PackageStream $outer 0 } finally { $outer.Dispose() }
