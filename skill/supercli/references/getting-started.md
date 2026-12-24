# Getting Started

SuperCli is a .NET 10 source-generator-based CLI framework. All command routing and argument
parsing is generated **at compile time — zero runtime reflection**, which also makes it fully
Native AOT compatible.

## 1. Install

```bash
dotnet add package SuperCli
```

The NuGet package ships both the runtime library and the source generator — no extra setup.
Requires .NET 10+.

## 2. Define a command

Mark a class with `[Command]` to create a command group, and methods with `[Command]` to define
sub-commands. Returning a value lets the caller select the output format.

```csharp
using SuperCli.Attributes;

[Command("calc")]
internal sealed class CalcCommand
{
    [Command("add")]
    public int Add(int x, int y) => x + y;
}
```

Every method parameter becomes a CLI option in `--kebab-case`, so `int x` → `--x` and
`outputDir` → `--output-dir`. See [arguments.md](arguments.md).

## 3. Bootstrap and run

```csharp
using SuperCli;

var builder = CliApplication.CreateBuilder();
await using var app = builder.Build();
return await app.RunAsync(args);
```

`CliApplication.CreateBuilder()` is generated per-project — it registers every `[Command]` class,
filter, `[GlobalOptions]`, `IOutput` and enabled formatter implementations in DI. `RunAsync(args)` returns
`Task<int>` (the process exit code), so `return await app.RunAsync(args);` from top-level statements
sets the exit code.

For a single invocation with the default configuration, use
`return await CliApplication.RunOnceAsync(args);`. The generated entry point can
call a simple synchronous command directly and skips Ctrl+C subscription on that
path. Other commands use a temporary application that is disposed after the call.
Keep the builder when you need custom services, plugin loading or application reuse.

## 4. Execute

```bash
dotnet run -- calc add --x 1 --y 2
# Output: 3
```

## Async & exit codes

Command methods may return:

| Return type            | Meaning                                              |
| ---------------------- | ---------------------------------------------------- |
| `void`, `Task`, `ValueTask` | Complete without automatic output |
| `T`, `Task<T>`, `ValueTask<T>` | Write the value once, including `int` and `bool` |
| `IAsyncEnumerable<T>` | Write a single stream of results |

The default exit code is zero. For a command whose only purpose is to report success or failure,
set the context's exit code and return no value.

```csharp
[Command("equal")]
public async Task Equal(int x, int y, CommandExecuteContext context)
{
    await Task.Delay(50);
    context.ExitCode = x == y ? 0 : 1;
}
```

You can also short-circuit from anywhere with `throw new CommandExitException(exitCode)` — see
[arguments.md](arguments.md#exit-codes--errors).

## What to read next

- [commands.md](commands.md) — nested commands & command paths
- [arguments.md](arguments.md) — options, positional args, defaults
- [output-formatting.md](output-formatting.md) — JSON / Markdown output
- [aot.md](aot.md) — Native AOT publishing
