# SuperCli

[![NuGet](https://img.shields.io/nuget/v/SuperCli.svg)](https://www.nuget.org/packages/SuperCli/) [![NuGet Downloads](https://img.shields.io/nuget/dt/SuperCli.svg)](https://www.nuget.org/packages/SuperCli/) [![License](https://img.shields.io/github/license/fengb3/SuperCli.svg)](https://github.com/fengb3/SuperCli/blob/master/LICENSE)

A .NET 10 source-generator-based CLI framework. All command routing and argument parsing is generated at compile time — **zero runtime reflection**.

## Install

```bash
dotnet add package SuperCli
```

That's it. The NuGet package includes both the runtime library and the source generator — no extra configuration needed.

> Requires .NET 10+.

## Quick Start

### 1. Install the package

```bash
dotnet add package SuperCli
```

### 2. Define commands

Mark a class with `[Command]` to create a command group, and mark methods with `[Command]` to define sub-commands:

```csharp
using SuperCli.Attributes;

[Command("calc")]
internal partial class CalcCommand
{
    [Command("add")]
    public void Add(int x, int y)
    {
        Console.WriteLine($"{x} + {y} = {x + y}");
    }

    [Command("mul")]
    public void Multiply(int x, int y)
    {
        Console.WriteLine($"{x} * {y} = {x * y}");
    }
}
```

### 3. Bootstrap and run

Use the builder to register dependencies, load plugins, enable cooperative Ctrl+C
handling for every command or reuse an application.

```csharp
using SuperCli;

var builder = CliApplication.CreateBuilder();
await using var app = builder.Build();
return await app.RunAsync(args);
```

Starting with [0.3.0](https://github.com/fengb3/SuperCli/releases/tag/v0.3.0),
you can use the generated one-shot entry point for a single invocation with
the default configuration.

```csharp
using SuperCli;

return await CliApplication.RunOnceAsync(args);
```

For simple synchronous `void` commands, generated C# binds the arguments and calls
the method directly. That path skips container creation and the Ctrl+C handler.
It requires a stateless command class with an implicit constructor and no filters,
framework parameters or disposal requirements. Global options and declared
plugin services disable direct calls for the application.

Help, `--output`, `--`, invalid inputs and commands that need the host go through
the normal dispatch pipeline. The framework never retries a command after it starts.

### 4. Execute

```bash
dotnet run -- calc add --x 1 --y 2
# Output: 1 + 2 = 3

dotnet run -- calc mul --x 3 --y 4
# Output: 3 * 4 = 12
```

## Defining Commands

### Method Parameters

By default, method parameters become CLI options in `--kebab-case`. For example, a parameter named `outputDir` becomes `--output-dir` on the command line. SuperCli supplies `CommandExecuteContext`, `CancellationToken` and `IOutput` parameters for the current invocation.

```csharp
[Command("greet")]
public void Greet(string name, int count = 1)
{
    for (int i = 0; i < count; i++)
        Console.WriteLine($"Hello, {name}!");
}
```

```bash
app greet --name Alice --count 3
```

`CancellationToken` parameters are automatically excluded from CLI options — the framework injects a token tied to `Ctrl+C`.

### Numeric input

SuperCli uses invariant number formats for named options, positional arguments and
global options. Use a dot for decimals and omit digit grouping, as in
`--ratio 0.75 --limit 5000000`. Floating-point options also accept exponents
such as `1.25e2`. The application's current culture and output formatting stay unchanged.

**Upgrading from 0.3.1 or earlier** — Earlier generated parsers used the current culture.
Check scripts for decimal commas, grouping and custom signs before rebuilding
your CLI and any plugins that define commands. Inputs such as `0,75` and `1,000`
now produce a parse error (exit code 1). For floating-point and decimal options,
`1.000` now means one even on systems where it previously meant one thousand.
For localized input, accept a `string` and parse it in your command with the intended culture.

### Nested Commands

Nested classes with `[Command]` create multi-level paths:

```csharp
[Command("calc")]
internal partial class CalcCommand
{
    [Command("advanced")]
    internal partial class AdvancedCalcCommand
    {
        [Command("pow")]
        public void Power(int x, int y)
        {
            Console.WriteLine($"{x} ^ {y} = {Math.Pow(x, y)}");
        }
    }
}
```

```bash
app calc advanced pow --x 2 --y 10
# Output: 2 ^ 10 = 1024
```

### XML Documentation → Help Text

XML doc comments on command classes and methods are automatically used as help text:

```csharp
/// <summary>
/// Adds two integers together and prints the result.
/// </summary>
/// <param name="x">The first operand.</param>
/// <param name="y">The second operand.</param>
[Command("add")]
public void Add(int x, int y) { ... }
```

## Command results and output formats

> **Breaking change in [0.3.1](https://github.com/fengb3/SuperCli/releases/tag/v0.3.1).** An integer returned from a
> command is written to stdout as data. Set `CommandExecuteContext.ExitCode` or
> throw `CommandExitException` to report failure. The application entry points
> still return the process exit code.

Return a value from a command to write it once. SuperCli unwraps `Task<T>` and
`ValueTask<T>`. Commands returning `void`, `Task` or `ValueTask` write nothing automatically.

```csharp
using SuperCli;
using SuperCli.Attributes;

[assembly: DefaultOutputFormat("text")]
[assembly: EnabledOutputFormats("text", "json", "markdown", "jsonl")]

public sealed record Server(string Name, int Port);

[Command("server")]
public class Servers
{
    [Command("get")]
    public Server Get() => new("web-01", 443);

    [Command("check")]
    public void Check(int port, CommandExecuteContext context)
        => context.ExitCode = port is > 0 and <= 65535 ? 0 : 1;
}
```

`app server get --output json` writes a JSON object. Without configuration the
default is JSON and Markdown is also enabled. The optional assembly attributes
apply to every command. The generator discovers application formatters by
`[OutputFormat]` and their implemented contracts.

- Derive from `OutputFormatterBase` or implement `IOutputFormatter` to support all
  models. A general format such as `[OutputFormat("report", "r")]` also registers its alias.
- Implement `IOutputFormatter<Server>` to customize one declared result type.
  A list of servers still uses the general formatter. Dependencies are resolved
  in the current command scope.
- For a base class or interface, list subtypes with `[JsonDerivedType]`. Use
  `[JsonPolymorphic]` to choose the JSON discriminator property. Without a list,
  only properties of the declared type are written.
- Return `IAsyncEnumerable<T>` to stream results. JSON writes an array. JSONL
  flushes one complete line per item. An exact `IOutputFormatter<IAsyncEnumerable<T>>`
  takes ownership of the entire stream, including enumeration and flushing.

When upgrading, remove `[Output]` from DTOs and replace
`Console.WriteLine(formatter.Serialize(value))` with `return value`. For manual
output, inject `IOutput` and use `await output.WriteAsync(value)` in a command
without an automatic result. Calls must use a statically known type.
Command plugins must support every format enabled by the host. Rebuild plugins
and regenerate their manifests when adding formats.
Markdown snapshots may change. The extra blank line from a surrounding
`WriteLine` disappears, nested collections can include a field heading, and empty
collections display `_No items._`.

Try the [streaming example](demo/SuperCli.OutputDemo) with the same command in three formats.

```bash
dotnet run --project demo/SuperCli.OutputDemo -- mib run hello
dotnet run --project demo/SuperCli.OutputDemo -- mib run hello --output json
dotnet run --project demo/SuperCli.OutputDemo -- mib run hello --output jsonl
```

## Global Options

Define a class with `[GlobalOptions]` and mark properties with `[Option]`:

```csharp
[GlobalOptions]
public class MyGlobalOptions
{
    [Option("--verbose", ShortName = "-v")]
    public bool Verbose { get; set; }

    [Option("--profile", ShortName = "-p")]
    public string Profile { get; set; } = "local";
}
```

Global options are parsed before command dispatch, are available via DI in command constructors, and appear in help at every level:

```bash
app --verbose calc add --x 1 --y 2
app -v -p dev calc add --x 1 --y 2
```

After the command path, `--` ends option, argument and help parsing. For example,
`app calc add --x 1 --y 2 -- --help` runs the addition. Filters and commands can
read the separator and the remaining tokens in `CommandExecuteContext.Arguments`.

Each `RunAsync` call has its own DI scope. By default, the command and filters
share that call's context, global options and `IOutput` service. If you previously
injected any of these into a singleton, pass the per-call values to it instead.

Inject the global options through the command constructor.

```csharp
[Command("calc")]
internal partial class CalcCommand
{
    private readonly MyGlobalOptions _opts;

    public CalcCommand(MyGlobalOptions opts)
    {
        _opts = opts;
    }
}
```

## Filter Pipeline

Filters implement `ICommandFilter` and act as middleware around command execution:

```csharp
public class LoggingFilter : ICommandFilter
{
    public async Task HandleAsync(
        CommandExecuteContext context,
        Func<CommandExecuteContext, Task> next)
    {
        Console.WriteLine($"Before: {context.CommandName}");
        await next(context);
        Console.WriteLine($"After: {context.CommandName}");
    }
}
```

Attach filters with `[CommandFilter]`:

```csharp
// Class-level — runs for all methods in this class
[Command("my")]
[CommandFilter<LoggingFilter>]
internal partial class MyCommand
{
    // Method-level — runs for this specific method
    [Command("action")]
    [CommandFilter<ValidationFilter, HappyFilter>]
    public void Action(string name) { ... }
}
```

### Execution Order

```
Class-level filters → Method-level filters → Argument binding → Command method
```

When there are no user filters, the generated host binds arguments and calls
the command without building a chain of delegates. Both paths populate
`ParsedArgs` before invoking the command.

### CommandExecuteContext

The context object carries:

| Property | Description |
|---|---|
| `CommandName` | The routed command path |
| `Arguments` | Per-call copy after framework options are stripped. Filters can edit this array without changing the caller's input. |
| `CommandDepth` | How deep in the command tree |
| `CancellationToken` | Cancelled on `Ctrl+C` |
| `ParsedArgs` | The parsed argument object |
| `OutputFormat` | Canonical name of the selected format |
| `ExitCode` | Process exit code, initially zero |
| `Items` | Dictionary for cross-filter data |

## Built-in Flags

| Flag | Scope | Description |
|---|---|---|
| `--help` / `-h` / `-?` | Every level | Show contextual help |
| `--version` | Root only | Output version from `$(Version)` MSBuild property |
| `--output <format>` | Every level | Choose an enabled format for this invocation |

```bash
app --help              # Show all top-level commands
app calc --help         # Show commands under "calc"
app calc add --help     # Show help for "calc add"
app --version           # Print version
```

## Architecture

### Runtime commands and typed plugin services

A host opts in by registering a trusted directory before building the CLI.

```csharp
var plugins = Path.Combine(AppContext.BaseDirectory, "plugins");
Directory.CreateDirectory(plugins);
await using var app = CliApplication.CreateBuilder().LoadPlugin(plugins).Build();
return await app.RunAsync(args);
```

Publish the host first. An independently built plugin can add commands on the
next host start. The scanner reads `*.supercli.json` from the registered
directory and its immediate child directories. To register one plugin, pass
its manifest path or matching native library path to `LoadPlugin`.

Use a .NET 10 library for the plugin. Reference `SuperCli.PluginSdk`, set
`<PublishAot>true</PublishAot>` in the project before restore, and define
commands with the same `[Command]` attributes used by the host. The SDK
generates the manifest and native export. Publish on a machine with the
Native AOT compiler prerequisites for the host process RID. For example, use
Visual Studio's Desktop development with C++ workload and Windows SDK on x64 Windows.

```powershell
dotnet publish ./Host/Host.csproj -c Release -r win-x64 -p:PublishAot=true -o ./published-host
./published-host/Host.exe --help
dotnet publish ./MathExtras/MathExtras.csproj -c Release -r win-x64 -o ./out/MathExtras
$destination = New-Item -ItemType Directory -Force ./published-host/plugins/MathExtras
Copy-Item ./out/MathExtras/* -Destination $destination -Recurse -Force
./published-host/Host.exe calc --help
./published-host/Host.exe calc average --x 2 --y 4
# 3
```

Deploy the manifest, the native library named by its `library` field and its
native dependencies together. Framework-dependent .NET and Native AOT hosts
of the same RID use the same plugin files. Help reads the manifests. Running a
plugin command loads its native code into the host process with the host's
permissions, so restrict write access to the registered paths. The framework
combines shared groups in help and reports both sources when command paths
collide. Restart the host after installing or updating plugins.

The [plugin author guide](skill/supercli-plugin-sdk/SKILL.md) includes a complete
project. The [plugin demo](demo/README.md) shows how to build a plugin from this
checkout and load it into SuperCli.Demo.

The [win-x64 acceptance script](tests/PluginFixtures/Verify-PublishedPlugins.ps1)
publishes managed and native versions of the CLI and a commandless worker before it
publishes any plugins. Both workers process two queued jobs using a service-only
exporter and a second exporter that also contributes a command. The script prints
the path to its package hashes, host hashes and process logs.
Run it with PowerShell 7 and the Windows Python launcher (`py`) for the isolated
Ctrl+C console test.

#### Upgrading existing hosts and plugins to service ABI v2

1. Upgrade the host to `SuperCli` 0.2.2 and each plugin to `SuperCli.PluginSdk`
   0.2.2. This is the first release with plugin ABI v2. The acceptance
   script builds these packages locally with a unique prerelease version.
2. Reference the same public contract library on each side. Import contracts
   with `ImportService<T>()` and export existing DI registrations using
   `ExportSingleton<T>()`, `ExportScoped<T>()` or `ExportTransient<T>()`.
   Plugins can import host services, including a scoped object used by a command.
3. Publish the host and each plugin independently for the same process RID.
   Republish **all** plugins, including existing command-only plugins. A v2
   host expects `schemaVersion: 2`, `abiVersion: 2` and `supercli_connect_v2`.
4. Stop the host, replace each native library and its matching manifest from the
   same publish output together with any native dependencies, then restart.
   Subsequent compatible plugin installations use the existing host binaries.

Run the [bidirectional service demo](demo/README.md#call-a-plugin-service-and-receive-a-host-callback)
to call a plugin from a host command and see the plugin read a value from the host.
The [DI guide](skill/supercli/references/di.md) shows a commandless queue loop,
keyed imports, disposal and plugin logging. The [worker](tests/PluginFixtures/WorkerHost/Program.cs)
and [service-only plugin](tests/PluginFixtures/ExporterA/Services.cs) run against
the same [contract](tests/PluginFixtures/ServiceContracts/Contracts.cs).

### Source generator

```
Source Generator Pipeline
━━━━━━━━━━━━━━━━━━━━━━━━
CommandGenerator (IIncrementalGenerator)
    │
    ├── CommandExtensionEmitter  → CommandExtensions.g.cs
    │   (extract parsed args, invoke command methods)
    │
    ├── CommandArgsEmitter       → CommandArgs.g.cs
    │   (per-command Args classes + ParseArgsFilter)
    │
    ├── CommandFilterEmitter     → CommandFiltersPipelines.g.cs
    │   (middleware chain builder)
    │
    ├── OutputFormatterEmitter   → OutputFormatter.g.cs
    │   (format selection and strongly typed output)
    │
    └── CommandDispatchEmitter   → CommandDispatch.g.cs
        (prefix tree → nested switch/case routing)
```

## Build from Source

```bash
dotnet build SuperCli.slnx
dotnet run --project demo/SuperCli.Demo/SuperCli.Demo.csproj -- calc add --x 1 --y 2
```

The source generator project (`SuperCli.SourceGenerator`) targets `netstandard2.0` for Roslyn compatibility. If the DLL gets locked by `CSharpLanguageServer` during build, kill the process and retry.

### Benchmarks

Run `python benchmarks/ColdStart/run.py` on Windows x64 to compare real CLI
processes across .NET, Rust, Go, Node.js and Python. Each process handles one
command and exits. The [benchmark guide](benchmarks/ColdStart/README.md)
lists prerequisites, subset commands and the four metrics.

### NuGet releases

Update the [shared version](src/SuperCli.Version.props) to release `SuperCli`
and `SuperCli.PluginSdk` together. The [release workflow](.github/workflows/nuget-publish.yml)
builds and tests the solution on Windows, publishes both packages on a version
change on `master`, and attaches them to one GitHub release. NuGet Trusted
Publishing for `nuget-publish.yml` must cover both package IDs and allow new
package creation for the first SDK release.

## AI Agent Skill (Claude Code + others)

SuperCli ships a skill that teaches AI coding agents (Claude Code, and any agent that reads
`.agents/skills/`) how to use the framework while you build your CLI. **No installer or script is
needed — just add the package:**

```bash
dotnet add package SuperCli
```

On your next `dotnet build`, the skill is dropped into **`.agents/skills/supercli/`** at the
solution root (or the project directory for single-project builds) and **linked** into
**`.claude/skills/supercli`** so Claude Code picks it up automatically; other agents read
`.agents/` directly. No network call, no manual step. Linking is cross-OS safe: a directory
junction on Windows (no admin/Dev Mode needed), a symlink elsewhere, copy as a last resort.

The skill re-syncs on every build, so **upgrading the package also updates the skill** — no
re-install required.

**Options** (set as MSBuild properties in any referencing project):

| Property | Default | Effect |
| --- | --- | --- |
| `SuperCliInstallSkill` | `true` | Set to `false` to opt out of auto-install/refresh. |
| `SuperCliSkillRoot` | solution dir | Override the install location with an absolute path. |

> The repo also bundles standalone `skill/install-skill.sh` / `install-skill.ps1` scripts if you
> ever need to install the skill into a project that doesn't reference the package.

## License

[MIT](LICENSE)
