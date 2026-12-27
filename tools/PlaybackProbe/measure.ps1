# Run after dotnet build tools/PlaybackProbe -c Release. No real media, network or credentials.
param([ValidateRange(1,1000)][int]$Samples = 30)
$ErrorActionPreference = 'Stop'
$exe = (Resolve-Path "$PSScriptRoot/bin/Release/net10.0/PlaybackProbe.exe").Path
foreach ($mode in 'silent','dj') {
    $failed = $timeouts = 0
    $rows = foreach ($i in 0..$Samples) {
        $info = [Diagnostics.ProcessStartInfo]::new($exe)
        $info.UseShellExecute = $false
        $info.CreateNoWindow = $true
        $info.RedirectStandardOutput = $true
        $info.Arguments = "--launch-ticks $([Diagnostics.Stopwatch]::GetTimestamp())"
        if ($mode -eq 'dj') { $info.Arguments += ' --dj' }
        $proc = [Diagnostics.Process]::Start($info)
        try {
            $read = $proc.StandardOutput.ReadToEndAsync()
            if (!$proc.WaitForExit(10000)) {
                $proc.Kill()
                if ($i) { $timeouts++ }
                continue
            }
            if ($proc.ExitCode) {
                if ($i) { $failed++ }
                continue
            }
            if ($i) { $read.Result | ConvertFrom-Json }
        } finally { $proc.Dispose() }
    }
    foreach ($key in 'setup','ready','first','speech','switches') {
        $values = @($rows | ForEach-Object { $_.$key } | Where-Object { $null -ne $_ } | Sort-Object)
        $n = $values.Count
        if ($n) {
            [pscustomobject]@{
                Mode = $mode
                Stage = $key
                Count = $n
                FailedProcesses = $failed
                TimedOutProcesses = $timeouts
                MedianMs = [math]::Round(($values[[math]::Floor(($n-1)/2)] + $values[[math]::Floor($n/2)]) / 2, 4)
                P95Ms = [math]::Round($values[[math]::Ceiling(0.95*$n)-1], 4)
            }
        }
    }
    if ($failed -or $timeouts) { throw "$mode failed=$failed timeout=$timeouts" }
}
