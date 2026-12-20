#Requires -Version 7.0
[CmdletBinding()]
param(
    [string]$JitPath,
    [string]$AotPath,
    [string]$RunOnceJitPath,
    [string]$RunOnceAotPath,
    [ValidateRange(1, 100000)][int]$Iterations = 20,
    [ValidateRange(0, 100000)][int]$Warmup = 3,
    [string]$Output = (Join-Path $PSScriptRoot '../artifacts/benchmarks/startup.csv'),
    [System.Collections.IDictionary]$Executables = @{}
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (!$JitPath -and !$AotPath -and !$RunOnceJitPath -and !$RunOnceAotPath -and !$Executables.Count) {
    throw 'Supply at least one published executable.'
}

# Process.PeakWorkingSet64 may lose the process after exit. Query its still-open handle
# on Windows so short-lived commands need no polling during the timed interval.
if ($IsWindows -and !('SuperCliBenchmarks.Memory' -as [type])) {
    Add-Type -Namespace SuperCliBenchmarks -Name Memory -MemberDefinition @'
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    struct Counters {
        public uint Size, PageFaultCount;
        public UIntPtr PeakWorkingSetSize, WorkingSetSize;
        public UIntPtr PeakPagedPool, PagedPool, PeakNonPagedPool, NonPagedPool, Pagefile, PeakPagefile;
    }
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern bool K32GetProcessMemoryInfo(IntPtr process, out Counters counters, int size);
    public static ulong PeakBytes(IntPtr handle) {
        int size = System.Runtime.InteropServices.Marshal.SizeOf<Counters>();
        return K32GetProcessMemoryInfo(handle, out var counters, size) ? counters.PeakWorkingSetSize.ToUInt64() : 0;
    }
'@
}

$targets = [ordered]@{ JIT = $JitPath; AOT = $AotPath; RunOnceJIT = $RunOnceJitPath; RunOnceAOT = $RunOnceAotPath }
foreach ($entry in $Executables.GetEnumerator()) {
    $targets.Add($entry.Key, $entry.Value)
}
$cases = foreach ($target in $targets.GetEnumerator()) {
    if (!$target.Value) { continue }
    $exe = (Resolve-Path -LiteralPath $target.Value).ProviderPath
    foreach ($scenario in 'ping', 'run') {
        $info = [Diagnostics.ProcessStartInfo]::new($exe)
        $info.UseShellExecute = $false
        $info.RedirectStandardOutput = $true
        $info.RedirectStandardError = $true
        $info.ArgumentList.Add('probe')
        $info.ArgumentList.Add($scenario)
        if ($scenario -eq 'run') {
            foreach ($token in '--str', 'hello world', '--number', '13', '--flag') { $info.ArgumentList.Add($token) }
        }
        [pscustomobject]@{ Runtime = $target.Key; Scenario = $scenario; StartInfo = $info; Expected = ($scenario -eq 'ping' ? 5 : 7) }
    }
}

function Measure-CommandStartup($Case, $Round) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $process = [Diagnostics.Process]::Start($Case.StartInfo)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit(30000)) {
            $process.Kill($true)
            throw "$($Case.Runtime) $($Case.Scenario) timed out."
        }
        $timer.Stop()
        if ($process.ExitCode -ne $Case.Expected -or $stdout.Result.Length -or $stderr.Result.Length) {
            throw "$($Case.Runtime) $($Case.Scenario) exited $($process.ExitCode), expected $($Case.Expected) with empty output. $($stdout.Result)$($stderr.Result)"
        }
        $peak = if ($IsWindows) { [SuperCliBenchmarks.Memory]::PeakBytes($process.Handle) }
        [pscustomobject]@{
            Round = $Round
            Runtime = $Case.Runtime
            Scenario = $Case.Scenario
            ElapsedMs = $timer.Elapsed.TotalMilliseconds
            PeakMiB = if ($peak -gt 0) { $peak / 1MB }
            ExitCode = $process.ExitCode
            Executable = $Case.StartInfo.FileName
        }
    }
    finally { $process.Dispose() }
}

function Get-SampleMedian([double[]]$Values) {
    if (!$Values.Length) { return }
    [Array]::Sort($Values)
    $middle = $Values.Length -shr 1
    [Math]::Round(($Values[$middle] + $Values[$Values.Length - 1 - $middle]) / 2, 3)
}

$samples = foreach ($round in (1 - $Warmup)..$Iterations) {
    foreach ($case in (Get-Random -InputObject $cases -Count $cases.Count)) {
        $sample = Measure-CommandStartup $case $round
        if ($round -gt 0) { $sample }
    }
}
$file = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Output)
[void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($file))
$samples | Export-Csv -LiteralPath $file
Write-Host "Raw samples saved to $file"
if ($samples.Where({ !$_.PeakMiB }).Count) { Write-Warning 'Missing peak working sets are blank and excluded from medians.' }
$samples | Group-Object Runtime, Scenario | ForEach-Object {
    $peaks = @($_.Group.PeakMiB | Where-Object { $_ -gt 0 })
    [pscustomobject]@{
        Runtime = $_.Group[0].Runtime
        Scenario = $_.Group[0].Scenario
        Samples = $_.Count
        MedianMs = Get-SampleMedian $_.Group.ElapsedMs
        MedianPeakMiB = Get-SampleMedian $peaks
        PeakSamples = $peaks.Count
    }
}
