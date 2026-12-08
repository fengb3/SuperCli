#Requires -Version 7.0
[CmdletBinding()]
param([string]$Rid = 'win-x64')

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ($Rid -cne 'win-x64' -or ! $IsWindows -or
    [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture -ne 'X64') {
    throw "This acceptance run requires win-x64 on a Windows x64 machine."
}

$repo = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$run = [IO.Directory]::CreateTempSubdirectory('sc8-').FullName
$feed = [IO.Directory]::CreateDirectory((Join-Path $run 'feed')).FullName
$version = '0.0.0-local.' + [guid]::NewGuid().ToString('N')
$log = Join-Path $run 'evidence.jsonl'
$aotDir = Join-Path $run 'aot'
$managedDir = Join-Path $run 'managed'
$mathDir = Join-Path $run 'math'
$statsDir = Join-Path $run 'stats'
$flavors = @($aotDir, $managedDir)

function Save-Event($Event) {
    $Event.time = [DateTimeOffset]::Now.ToString('o')
    ($Event | ConvertTo-Json -Compress -Depth 8) | Add-Content -LiteralPath $log -Encoding utf8
}

trap {
    if (Get-Variable -Name log -Scope Script -ErrorAction SilentlyContinue) {
        Save-Event @{stage='failed'; reason=$_.Exception.Message}
    }
    throw $_
}

# Capture streams concurrently, including the empty argument and its position in argv.
function Invoke-Checked([string]$Exe, [string[]]$Argv, [int]$Exit = 0, [hashtable]$Environment = @{}) {
    $info = [Diagnostics.ProcessStartInfo]::new($Exe)
    $info.WorkingDirectory = $run
    $info.UseShellExecute = $false
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    foreach ($item in $Argv) { $info.ArgumentList.Add($item) }
    foreach ($key in @('FIXTURE_CULTURE', 'FIXTURE_EXTRA_PATH', 'FIXTURE_RECOVER')) {
        [void]$info.Environment.Remove($key)
    }
    foreach ($key in $Environment.Keys) { $info.Environment[$key] = $Environment[$key] }
    $p = [Diagnostics.Process]::Start($info)
    try {
        $stdout = $p.StandardOutput.ReadToEndAsync()
        $stderr = $p.StandardError.ReadToEndAsync()
        if (!$p.WaitForExit(600000)) {
            $p.Kill($true)
            throw "$Exe timed out"
        }
        $event = @{exe=$Exe; argv=$Argv; environment=$Environment; cwd=$run; stdout=$stdout.Result; stderr=$stderr.Result; exit=$p.ExitCode; expectedExit=$Exit}
        Save-Event $event
        if ($event.exit -ne $Exit) {
            throw "$Exe $Argv exited $($event.exit), expected $Exit.$([Environment]::NewLine)$($event.stdout)$($event.stderr)"
        }
        return $event
    }
    finally { $p.Dispose() }
}

function Assert-Equal($Actual, $Expected) {
    if ($Actual -cne $Expected) { throw "Expected [$Expected], got [$Actual]. Evidence: $log" }
}
function Assert-Contains([string]$Actual, [string[]]$Expected) {
    foreach ($item in $Expected) {
        if (!$Actual.Contains($item)) { throw "Missing [$item] in [$Actual]. Evidence: $log" }
    }
}
function Run-Host([string]$Dir, [string[]]$Argv, [int]$Exit = 0, [hashtable]$Environment = @{}) {
    return Invoke-Checked (Join-Path $Dir 'Host.exe') $Argv $Exit $Environment
}
function Get-HelpText([string]$Dir, [string[]]$Argv, [hashtable]$Environment = @{}) {
    $result = Run-Host $Dir $Argv 0 $Environment
    Assert-Equal $result.stderr ''
    return $result.stdout
}
function Assert-Command([string]$Dir, [string[]]$Argv, [string]$Output, [int]$Exit = 0, [string]$ErrorText = '') {
    $result = Run-Host $Dir $Argv $Exit
    Assert-Equal $result.stdout.TrimEnd() $Output
    if ($ErrorText.Length -gt 0) { $ErrorText += [Environment]::NewLine }
    Assert-Equal $result.stderr $ErrorText
}
function Test-Average([string]$Dir) {
    Assert-Command $Dir @('calc','average','--x','2','--y','4') '3'
    Write-Host "$Dir/Host.exe calc average --x 2 --y 4 -> stdout=3 stderr='' exit=0"
}
function Get-HostHashes([string]$Stage) {
    $hashes = [ordered]@{}
    foreach ($path in @("$aotDir/Host.exe", "$managedDir/Host.exe", "$managedDir/Host.dll")) {
        $hashes[$path] = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash
        Write-Host "$Stage SHA256 $($hashes[$path]) $path"
    }
    Save-Event @{stage=$Stage; sha256=$hashes}
    return $hashes
}
function New-Consumer([string]$Fixture, [string]$Folder) {
    $dest = [IO.Directory]::CreateDirectory((Join-Path $run $Folder)).FullName
    Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot $Fixture) -File |
        Where-Object { $_.Extension -in '.cs', '.csproj' } | Copy-Item -Destination $dest
    return (Join-Path $dest "$Fixture.csproj")
}
function Publish-Project([string]$Project, [string]$Out, [string[]]$Flags = @()) {
    Write-Host "Publishing $Project -> $Out"
    $null = Invoke-Checked dotnet (@('publish',$Project,'-c','Release','-r',$Rid,'-o',$Out) + $Flags)
}
function Install-Plugin([string]$From, [string]$To, [string]$Name) {
    $manifest = Get-Item -LiteralPath (Join-Path $From "$Name.supercli.json")
    $catalog = Get-Content -LiteralPath $manifest -Raw | ConvertFrom-Json
    Assert-Equal $catalog.rid $Rid
    $null = Get-Item -LiteralPath (Join-Path $From $catalog.library)
    $dest = [IO.Directory]::CreateDirectory((Join-Path $To "plugins/$Name")).FullName
    # Include any adjacent native runtime dependencies and keep the published layout.
    foreach ($file in Get-ChildItem -LiteralPath $From -File -Recurse) {
        if ($file.Extension -in '.pdb','.dbg') { continue }
        $target = Join-Path $dest ([IO.Path]::GetRelativePath($From, $file.FullName))
        $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
        Copy-Item -LiteralPath $file.FullName -Destination $target
        Assert-Equal (Get-FileHash -LiteralPath $target).Hash (Get-FileHash -LiteralPath $file.FullName).Hash
    }
}

Write-Host "RID=$Rid package=$version artifacts=$run evidence=$log"
Save-Event @{rid=$Rid; version=$version; feed=$feed; artifacts=$run}
$escapedFeed = [Security.SecurityElement]::Escape($feed)
@"
<Project><PropertyGroup>
  <SuperCliVersion>$version</SuperCliVersion>
  <RestoreAdditionalProjectSources>$escapedFeed</RestoreAdditionalProjectSources>
</PropertyGroup></Project>
"@ | Set-Content -LiteralPath (Join-Path $run 'Directory.Build.props') -Encoding utf8
foreach ($package in 'SuperCli','SuperCli.PluginSdk') {
    $project = Join-Path $repo "src/$package/$package.csproj"
    $null = Invoke-Checked dotnet @('pack',$project,'-c','Release','-o',$feed,"-p:PackageVersion=$version")
    $null = Get-Item -LiteralPath (Join-Path $feed "$package.$version.nupkg")
}

$managedFlags = @('-p:PublishAot=false','--self-contained','false')
Publish-Project (New-Consumer Host 'aot-src') $aotDir @('-p:PublishAot=true')
Publish-Project (New-Consumer Host 'managed-src') $managedDir $managedFlags
foreach ($dir in $flavors) {
    $null = [IO.Directory]::CreateDirectory((Join-Path $dir 'plugins'))
    $help = Get-HelpText $dir @('--help')
    Assert-Contains $help @('calc add')
    Assert-Equal ([regex]::Matches($help, '(?m)^  calc \S+').Count) 1
    $unknown = Run-Host $dir @('calc','average') 1
    Assert-Equal $unknown.stderr.TrimEnd() 'Unknown command: average'
    Assert-Equal $unknown.stdout.Trim() (Get-HelpText $dir @('calc','--help')).Trim()
}
$before = Get-HostHashes 'host-only'

Publish-Project (New-Consumer MathExtras 'math-src') $mathDir
Publish-Project (New-Consumer Stats 'stats-src') $statsDir
foreach ($dir in $flavors) {
    Install-Plugin $mathDir $dir MathExtras
    Install-Plugin $statsDir $dir Stats
    Test-Average $dir
}
$nl = [Environment]::NewLine
foreach ($dir in $flavors) {
    $group = Get-HelpText $dir @('calc','--help')
    Assert-Contains $group @('  add ', '  average ', '  stats')
    $root = Get-HelpText $dir @('--help')
    Assert-Contains $root @('calc add','calc average','calc stats min')
    $leaf = Get-HelpText $dir @('calc','average','--help')
    Assert-Contains $leaf @('计算平均值','--x','--y','Example:','calc average --x 2 --y 4')
    Assert-Contains (Get-HelpText $dir @('calc','stats','--help')) @('min')
    Assert-Contains (Get-HelpText $dir @('calc','add','--help')) @('Add two integers','--x','--y')
    $unknown = Run-Host $dir @('calc','未知','--help') 1
    Assert-Equal $unknown.stdout.Trim() $group.Trim()
    Assert-Equal $unknown.stderr.TrimEnd() 'Unknown command: 未知'
    Assert-Command $dir @('calc','add','--x','2','--y','4') '6'
    Assert-Command $dir @('calc','stats','min','--x','9','--y','4') '4'
    foreach ($value in @('', 'two words')) {
        Assert-Command $dir @('calc','echo',$value) ("before", "[$value]", "after" -join $nl)
    }
    Assert-Command $dir @('calc','report','--value','7','--output','markdown') ("## MathReport", '', '- **Value**: 7' -join $nl)
    Assert-Command $dir @('calc','exit','--code','23') '' 23 'Requested exit'
    Assert-Command $dir @('calc','average','--x','2') '' 1 "Required argument '--y' was not provided."
    Assert-Command $dir @('calc','average','--x','bad','--y','2') '' 1 "Failed to parse value 'bad' for argument '--x'."
    foreach ($option in '--x','--X') {
        foreach ($leafName in 'add','average') {
            Assert-Command $dir @('calc',$leafName,$option) '' 1 "Option '$option' requires a value."
            Assert-Command $dir @('calc',$leafName,$option,'错误') '' 1 "Failed to parse value '错误' for argument '$option'."
        }
    }

    $broken = "$dir-broken"
    Copy-Item -LiteralPath $dir -Destination $broken -Recurse
    $catalog = Get-Content -LiteralPath "$broken/plugins/MathExtras/MathExtras.supercli.json" -Raw | ConvertFrom-Json
    $library = [IO.Path]::GetFullPath((Join-Path $broken "plugins/MathExtras/$($catalog.library)"))
    [IO.File]::WriteAllBytes($library, [byte[]](1,2,3))
    Assert-Equal (Get-HelpText $broken @('--help')) $root
    Assert-Equal (Get-HelpText $broken @('calc','--help')) $group
    Assert-Equal (Get-HelpText $broken @('calc','average','--help')) $leaf
    Assert-Command $broken @('calc','add','--x','2','--y','4') '6'
    Assert-Command $broken @('calc','stats','min','--x','9','--y','4') '4'
    $failed = Run-Host $broken @('calc','average','--x','2','--y','4') 1
    Assert-Equal $failed.stdout ''
    Assert-Contains $failed.stderr @('Could not load native library','MathExtras',$library)

    $conflict = "$dir-中文路径"
    Copy-Item -LiteralPath $dir -Destination $conflict -Recurse
    $statsManifest = [IO.Path]::GetFullPath("$conflict/plugins/Stats/Stats.supercli.json")
    $mathManifest = [IO.Path]::GetFullPath("$conflict/plugins/MathExtras/MathExtras.supercli.json")
    $stats = Get-Content -LiteralPath $statsManifest -Raw | ConvertFrom-Json
    foreach ($case in @(
        @{path=@('calc','add'); detail="'calc add' is registered more than once."; source='Host: FixtureHost.HostCommands.Add'},
        @{path=@('calc','average'); detail="'calc average' is registered more than once."; source="Plugin: MathExtras ($mathManifest)"},
        @{path=@('calc','average','min'); detail="'calc average' is both a command and a group."; source="Plugin: MathExtras ($mathManifest)"}
    )) {
        $stats.commands[0].path = $case.path
        $stats | ConvertTo-Json -Depth 16 | Set-Content -LiteralPath $statsManifest -Encoding utf8
        $failed = Run-Host $conflict @('--help') 1 @{FIXTURE_CULTURE='zh-CN'}
        Assert-Equal $failed.stdout ''
        Assert-Contains $failed.stderr @("Command path conflict: $($case.detail)",$case.source,"Plugin: Stats ($statsManifest)")
    }

    foreach ($field in 'schemaVersion','abiVersion') {
        $incompatible = "$dir-版本不兼容-$field"
        Copy-Item -LiteralPath $dir -Destination $incompatible -Recurse
        $manifest = [IO.Path]::GetFullPath("$incompatible/plugins/MathExtras/MathExtras.supercli.json")
        $catalog = Get-Content -LiteralPath $manifest -Raw | ConvertFrom-Json
        $catalog.$field = 1
        $catalog | ConvertTo-Json -Depth 16 | Set-Content -LiteralPath $manifest -Encoding utf8
        $failed = Run-Host $incompatible @('calc','add','--x','2','--y','4') 1 @{FIXTURE_CULTURE='zh-CN'}
        Assert-Equal $failed.stdout ''
        Assert-Equal $failed.stderr "Invalid plugin manifest '$manifest'. Unsupported schemaVersion=$($catalog.schemaVersion), abiVersion=$($catalog.abiVersion). Expected schemaVersion=2, abiVersion=2. Republish the host and plugin with matching SuperCli and SuperCli.PluginSdk packages.$nl"
    }
}

$pure = Join-Path $run 'pure'
Publish-Project (New-Consumer Host 'pure-src') $pure ($managedFlags + '-p:FixturePureHost=true')
$null = [IO.Directory]::CreateDirectory("$pure/plugins")
$empty = Get-HelpText $pure @('--help')
Assert-Equal $empty.Contains('Commands:') $false
Install-Plugin $mathDir $pure MathExtras
$single = Get-HelpText $pure @('--help') @{FIXTURE_EXTRA_PATH="$pure/plugins/MathExtras/MathExtras.supercli.json"}
Assert-Equal ([regex]::Matches($single,'(?m)^  calc average\s').Count) 1
Assert-Equal $single.Contains('calc add') $false
Test-Average $pure
$badBatch = Join-Path $run 'bad-batch'
Install-Plugin $statsDir $badBatch Stats
# The scanner reads this valid top-level manifest before the invalid child.
$batchDirectory = Join-Path $badBatch 'plugins/Stats'
$badChild = [IO.Directory]::CreateDirectory((Join-Path $batchDirectory 'invalid')).FullName
$invalid = Join-Path $badChild 'bad.supercli.json'
'{}' | Set-Content -LiteralPath $invalid
$recover = @{FIXTURE_EXTRA_PATH=$batchDirectory; FIXTURE_RECOVER='1'}
$result = Run-Host $pure @('calc','average','--x','2','--y','4') 0 $recover
Assert-Equal $result.stdout.TrimEnd() '3'
Assert-Contains $result.stderr @('Invalid plugin manifest',[IO.Path]::GetFullPath($invalid))
$result = Run-Host $pure @('--help') 0 $recover
Assert-Equal $result.stdout $single
Assert-Contains $result.stderr @('Invalid plugin manifest')

$profile = Join-Path $run 'profile'
Publish-Project (New-Consumer Host 'profile-src') $profile ($managedFlags + '-p:FixtureProfile=true')
Install-Plugin $mathDir $profile MathExtras
foreach ($flag in @('--help','-h','-?')) {
    Assert-Contains (Get-HelpText $profile @($flag)) @('calc add','calc average','--profile')
    Assert-Contains (Get-HelpText $profile @('calc',$flag)) @('add','average','--profile')
    Assert-Contains (Get-HelpText $profile @('calc','average',$flag)) @('--x','--profile')
    Assert-Contains (Get-HelpText $profile @('calc','add',$flag)) @('--y','--profile')
}
Assert-Equal (Get-HelpText $profile @()) (Get-HelpText $profile @('--help'))
Assert-Equal (Get-HelpText $profile @('calc')) (Get-HelpText $profile @('calc','--help'))
Assert-Command $profile @('--version') '1.0.0'
$unknown = Run-Host $profile @('calc','未知','--help') 1
Assert-Equal $unknown.stderr.TrimEnd() 'Unknown command: 未知'
Assert-Equal $unknown.stdout.Trim() (Get-HelpText $profile @('calc','--help')).Trim()
foreach ($leaf in 'add','average') {
    Assert-Command $profile @('calc',$leaf,'--x','bad') '' 1 "Required global option '--profile' was not provided."
}
Assert-Command $profile @('calc','-p','dev profile','average','--x','2','--y','4') '3'
Assert-Command $profile @('--profile','dev','calc','add','--x','2','--y','4') '6'
foreach ($bad in @(
    @{argv=@('--output','invalid','--output','json','--help'); message="Unknown output format 'invalid'. Known formats: json, markdown."},
    @{argv=@('--help','-p'); message="Option '-p' requires a value."},
    @{argv=@('--count','错误','--help'); message="Failed to parse value '错误' for argument '--count'."},
    @{argv=@('--count','3000000000','--help'); message="Failed to parse value '3000000000' for argument '--count'."},
    @{argv=@('-p','dev','calc','add','--x'); message="Option '--x' requires a value."},
    @{argv=@('-p','dev','calc','add','--X'); message="Option '--X' requires a value."},
    @{argv=@('-p','dev','calc','add','--x','错误'); message="Failed to parse value '错误' for argument '--x'."}
)) {
    $result = Run-Host $profile $bad.argv 1 @{FIXTURE_CULTURE='zh-CN'}
    Assert-Equal $result.stdout ''
    Assert-Equal $result.stderr ($bad.message + $nl)
}

# Verify the literal project and command in the guide actually shipped by this SDK.
$guide = Get-Content -LiteralPath "$run/math-src/.agents/skills/supercli-plugin-sdk/SKILL.md" -Raw
$guideProject = [IO.Directory]::CreateDirectory("$run/guide-src/MathExtras").FullName
foreach ($example in @(@{language='xml';file='MathExtras.csproj'},@{language='csharp';file='Commands.cs'})) {
    $fence = ('\x60{3}' + $example.language + '\r?\n([\s\S]*?)\r?\n\x60{3}')
    $match = [regex]::Match($guide, $fence)
    Assert-Equal $match.Success $true
    $match.Groups[1].Value.Replace('SDK_VERSION',$version) | Set-Content -LiteralPath (Join-Path $guideProject $example.file) -Encoding utf8
}
$guideOutput = Join-Path $run 'guide-out'
Publish-Project "$guideProject/MathExtras.csproj" $guideOutput
$guideHost = Join-Path $run 'guide-host'
$null = [IO.Directory]::CreateDirectory($guideHost)
Get-ChildItem -LiteralPath $managedDir -File | Copy-Item -Destination $guideHost
Install-Plugin $guideOutput $guideHost MathExtras
Assert-Contains (Get-HelpText $guideHost @('--help')) @('calc average')
Assert-Contains (Get-HelpText $guideHost @('calc','--help')) @('average')
Assert-Contains (Get-HelpText $guideHost @('calc','average','--help')) @('--x','--y','calc average --x 2 --y 4')
Test-Average $guideHost

$ctrl = Invoke-Checked py @('-X','utf8',(Join-Path $PSScriptRoot 'Send-TestCtrlC.py'),'ready',"$aotDir/Host.exe",'calc','wait')
Assert-Equal ($ctrl.stdout.TrimEnd() -split '\r?\n' -join $nl) (@('ready','cancelled',"stderr=''",'exit=130') -join $nl)
Assert-Equal $ctrl.stderr ''
Write-Host "Ctrl+C $($ctrl.stdout.TrimEnd())"
Test-Average $aotDir
$after = Get-HostHashes 'installed'
foreach ($file in $before.Keys) { Assert-Equal $after[$file] $before[$file] }
Save-Event @{stage='passed'}
Write-Host "PASS $Rid; hosted binaries unchanged. Evidence: $log"
