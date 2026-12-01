param(
    [string]$ExePath = ".\artifacts\stage-portable\WinLucent.exe",
    [int]$WarmupSeconds = 300,
    [int]$ForegroundSeconds = 600,
    [int]$MinimizedSeconds = 86400,
    [int]$SampleIntervalSeconds = 10
)

$ErrorActionPreference = "Stop"

Add-Type @"
using System;
using System.Runtime.InteropServices;
public class WinLucentBenchCtl {
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
}
"@

function Measure-Phase([System.Diagnostics.Process]$proc, [string]$name, [int]$durationSec, [int]$intervalSec) {
    $cores = [Environment]::ProcessorCount
    $proc.Refresh()
    $cStart = $proc.TotalProcessorTime.TotalSeconds
    $tStart = Get-Date
    $samples = @()
    $steps = [Math]::Max(1, [int]($durationSec / $intervalSec))

    for ($i = 0; $i -lt $steps; $i++) {
        Start-Sleep -Seconds $intervalSec
        $proc.Refresh()
        if ($proc.HasExited) { throw "WinLucent exited unexpectedly during phase $name." }
        $pwsMiB = (Get-CimInstance Win32_PerfRawData_PerfProc_Process -Filter "IDProcess=$($proc.Id)").WorkingSetPrivate / 1MB
        $samples += [PSCustomObject]@{ Timestamp = Get-Date; PrivateWsMiB = $pwsMiB }
    }

    $proc.Refresh()
    $elapsed = ((Get-Date) - $tStart).TotalSeconds
    $avgCpu = (($proc.TotalProcessorTime.TotalSeconds - $cStart) / $elapsed / $cores) * 100.0
    $avgPws = ($samples | Measure-Object -Property PrivateWsMiB -Average).Average
    $maxPws = ($samples | Measure-Object -Property PrivateWsMiB -Maximum).Maximum

    Write-Host ("[{0}] AvgCPU={1:F2}% (<2%) | AvgPrivateWS={2:F1} MiB (<=150 MiB) | MaxPrivateWS={3:F1} MiB" -f $name, $avgCpu, $avgPws, $maxPws)
    return [PSCustomObject]@{ Phase = $name; AvgCpu = $avgCpu; AvgPwsMiB = $avgPws; MaxPwsMiB = $maxPws; Samples = $samples }
}

$proc = Start-Process -FilePath $ExePath -PassThru
Start-Sleep -Seconds 6
$proc.Refresh()

Write-Host "Started WinLucent PID=$($proc.Id). Warming up for $WarmupSeconds s..."
if ($WarmupSeconds -gt 0) { Start-Sleep -Seconds $WarmupSeconds }

$fg = Measure-Phase $proc "Foreground" $ForegroundSeconds $SampleIntervalSeconds

[WinLucentBenchCtl]::ShowWindow($proc.MainWindowHandle, 6) | Out-Null
$min = Measure-Phase $proc "Minimized" $MinimizedSeconds $SampleIntervalSeconds

[WinLucentBenchCtl]::ShowWindow($proc.MainWindowHandle, 9) | Out-Null

$first10Count = [Math]::Max(1, [int](600 / $SampleIntervalSeconds))
$firstAvg = ($min.Samples | Select-Object -First $first10Count | Measure-Object -Property PrivateWsMiB -Average).Average
$lastAvg = ($min.Samples | Select-Object -Last $first10Count | Measure-Object -Property PrivateWsMiB -Average).Average
$driftMiB = $lastAvg - $firstAvg

Write-Host ("Minimized Memory Drift (last 10m - first 10m): {0:F1} MiB (<= 30 MiB)" -f $driftMiB)

if ($fg.AvgCpu -ge 2.0 -or $min.AvgCpu -ge 2.0 -or $fg.AvgPwsMiB -gt 150.0 -or $min.AvgPwsMiB -gt 150.0 -or $driftMiB -gt 30.0) {
    throw "Resource budget benchmark FAILED."
}
Write-Host "==> Resource budget benchmark PASSED!"
