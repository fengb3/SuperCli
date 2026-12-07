# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Build & Run

```bash
dotnet build SuperCli.slnx
dotnet run --project demo/SuperCli.Demo/SuperCli.Demo.csproj -- calc add --x 1 --y 2
dotnet test SuperCli.slnx
```

Integration tests live in `tests/SuperCli.IntegrationTests/` (xUnit). They shell out to the built Demo exe via `CliRunner`, so build the solution first — test runs throw `FileNotFoundException` if the Demo output is missing. The Demo project additionally serves as manual verification.

The source generator project (`SuperCli.SourceGenerator`) targets netstandard2.0 for Roslyn compatibility. If the DLL gets locked by CSharpLanguageServer during build, kill the process and retry.

## Architecture

This is a .NET 10 source-generator-based CLI framework. All command routing and argument parsing is generated at compile time — zero runtime reflection.

### Source Generator Pipeline

`CommandGenerator.cs` (implements `IIncrementalGenerator`) scans for `[Command]` and `[CommandFilter]` attributes, builds `CommandClassModel` objects, then feeds them to four emitters:

1. **CommandExtensionEmitter** → `CommandExtensions.g.cs` — extension methods that extract parsed args and invoke the original command method
2. **CommandArgsEmitter** → `CommandArgs.g.cs` — per-command `Args__{Id}` classes + `ParseArgsFilter__{Id}` (implements `ICommandFilter`) for CLI argument parsing
3. **CommandFilterEmitter** → `CommandFiltersPipelines.g.cs` — `LoadFiltersAndCall_{Id}` static methods that build the middleware filter chain (class filters outermost, method filters middle, ParseArgsFilter innermost)
4. **CommandDispatchEmitter** → `CommandDispatch.g.cs` — builds a prefix tree from command paths and generates nested switch/case routing (`CommandDispatcher.Dispatch`)

### Model Layer

`CommandModel.cs` defines:
- `CommandClassModel` — a `[Command]`-decorated class, with `FullClassCommandPath` (e.g. `"calc advanced"`), `ClassFilters`, and child `Methods`
- `CommandMethodModel` — a `[Command]`-decorated method, with `Id` (format: `{Namespace}_{ContainingType}_{Method}_{OverloadIndex}`), `Parameters`, `Filters`
- `ParameterModel` — parameter metadata including `KebabName`, `SpecialType`, `IsFlag`, `IsExcluded` (CancellationToken/CommandExecuteContext)

### Runtime Library (`SuperCli/`)

- `CliApplication` — entry point, calls `CommandDispatcher.Dispatch` from DI
- `CommandExecuteContext` — carries `CommandName`, `Arguments`, `CommandDepth`, `CancellationToken`, `ParsedArgs`
- `ICommandFilter` — middleware interface: `HandleAsync(context, next)`

### Built-in Flags

- `--help` / `-h` / `-?` — available at every level (root, branch, leaf), shows contextual help
- `--version` — root level only, outputs version from `$(Version)` MSBuild property (falls back to assembly version at runtime)

### Filter Pipeline Order

Class-level filters → Method-level filters → ParseArgsFilter → Actual method invocation

### Nested Commands

Nested classes with `[Command]` create multi-level paths. The `FullClassCommandPath` walks up the containing type chain. Example: `[Command("calc")]` → `[Command("advanced")]` → `[Command("pow")]` produces the route `calc advanced pow`.

## Code Generation

Emitters use `Fengb3.EasyCodeBuilder` for structured code generation, except `CommandDispatchEmitter` which uses raw `StringBuilder` (recursive tree structure doesn't fit the builder pattern well).

Method IDs are sanitized by replacing `.` with `_` (e.g. `SuperCli.Demo_CalcCommand_Add_0` → `SuperCli_Demo_CalcCommand_Add_0`).

## Related: EasyDependencyInjection

The solution also contains a separate DI source generator (`src/EasyDependencyInjection*`) with `[ServiceRegister]` and `[FromServices]` attributes. It follows the same pattern: runtime attributes library (netstandard2.0) + incremental source generator.
