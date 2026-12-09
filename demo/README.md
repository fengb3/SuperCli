# SuperCli demos

[SuperCli.Demo](SuperCli.Demo) is the host. At startup it discovers published
plugins in the `plugins` directory next to the app. [SuperCli.Demo.Plugin](SuperCli.Demo.Plugin)
adds `calc square` to the host's `calc` group and introduces `text upper` and
`text contains`. It also exports the greeting service used by the host's
[`service greet` command](#call-a-plugin-service-and-receive-a-host-callback).

Run the following from the repository root in PowerShell 7 with an SDK that
targets .NET 10 and the Native AOT toolchain for your platform.
[Native AOT prerequisites](https://learn.microsoft.com/dotnet/core/deploying/native-aot/#prerequisites)

Build the host first and use its help to see the built-in `calc` commands.

```powershell
$hostProject = './demo/SuperCli.Demo/SuperCli.Demo.csproj'
$pluginProject = './demo/SuperCli.Demo.Plugin/SuperCli.Demo.Plugin.csproj'
$rid = [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier

dotnet build $hostProject
dotnet run --no-build --project $hostProject -- calc --help
```

Pack the framework and plugin SDK from this checkout into a local NuGet feed.
The standalone plugin project consumes those packages independently of the
host build.

```powershell
$version = '0.0.0-demo.' + [guid]::NewGuid().ToString('N')
$feed = Join-Path $PWD 'artifacts/demo-feed'
$pluginDir = './demo/SuperCli.Demo/bin/Debug/net10.0/plugins/SuperCli.Demo.Plugin'

dotnet pack ./src/SuperCli/SuperCli.csproj -c Release -o $feed "-p:PackageVersion=$version"
dotnet pack ./src/SuperCli.PluginSdk/SuperCli.PluginSdk.csproj -c Release -o $feed "-p:PackageVersion=$version"
dotnet publish $pluginProject -c Release -r $rid -o $pluginDir `
    "-p:SuperCliVersion=$version" "-p:RestoreAdditionalProjectSources=$feed"
```

Run the same host again. Its help now includes the plugin commands.

```powershell
dotnet run --no-build --project $hostProject -- --help
dotnet run --no-build --project $hostProject -- calc --help
dotnet run --no-build --project $hostProject -- calc add --x 1 --y 2
# 1 + 2 = 3
dotnet run --no-build --project $hostProject -- calc square --value 12
# 144
dotnet run --no-build --project $hostProject -- text upper 'SuperCli demo'
# SUPERCLI DEMO
dotnet run --no-build --project $hostProject -- text contains 'SuperCli demo' --term supercli --ignore-case
$LASTEXITCODE
# 0
dotnet run --no-build --project $hostProject -- text contains 'SuperCli demo' --term supercli
$LASTEXITCODE
# 1
```

### Call a plugin service and receive a host callback

After building the host and publishing the plugin as shown above, run this
host command from the repository root in the same PowerShell session.

```powershell
dotnet run --no-build --project $hostProject -- service greet Ada
# Hello, Ada! Greetings from SuperCli.Demo.
```

Both projects reference the same [two public interfaces](SuperCli.Demo.Contracts/Greeting.cs).
The [host](SuperCli.Demo/Program.cs) imports `IPluginGreeting` and exports `IHostInfo`.
The [host command](SuperCli.Demo/ServiceCommands.cs) calls `greeting.Greet("Ada")`.
The [plugin](SuperCli.Demo.Plugin/GreetingService.cs) builds the greeting and reads
`host.Name` through its imported `IHostInfo`. That property runs in the host and
returns `SuperCli.Demo`. The plugin returns the complete greeting for the host to print.

### Run with a Native AOT host

For a Native AOT host on Windows, publish the host for the same RID, then copy
the same plugin directory alongside it.

```powershell
$aotHost = './artifacts/demo-host-aot'
dotnet publish $hostProject -c Release -r $rid -o $aotHost
$plugins = New-Item -ItemType Directory -Force "$aotHost/plugins"
Copy-Item -LiteralPath $pluginDir -Destination $plugins.FullName -Recurse -Force
& "$aotHost/SuperCli.Demo.exe" calc square --value 12
# 144
& "$aotHost/SuperCli.Demo.exe" service greet Ada
# Hello, Ada! Greetings from SuperCli.Demo.
```
