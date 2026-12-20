#Requires -Version 7.0
[CmdletBinding()]
param(
    [ValidateRange(1, 100000)][int]$Iterations = 20,
    [ValidateRange(0, 100000)][int]$Warmup = 3,
    [switch]$JitOnly,
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '../../artifacts/benchmarks/frameworks')
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (!$IsWindows) { throw 'The publish commands in this script target win-x64.' }

$projects = [ordered]@{
    SuperCliFull = 'SuperCliProbe'
    SuperCliOnce = 'SuperCliProbe'
    Caf = 'Caf'
    SystemCommandLine = 'SystemCommandLine'
    CliFx = 'CliFx'
}
$targets = [ordered]@{}
$modes = if ($JitOnly) { 'JIT' } else { 'JIT', 'AOT' }
foreach ($framework in $projects.Keys) {
    $name = $projects[$framework]
    $project = Join-Path $PSScriptRoot "$name/$name.csproj"
    $exe = if ($name -eq 'CliFx') { 'CliFxProbe.exe' } else { "$name.exe" }
    foreach ($mode in $modes) {
        $label = "$framework-$mode"
        $out = Join-Path $OutputDirectory $label
        $properties = @("-p:ProbeRunOnce=$($framework -eq 'SuperCliOnce')", "-p:ProbeAot=$($mode -eq 'AOT')")
        if ($mode -eq 'JIT') { $properties += '--self-contained', 'false' }
        Write-Host "Publishing $label"
        dotnet publish $project -c Release -r win-x64 @properties -o $out -v:q
        if ($LASTEXITCODE -ne 0) { throw "Publish failed for $label" }
        $targets[$label] = Join-Path $out $exe
    }
}

& (Join-Path $PSScriptRoot '../Measure-Startup.ps1') -Executables $targets -Warmup $Warmup `
    -Iterations $Iterations -Output (Join-Path $OutputDirectory 'startup.csv')
