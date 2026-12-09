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
$workerNative = Join-Path $run 'worker-aot'
$workerManaged = Join-Path $run 'worker-managed'
$workers = @($workerNative, $workerManaged)
$aotFlags = @('-p:PublishAot=true', '-p:PublishTrimmed=true', '-p:EnableAotAnalyzer=true',
    '-p:EnableTrimAnalyzer=true', '-p:ILLinkTreatWarningsAsErrors=true', '-p:IlcTreatWarningsAsErrors=true')
$jsonFlag = '-p:JsonSerializerIsReflectionEnabledByDefault=false'
$cache = Join-Path $run 'packages'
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
    if ($Exe -eq 'dotnet' -and $Argv[0] -ne 'pack') {
        $info.Environment['NUGET_PACKAGES'] = $cache
        $info.Environment['MSBUILDDISABLENODEREUSE'] = '1'
    }
    foreach ($item in $Argv) { $info.ArgumentList.Add($item) }
    foreach ($key in @('FIXTURE_CULTURE', 'FIXTURE_EXTRA_PATH', 'FIXTURE_RECOVER','FIXTURE_JOB_FAILURE')) {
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
    foreach ($path in @("$aotDir/Host.exe", "$managedDir/Host.exe", "$managedDir/Host.dll",
            "$workerNative/WorkerHost.exe", "$workerManaged/WorkerHost.exe", "$workerManaged/WorkerHost.dll",
            "$pure/Host.exe", "$pure/Host.dll", "$profile/Host.exe", "$profile/Host.dll",
            "$docWorkerOut/WorkerHost.exe", "$docWorkerOut/WorkerHost.dll")) {
        $hashes[$path] = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash
        Write-Host "$Stage SHA256 $($hashes[$path]) $path"
    }
    Save-Event @{stage=$Stage; sha256=$hashes}
    return $hashes
}
function Register-HostCopy([string]$Source, [string]$Copy, [string]$Name) {
    foreach ($ext in 'exe','dll') {
        $original = "$Source/$Name.$ext"
        if (!$before.Contains($original)) { continue }
        $file = "$Copy/$Name.$ext"
        $hash = (Get-FileHash -LiteralPath $file).Hash
        Assert-Equal $hash $before[$original]
        $cloneHashes[$file] = $hash
        Save-Event @{stage='host-copy'; source=$original; path=$file; sha256=$hash}
    }
}

function New-Consumer([string]$Fixture, [string]$Folder) {
    $dest = [IO.Directory]::CreateDirectory((Join-Path $run "$Folder/$Fixture")).FullName
    Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot $Fixture) -File |
        Where-Object { $_.Extension -in '.cs', '.csproj' } | Copy-Item -Destination $dest
    if ($Fixture -in 'Host','WorkerHost','ExporterA','ExporterB') {
        $contracts = [IO.Directory]::CreateDirectory((Join-Path $run "$Folder/ServiceContracts")).FullName
        Get-ChildItem (Join-Path $PSScriptRoot 'ServiceContracts') -File | Copy-Item -Destination $contracts
    }
    return (Join-Path $dest "$Fixture.csproj")
}
function Publish-Project([string]$Project, [string]$Out, [string[]]$Flags = $aotFlags) {
    Write-Host "Publishing $Project -> $Out"
    $props = @($Flags | Where-Object { $_ -like '-p:*' }) + $jsonFlag
    if ($Flags -contains '--self-contained') { $props += '-p:SelfContained=false' }
    $null = Invoke-Checked dotnet (@('restore',$Project,'-r',$Rid,'--configfile',"$run/NuGet.Config",'-p:Configuration=Release') + $props)
    $assets = Get-Content -LiteralPath (Join-Path (Split-Path $Project) 'obj/project.assets.json') -Raw | ConvertFrom-Json -AsHashtable
    Assert-Equal ([IO.Path]::GetFullPath(@($assets.packageFolders.Keys)[0]).TrimEnd('\','/')) $cache
    $ids = @('SuperCli')
    if ((Get-Content $Project -Raw).Contains('Include="SuperCli.PluginSdk"')) { $ids += 'SuperCli.PluginSdk' }
    foreach ($id in $ids) {
        Assert-Equal $assets.libraries.Contains("$id/$version") $true
        $restored = Join-Path $cache "$($id.ToLowerInvariant())/$version"
        $source = (Get-Content "$restored/.nupkg.metadata" -Raw | ConvertFrom-Json).source
        Assert-Equal ([IO.Path]::GetFullPath($source)) $feed
        Assert-Equal (Get-FileHash "$restored/$id.$version.nupkg").Hash (Get-FileHash "$feed/$id.$version.nupkg").Hash
    }
    Save-Event @{stage='restored'; project=$Project; version=$version; candidates=$ids; source=$feed; packages=$cache}
    $build = Invoke-Checked dotnet (@('publish',$Project,'--no-restore','-c','Release','-r',$Rid,'-o',$Out,$jsonFlag) + $Flags)
    if ($Flags -contains '-p:PublishAot=false') {
        $runtimeConfig = Get-Content (Join-Path $Out "$([IO.Path]::GetFileNameWithoutExtension($Project)).runtimeconfig.json") -Raw | ConvertFrom-Json
        Assert-Equal $runtimeConfig.runtimeOptions.configProperties.'System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault' $false
    }
    if (($build.stdout + $build.stderr) -match '(?i)\b(?:warning|警告)\s+IL[23]\d{3}\b') { throw "Linker or AOT warning in $Project" }
}
function Install-Plugin([string]$From, [string]$To, [string]$Name) {
    $manifest = Get-Item -LiteralPath (Join-Path $From "$Name.supercli.json")
    $catalog = Get-Content -LiteralPath $manifest -Raw | ConvertFrom-Json
    Assert-Equal $catalog.rid $Rid
    $null = Get-Item -LiteralPath (Join-Path $From $catalog.library)
    $dest = [IO.Directory]::CreateDirectory((Join-Path $To "plugins/$Name")).FullName
    # Include any adjacent native runtime dependencies and keep the published layout.
    foreach ($file in Get-ChildItem -LiteralPath $From -File -Recurse) {
        if ($file.Name -ne $manifest.Name -and $file.Extension -ne '.dll') { continue }
        $target = Join-Path $dest ([IO.Path]::GetRelativePath($From, $file.FullName))
        $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
        Copy-Item -LiteralPath $file.FullName -Destination $target
        $hash = (Get-FileHash -LiteralPath $target).Hash
        Assert-Equal $hash (Get-FileHash -LiteralPath $file.FullName).Hash
        Save-Event @{stage='installed-file'; source=$file.FullName; destination=$target; sha256=$hash}
    }
}

function Get-GuideCode([string]$File, [string]$Language, [int]$Index) {
    $fence = '\x60{3}' + $Language + '\r?\n([\s\S]*?)\r?\n\x60{3}'
    $matches = [regex]::Matches((Get-Content -LiteralPath $File -Raw), $fence)
    if (!$matches.Count) { throw "Missing $Language example in $File" }
    return $matches[$Index].Groups[1].Value
}

Write-Host "RID=$Rid package=$version artifacts=$run evidence=$log"
Save-Event @{rid=$Rid; version=$version; feed=$feed; artifacts=$run}
[xml]$config = Get-Content (Join-Path $PSScriptRoot 'NuGet.fixture.config') -Raw
if ($env:SUPERCLI_TEST_DEPENDENCY_SOURCE) {
    $config.configuration.packageSources.add[1].value = $env:SUPERCLI_TEST_DEPENDENCY_SOURCE
}
$config.Save("$run/NuGet.Config")
$null = Invoke-Checked dotnet @('--info')
Save-Event @{config=(Get-Content "$run/NuGet.Config" -Raw); packages=$cache}
@"
<Project><PropertyGroup>
  <SuperCliVersion>$version</SuperCliVersion>
  <JsonSerializerIsReflectionEnabledByDefault>false</JsonSerializerIsReflectionEnabledByDefault>
</PropertyGroup></Project>
"@ | Set-Content -LiteralPath (Join-Path $run 'Directory.Build.props') -Encoding utf8
$packageHashes = @{}
foreach ($package in 'SuperCli','SuperCli.PluginSdk') {
    $project = Join-Path $repo "src/$package/$package.csproj"
    $null = Invoke-Checked dotnet @('pack',$project,'-c','Release','-o',$feed,"-p:PackageVersion=$version")
    $file = Join-Path $feed "$package.$version.nupkg"
    $packageHashes[$file] = (Get-FileHash -LiteralPath $file).Hash
    Save-Event @{stage='packed'; path=$file; sha256=$packageHashes[$file]}
}

$managedFlags = @('-p:PublishAot=false','--self-contained','false')
Publish-Project (New-Consumer Host 'aot-src') $aotDir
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
Publish-Project (New-Consumer WorkerHost 'wn') $workerNative
Publish-Project (New-Consumer WorkerHost 'wm') $workerManaged $managedFlags
$pure = Join-Path $run 'pure'
Publish-Project (New-Consumer Host 'pure-src') $pure ($managedFlags + '-p:FixturePureHost=true')
$profile = Join-Path $run 'profile'
Publish-Project (New-Consumer Host 'profile-src') $profile ($managedFlags + '-p:FixtureProfile=true')
# Build the commandless worker exactly as documented in the installed host skill.
$docWorker = New-Consumer WorkerHost 'doc-worker-src'
$docSource = Split-Path $docWorker
$diGuide = Join-Path $run 'aot-src/Host/.agents/skills/supercli/references/di.md'
Get-GuideCode $diGuide csharp -1 | Set-Content "$docSource/Program.cs" -Encoding utf8
$docWorkerOut = Join-Path $run 'doc-worker'
Publish-Project $docWorker $docWorkerOut $managedFlags
$null = [IO.Directory]::CreateDirectory("$docWorkerOut/plugins")
$docRun = Invoke-Checked "$docWorkerOut/WorkerHost.exe" @("$docWorkerOut/plugins")
Assert-Equal $docRun.stdout.TrimEnd() (@('0','0') -join [Environment]::NewLine)
function Test-Worker([string]$Dir, [string]$Scenario) {
    $result = Invoke-Checked (Join-Path $Dir 'WorkerHost.exe') @($Scenario)
    Assert-Contains $result.stdout @('module-enumeration=observed',"PASS $Scenario")
    Assert-Equal $result.stderr ''
    if ($Scenario -eq 'scope-drain') {
        Assert-Equal ([regex]::Matches($result.stdout, '(?m)^disposed-A/1\r?$').Count) 1
    }
    if ($Scenario -eq 'jobs') {
        Assert-Contains $result.stdout @('job=jan scope=1 host-count=2','job=feb scope=2 host-count=2','connections=2 binds=1 log-writes=2 jobs=2')
        foreach ($scope in 1,2) {
            foreach ($plugin in 'A','B') {
                Assert-Equal ([regex]::Matches($result.stdout,"(?m)^disposed-$plugin/${scope}\r?$").Count) 1
            }
        }
    }
}
foreach ($dir in $workers) {
    $null = [IO.Directory]::CreateDirectory("$dir/plugins")
    Test-Worker $dir empty
}
$before = Get-HostHashes 'host-only'
$cloneHashes = @{}

Publish-Project (New-Consumer MathExtras 'math-src') $mathDir
Publish-Project (New-Consumer Stats 'stats-src') $statsDir
foreach ($dir in $flavors) {
    Install-Plugin $mathDir $dir MathExtras
    Test-Average $dir
    Install-Plugin $statsDir $dir Stats
    Test-Average $dir
}
foreach ($name in 'ExporterA','ExporterB') {
    $out = Join-Path $run $name
    Publish-Project (New-Consumer $name "$name-src") $out
    $catalog = Get-Content -Raw "$out/$name.supercli.json" | ConvertFrom-Json
    $isA = $name -eq 'ExporterA'
    Assert-Equal $catalog.commands.Count ([int](!$isA))
    foreach ($dir in $workers) {
        Install-Plugin $out $dir $name
        if ($isA) { Test-Worker $dir one }
        else {
            Test-Worker $dir jobs
            Test-Worker $dir scope-drain
        }
    }
    foreach ($dir in $flavors) {
        Install-Plugin $out $dir $name
        if ($isA) {
            Test-Average $dir
            $fault = Run-Host $dir @('client','write') 1
            Assert-Contains $fault.stderr @("Plugin 'ExporterA'", 'IReport.Bind', 'IHostGate')
        } else {
            Assert-Command $dir @('reports','count','--output','markdown') 'host job markdown count 1'
            $fault = Run-Host $dir @('reports','count') 1 @{FIXTURE_JOB_FAILURE='1'}
            Assert-Contains $fault.stderr @("Plugin 'ExporterB'", "Plugin 'Host'", 'IJob.get_Id', 'Command job unavailable.')
        }
    }
}

# Independently recompile a same-ID contract with a changed nested DTO.
$changed = New-Consumer ExporterA 'incompatible'
$contractFile = Join-Path (Split-Path (Split-Path $changed)) 'ServiceContracts/Contracts.cs'
(Get-Content $contractFile -Raw).Replace('record Item(string? Text)', 'record Item(string? Text, int Revision = 2)') |
    Set-Content $contractFile -Encoding utf8
Publish-Project $changed "$run/changed"
foreach ($dir in $workers) {
    $alternate = "$dir-mismatch"
    $null = [IO.Directory]::CreateDirectory($alternate)
    Get-ChildItem $dir -File | Copy-Item -Destination $alternate
    Register-HostCopy $dir $alternate WorkerHost
    Install-Plugin "$run/changed" $alternate ExporterA
    Test-Worker $alternate mismatch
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
    Register-HostCopy $dir $broken Host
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

    Assert-Command $broken @('--version') '1.0.0'
    Copy-Item -LiteralPath (Join-Path ([Environment]::SystemDirectory) 'version.dll') -Destination $library -Force
    $failed = Run-Host $broken @('calc','average','--x','2','--y','4') 1
    Assert-Contains $failed.stderr @("Could not find export 'supercli_connect_v2'", $library)
    Copy-Item -LiteralPath (Join-Path $statsDir 'Stats.dll') -Destination $library -Force
    $failed = Run-Host $broken @('calc','average','--x','2','--y','4') 1
    Assert-Contains $failed.stderr @('Plugin catalog fingerprint mismatch')

    $conflict = "$dir-中文路径"
    Copy-Item -LiteralPath $dir -Destination $conflict -Recurse
    Register-HostCopy $dir $conflict Host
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
        Register-HostCopy $dir $incompatible Host
        $manifest = [IO.Path]::GetFullPath("$incompatible/plugins/MathExtras/MathExtras.supercli.json")
        $catalog = Get-Content -LiteralPath $manifest -Raw | ConvertFrom-Json
        $catalog.$field = 1
        $catalog | ConvertTo-Json -Depth 16 | Set-Content -LiteralPath $manifest -Encoding utf8
        $failed = Run-Host $incompatible @('calc','add','--x','2','--y','4') 1 @{FIXTURE_CULTURE='zh-CN'}
        Assert-Equal $failed.stdout ''
        Assert-Equal $failed.stderr "Invalid plugin manifest '$manifest'. Unsupported schemaVersion=$($catalog.schemaVersion), abiVersion=$($catalog.abiVersion). Expected schemaVersion=2, abiVersion=2. Republish the host and plugin with matching SuperCli and SuperCli.PluginSdk packages.$nl"
    }
}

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
$legacy = Get-Content -Raw "$statsDir/Stats.supercli.json" | ConvertFrom-Json
$legacy.schemaVersion = $legacy.abiVersion = 1
$legacy | ConvertTo-Json -Depth 32 | Set-Content -LiteralPath $invalid
$recover = @{FIXTURE_EXTRA_PATH=$batchDirectory; FIXTURE_RECOVER='1'}
$result = Run-Host $pure @('calc','average','--x','2','--y','4') 0 $recover
Assert-Equal $result.stdout.TrimEnd() '3'
Assert-Contains $result.stderr @('Invalid plugin manifest',[IO.Path]::GetFullPath($invalid))
$result = Run-Host $pure @('--help') 0 $recover
Assert-Equal $result.stdout $single
Assert-Contains $result.stderr @('Invalid plugin manifest')
foreach ($dir in $flavors) {
    $priorHelp = Get-HelpText $dir @('--help')
    $result = Run-Host $dir @('--help') 0 $recover
    Assert-Equal $result.stdout $priorHelp
    Assert-Contains $result.stderr @('Unsupported schemaVersion=1, abiVersion=1')
    $result = Run-Host $dir @('reports','count','--output','markdown') 0 $recover
    Assert-Equal $result.stdout.TrimEnd() 'host job markdown count 1'
    Assert-Contains $result.stderr @('Unsupported schemaVersion=1, abiVersion=1')
}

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
$guide = Join-Path $run 'math-src/MathExtras/.agents/skills/supercli-plugin-sdk/SKILL.md'
$guideProject = [IO.Directory]::CreateDirectory("$run/guide-src/MathExtras").FullName
foreach ($example in @(@{language='xml';file='MathExtras.csproj'},@{language='csharp';file='Commands.cs'})) {
    (Get-GuideCode $guide $example.language 0).Replace('SDK_VERSION',$version) |
        Set-Content -LiteralPath (Join-Path $guideProject $example.file) -Encoding utf8
}
$guideOutput = Join-Path $run 'guide-out'
Publish-Project "$guideProject/MathExtras.csproj" $guideOutput
$guideHost = Join-Path $run 'guide-host'
$null = [IO.Directory]::CreateDirectory($guideHost)
Get-ChildItem -LiteralPath $managedDir -File | Copy-Item -Destination $guideHost
Register-HostCopy $managedDir $guideHost Host
Install-Plugin $guideOutput $guideHost MathExtras
Assert-Contains (Get-HelpText $guideHost @('--help')) @('calc average')
Assert-Contains (Get-HelpText $guideHost @('calc','--help')) @('average')
Assert-Contains (Get-HelpText $guideHost @('calc','average','--help')) @('--x','--y','calc average --x 2 --y 4')
Test-Average $guideHost

$docPlugin = New-Consumer ExporterA 'doc-plugin-src'
# Only compile the guide example in this project.
$docPluginSource = Split-Path $docPlugin
Remove-Item -LiteralPath (Join-Path $docPluginSource 'Exchange.cs')
Get-GuideCode $guide csharp -1 | Set-Content (Join-Path (Split-Path $docPlugin) 'Services.cs') -Encoding utf8
Publish-Project $docPlugin "$run/doc-plugin"
Install-Plugin "$run/doc-plugin" $docWorkerOut ExporterA
$docRun = Invoke-Checked "$docWorkerOut/WorkerHost.exe" @("$docWorkerOut/plugins")
Assert-Equal $docRun.stdout.TrimEnd() (@('january: 1','html','text','1','february: 1','html','text','1') -join $nl)
Assert-Equal $docRun.stderr ''

foreach ($dir in $flavors) {
    $ctrl = Invoke-Checked py @('-X','utf8',(Join-Path $PSScriptRoot 'Send-TestCtrlC.py'),'ready',"$dir/Host.exe",'calc','wait')
    Assert-Equal ($ctrl.stdout.TrimEnd() -split '\r?\n' -join $nl) (@('ready','cancelled',"stderr=''",'exit=130') -join $nl)
    Assert-Equal $ctrl.stderr ''
    Write-Host "Ctrl+C $($ctrl.stdout.TrimEnd())"
    $localCtrl = Invoke-Checked py @('-X','utf8',(Join-Path $PSScriptRoot 'Send-TestCtrlC.py'),'ready',"$dir/Host.exe",'client','wait')
    Assert-Contains $localCtrl.stdout @("stderr=''",'exit=130')
    Test-Average $dir
}
$after = Get-HostHashes 'installed'
foreach ($file in $before.Keys) { Assert-Equal $after[$file] $before[$file] }
foreach ($file in $cloneHashes.Keys) {
    $hash = (Get-FileHash -LiteralPath $file).Hash
    Assert-Equal $hash $cloneHashes[$file]
    Save-Event @{stage='verified-host-copy'; path=$file; sha256=$hash}
}
foreach ($file in $packageHashes.Keys) { Assert-Equal (Get-FileHash -LiteralPath $file).Hash $packageHashes[$file] }
Save-Event @{stage='passed'; candidateHashes=$packageHashes}
Write-Host "PASS $Rid; hosted binaries unchanged. Evidence: $log"
