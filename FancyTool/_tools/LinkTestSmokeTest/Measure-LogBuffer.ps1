# 在独立目录中编译旧版本与工作区的真实日志类型，避免切换分支或改写工作区。
[CmdletBinding()]
param(
    [string]$Baseline = '01ea3854b907d2df96dd41a642672a37f2f52809',
    [string]$RunName = ('log-buffer-' + [Guid]::NewGuid().ToString('N'))
)
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../..'))
$evidence = Join-Path $repo '.qa'
$qa = [IO.Path]::GetFullPath((Join-Path $evidence $RunName))
if ([IO.Path]::GetDirectoryName($qa) -ne $evidence) { throw '测量目录必须直接位于仓库的 .qa 下' }
[void][System.IO.Directory]::CreateDirectory($qa)
$env:FANCYTOOL_DATA_DIRECTORY = Join-Path $qa 'data'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:NUGET_SCRATCH = Join-Path $qa 'nuget-tmp'
$env:TMP = $env:TEMP = Join-Path $qa 'temp'
[void][System.IO.Directory]::CreateDirectory($env:TEMP)
[void][System.IO.Directory]::CreateDirectory($env:NUGET_SCRATCH)
$env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'
$bench = Join-Path $qa 'log-bench'
[void][IO.Directory]::CreateDirectory("$bench/before/Utils")
[void][IO.Directory]::CreateDirectory("$bench/before/FancyTool.Core/Models")
foreach ($sub in 'Utils/LogBuffer.cs','FancyTool.Core/Models/LogEntry.cs','FancyTool.Core/Models/LogKind.cs') {
    $source = git -C $repo show "${Baseline}:FancyTool/$sub"
    if ($LASTEXITCODE) { throw '无法读取基准提交中的源文件' }
    [IO.File]::WriteAllLines("$bench/before/$sub", $source)
}
$contents = @'
using System.Diagnostics;
using System.Globalization;
using FancyToolAva.Models;
using FancyToolAva.Utils;
using Avalonia.Threading;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
Dispatcher.UIThread.VerifyAccess();
var payload = "通信接收测试-" + new string('x', 89);
Console.WriteLine("variant,scenario,run,input_count,rows_after_flush,allocated_current_thread_bytes,elapsed_ms");
foreach (var scenario in new[] { "steady", "burst", "large" })
{
    string sample = scenario == "large" ? new string('A', 12287) : payload;
    int batches = scenario switch { "steady" => 80, "burst" => 1, _ => 20 };
    int lines = scenario == "burst" ? 100000 : 500;
    for (int run = -2; run < 10; run++)
    {
        var log = new LogBuffer(false) { MaxLines = 20_000 };
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        int checksum = 0;
        for (int i = 0; i < batches; i++)
        {
            for (int j = 0; j < lines; j++)
                log.Enqueue(LogKind.Rx, sample);
            log.Flush();
            for (int j = Math.Max(log.Count - 32, 0); j < log.Count; j++)
                checksum += log.Entries[j].TimestampText.Length;
        }
        double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        long bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
        GC.KeepAlive(checksum);
        if (run >= 0) Console.WriteLine($"{args[0]},{scenario},{run + 1},{batches * lines},{log.Count},{bytes},{ms:F4}");
    }
}

'@
[IO.File]::WriteAllText("$bench/Program.cs",$contents.ReplaceLineEndings("`r`n"))
$contents = @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Avalonia" Version="12.1.1" />
    <PackageReference Include="CommunityToolkit.Mvvm" Version="8.4.2" />
    <Compile Include="Program.cs" />
    <Compile Include="$(SourceRoot)/Utils/LogBuffer.cs" />
    <Compile Include="$(SourceRoot)/FancyTool.Core/Models/LogEntry.cs" />
    <Compile Include="$(SourceRoot)/FancyTool.Core/Models/LogKind.cs" />
  </ItemGroup>
</Project>
'@
[IO.File]::WriteAllText("$bench/log-bench.csproj",$contents.ReplaceLineEndings("`r`n"))
foreach ($variant in 'before', 'after') {
    $src = if ($variant -eq 'before') { "$bench/before" } else { Join-Path $repo 'FancyTool' }
    dotnet run --project $bench -c Release --artifacts-path "$qa/bench-$variant" --disable-build-servers -p:NuGetAudit=false "-p:SourceRoot=$src" -- $variant |
        Tee-Object "$qa/log-bench-$variant.csv"
    if ($LASTEXITCODE) { throw "$variant 测量失败" }
}
Write-Host "日志测量结果保存在 $qa"
