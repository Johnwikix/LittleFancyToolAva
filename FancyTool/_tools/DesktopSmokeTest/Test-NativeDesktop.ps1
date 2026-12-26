# 隐藏运行自包含 Windows 发行物，仅对本次创建并核对了 PID 的主窗口发出关闭请求。
param(
    [Parameter(Mandatory)][string]$PublishDirectory,
    [Parameter(Mandatory)][string]$WorkDirectory,
    [switch]$FirstLaunch,
    [switch]$UnavailableLogs
)
$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw '此测试需要 Windows 桌面环境。' }
if (-not ('DesktopTestWindow' -as [type])) {
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;
public static class DesktopTestWindow {
    delegate bool Step(IntPtr h, IntPtr data);
    [DllImport("user32.dll")] static extern bool EnumWindows(Step visit, IntPtr data);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out int pid);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder text, int length);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder text, int length);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern IntPtr SendMessageTimeout(IntPtr h, int msg, IntPtr w, IntPtr l, uint flags, uint ms, out IntPtr result);
    public static IntPtr Find(int pid, bool verbose) {
        IntPtr found = IntPtr.Zero;
        EnumWindows((window, data) => {
            GetWindowThreadProcessId(window, out int id);
            if(id != pid) return true;
            var name=new StringBuilder(256);
            var title=new StringBuilder(256);
            GetClassName(window,name,name.Capacity);
            GetWindowText(window,title,title.Capacity);
            if (verbose) Console.WriteLine($"pid={pid} class={name} title={title} hwnd={window}");
            if (name.ToString().Contains("Avalonia") && title.Length != 0) found=window;
            return true;
        }, IntPtr.Zero);
        return found;
    }
    public static bool Close(int pid, IntPtr h) {
        if(h==IntPtr.Zero || GetWindowThreadProcessId(h,out int id)==0 || id!=pid) return false;
        if (SendMessageTimeout(h,0,IntPtr.Zero,IntPtr.Zero,2,3000,out _)==IntPtr.Zero) return false;
        return PostMessage(h,0x10,IntPtr.Zero,IntPtr.Zero);
    }
}
'@
}

$publish = (Resolve-Path -LiteralPath $PublishDirectory).Path
$nativeExe = Join-Path $publish 'FancyToolAva.exe'
$outputRoot = Join-Path ([IO.Path]::GetFullPath($WorkDirectory)) ('native-desktop-' + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($outputRoot)
$prefPath = Join-Path $outputRoot 'preferences.json'
$setupComplete = !$FirstLaunch
$seed = @{ Preferences = @{ CliSkillPromptCompleted = $setupComplete; Language = 'zh-CN'; RememberToolInputs = $false } }
[IO.File]::WriteAllText($prefPath, ($seed | ConvertTo-Json -Compress))
$logs = Join-Path $outputRoot 'logs'
if ($UnavailableLogs) { [IO.File]::WriteAllText($logs, 'test placeholder') }
$originalSkills = $env:FANCYTOOL_SKILL_HOME
"root=$outputRoot firstLaunch=$FirstLaunch unavailableLogs=$UnavailableLogs"
$originalRoot = $env:FANCYTOOL_DATA_DIRECTORY
$app = $null
try {
    $env:FANCYTOOL_DATA_DIRECTORY = $outputRoot
    $env:FANCYTOOL_SKILL_HOME = Join-Path $outputRoot 'test-skills'
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $app = Start-Process -FilePath $nativeExe -WorkingDirectory $publish -WindowStyle Hidden -PassThru
    do {
        Start-Sleep -Milliseconds 150
        $app.Refresh()
        $handle = [DesktopTestWindow]::Find($app.Id, $false)
    } until ($app.HasExited -or $handle -ne 0 -or $watch.Elapsed.TotalSeconds -gt 15)
    if ($app.HasExited) { throw "启动时提前退出，退出码 $($app.ExitCode)" }
    $handle = [DesktopTestWindow]::Find($app.Id, $true)
    "process=$($app.Id) hWnd=$handle elapsed=$($watch.ElapsedMilliseconds)ms"
    Start-Sleep -Milliseconds 1400
    $app.Refresh()
    "responding=$($app.Responding) workingSet=$($app.WorkingSet64) private=$($app.PrivateMemorySize64)"
    if (![DesktopTestWindow]::Close($app.Id, $handle)) { throw '没有找到响应的主窗口。' }
    if (!$app.WaitForExit(12000)) { throw '主窗口关闭超时。' }
    "exit=$($app.ExitCode)"
    $state = Join-Path $outputRoot 'view-states.json'
    $prefs = Get-Content -LiteralPath $prefPath -Raw | ConvertFrom-Json
    $view = Get-Content -LiteralPath $state -Raw | ConvertFrom-Json
    "prefs=$($prefs.Preferences.Language) remember=$($prefs.Preferences.RememberToolInputs) stateBytes=$((Get-Item -LiteralPath $state).Length)"
    if (Test-Path -LiteralPath $env:FANCYTOOL_SKILL_HOME) { throw '未选择安装却写入了技能目录。' }
    if ($app.ExitCode -ne 0 -or $prefs.Preferences.CliSkillPromptCompleted -ne $setupComplete -or
        $prefs.Preferences.RememberToolInputs -ne $false -or $prefs.Preferences.Language -ne 'zh-CN' -or $null -eq $view) {
        throw '应用退出码或状态异常。'
    }
    if ($UnavailableLogs) {
        if ([IO.File]::ReadAllText($logs) -cne 'test placeholder') { throw '日志路径原件被改写。' }
    } else {
        $errors = Get-ChildItem -LiteralPath $logs -Filter '*.log' -File | Select-String -Pattern '\[(ERR|FTL)\]'
        if ($errors) { throw "应用日志检测到 $($errors.Count) 项错误。" }
    }
    & (Join-Path $publish 'cli/fancy-tool.exe') --version
    if ($LASTEXITCODE -ne 0) { throw 'CLI 启动失败。' }
} finally {
    $env:FANCYTOOL_DATA_DIRECTORY = $originalRoot
    $env:FANCYTOOL_SKILL_HOME = $originalSkills
    if ($app -and !$app.HasExited) {
        [void]$app.CloseMainWindow()
        if (!$app.WaitForExit(3500)) {
            $app.Kill()
            $app.WaitForExit()
        }
    }
    if ($app) { $app.Dispose() }
}
