# 对每次真实 CLI 进程按 10ms 间隔读取工作集峰值，包含程序启动和磁盘读写。
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Cli,
    [Parameter(Mandatory)][string]$OutputDirectory
)
$ErrorActionPreference = 'Stop'
$exe = (Get-Item -LiteralPath $Cli).FullName
$run = (New-Item -ItemType Directory -Path $OutputDirectory -ErrorAction Stop).FullName
$inputPath = Join-Path $run 'zeroes.bin'
$stream = [IO.File]::Create($inputPath)
try { $stream.SetLength(32MB + 1) } finally { $stream.Dispose() }
$results = foreach ($i in 1..3) {
    $encoded = Join-Path $run "round$i.b64"
    $decoded = Join-Path $run "round$i.bin"
    foreach ($mode in @('encode','decode')) {
        $startInfo = [Diagnostics.ProcessStartInfo]::new($exe)
        $startInfo.UseShellExecute = $false
        $startInfo.CreateNoWindow = $true
        $startInfo.RedirectStandardOutput = $true
        $startInfo.RedirectStandardError = $true
        $startInfo.WorkingDirectory = $run
        $startInfo.Environment['FANCYTOOL_DATA_DIRECTORY'] = Join-Path $run 'data'
        $startInfo.Environment['FANCYTOOL_SKILL_HOME'] = Join-Path $run 'home'
        $source = if ($mode -eq 'encode') { $inputPath } else { $encoded }
        $target = if ($mode -eq 'encode') { $encoded } else { $decoded }
        foreach ($arg in @('base64', $mode, '-i', $source, '-o', $target, '-q')) {
            $startInfo.ArgumentList.Add($arg)
        }
        $p = [Diagnostics.Process]::Start($startInfo)
        try {
            $out = $p.StandardOutput.ReadToEndAsync()
            $err = $p.StandardError.ReadToEndAsync()
            $peak = 0L
            $timer = [Diagnostics.Stopwatch]::StartNew()
            while (!$p.WaitForExit(10)) {
                if ($timer.Elapsed.TotalMinutes -gt 3) { throw '单轮运行超时。' }
                $p.Refresh()
                if (!$p.HasExited) {
                    try { $peak = [Math]::Max($peak, $p.PeakWorkingSet64) }
                    catch [InvalidOperationException] { if (!$p.HasExited) { throw } }
                }
            }
            $out.GetAwaiter().GetResult() | Out-Null
            if ($p.ExitCode -ne 0) { throw $err.Result }
            [PSCustomObject]@{
                iteration = $i
                mode = $mode
                bytes = (Get-Item -LiteralPath $inputPath).Length
                elapsedMs = ($p.ExitTime - $p.StartTime).TotalMilliseconds
                peakWorkingSetBytes = $peak
                exit = $p.ExitCode
            }
        } finally {
            if (!$p.HasExited) {
                $p.Kill($true)
                $p.WaitForExit()
            }
            $p.Dispose()
        }
    }
    if ((Get-FileHash -LiteralPath $inputPath).Hash -ne (Get-FileHash -LiteralPath $decoded).Hash) { throw '往返结果不一致。' }
}
$results | ConvertTo-Json | Tee-Object -FilePath (Join-Path $run 'measurements.json')
$env:PROCESSOR_IDENTIFIER
[System.Runtime.InteropServices.RuntimeInformation]::OSDescription
dotnet --version
