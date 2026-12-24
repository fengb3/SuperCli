# Under the Hood

A quick look at how SuperCli works internally — useful when you want to understand the
reflection-free guarantee, or find the generated code while debugging.

## Everything is generated at compile time

When you build, the SuperCli source generator scans your code for `[Command]`, `[CommandFilter]`,
`[GlobalOptions]`, output declarations and formatter implementations. It emits ordinary C#.

- **Routing** — a prefix tree compiled into nested `switch/case`. No attribute scan at startup.
- **Argument parsing** — a strongly-typed args class and parser per command.
- **Filters** — the middleware chain is wired up per command.
- **Serialization** — the declared result type selects a generated method. A format switch
  chooses an exact specialization or a typed writer for that model and formatter.

Because every type and route is known at compile time, the runtime does **zero reflection** — which
is also why Native AOT works out of the box (see [aot.md](aot.md)).

## Generated files

Everything the generator emits is plain `.g.cs` you can read. After a build you'll find them under
`obj/<Config>/<tfm>/generated/SuperCli.SourceGenerator/SuperCli.SourceGenerator.CommandGenerator/`
in your project:

| File | What it contains |
| --- | --- |
| `CliApplication.g.cs` | `RunOnceAsync()` for one default invocation, `CreateBuilder()` for DI registration, and `RunAsync()` for the configured application |
| `CommandDispatch.g.cs` | The routing prefix tree → nested `switch` |
| `CommandExtensions.g.cs` | Per-command arg binding + method invocation |
| `CommandArgs.g.cs` | Per-command args records + the `ParseArgsFilter` |
| `CommandFiltersPipelines.g.cs` | The filter chain per command |
| `CommandHelp.g.cs` | `--help` / `--version` output |
| `GlobalOptions.g.cs` | Global-option parser (only if you have a `[GlobalOptions]` class) |
| `OutputFormatter.g.cs` | Scoped `IOutput`, formatter registration and strongly typed result writers |
| `OutputOptions.g.cs` | Host-side `--output` parser with enabled formats and aliases |
| `CommandCatalog.g.cs` | Host or plugin command metadata and supported formats |

Reading `CliApplication.g.cs` is the fastest way to see exactly how your app boots and how exit
codes are mapped. Reading `CommandArgs.g.cs` shows how a specific command's options are parsed.

## Build tip

If the generator DLL gets locked by `CSharpLanguageServer` during a build (the IDE holding it
open), kill that process and retry the build.

## Direct calls and the filter pipeline

`RunOnceAsync` can invoke eligible synchronous `void` methods on stateless command
classes with an implicit constructor. The direct path shares the generated
argument binder with the full host and passes local variables to the method.
Calls returning data or requiring filters, framework parameters, disposal, global options
or declared plugin services use the full host. Only the direct path skips Ctrl+C
subscription.

Each `RunAsync` call owns a fresh async DI scope. Local dispatch passes the
scoped `CommandExecuteContext` from option parsing to the selected command.
A transient override still resolves again at the leaf. Enabling plugins
keeps the invocation scope registered with the plugin session. Public
`CreateAsyncScope()` scopes always remain tracked by the application.

The full host runs these stages in order.

```
Class-level filters  →  Method-level filters  →  Argument binding  →  Command method  →  Write result
```

With user filters, `ParseArgsFilter` binds the arguments when the innermost
filter calls `next`. Without user filters the generated pipeline calls the
binder directly. Both paths set `ParsedArgs` before invoking the method.
The host strips output and global options from a private argument array
so edits by a filter stay local to the invocation. See [filters.md](filters.md).
