# Output formatting

## Return data from the command

SuperCli writes the result to stdout and diagnostics to stderr. The generated code uses the
declared result type to discover models, nested properties and collection elements.

```csharp
using SuperCli;
using SuperCli.Attributes;

[assembly: DefaultOutputFormat("text")]
[assembly: EnabledOutputFormats("text", "json", "markdown", "jsonl")]

public sealed record Server(string Name, int Port);

[Command("server")]
public sealed class ServerCommand
{
    [Command("get")]
    public Server Get() => new("api", 8080);

    [Command("count")]
    public int Count() => 1;
}
```

`server get` uses text. `server get --output json` writes one object. `server count` writes
`1` and exits successfully. `Task<T>` and `ValueTask<T>` are awaited before output. Commands
returning `void`, `Task` or `ValueTask` produce no automatic output.

**Upgrading from 0.3.0** — remove `[Output]` from models. Replace calls to
`IOutputFormatter.Serialize` and the surrounding `Console.WriteLine` with a return value.
Check every command returning an integer status. Change those methods to `void`, `Task` or
`ValueTask` and set `CommandExecuteContext.ExitCode`, or throw `CommandExitException` to
stop early. The application entry points still return the process exit code.

## Choose application-wide formats

- Without declarations, callers can select `json` (default) or `markdown`. To add `text`
  or `jsonl`, include it in the enabled list or select it as the default.
- `[EnabledOutputFormats]` restricts all commands to one list. Include the default, which
  is `json` unless changed. Every enabled format must handle every automatic result.
- The framework handles `--output <format>` before argument binding. The `--` argument
  separator ends option parsing. Each invocation starts from the configured default.
- Format names and aliases are case-sensitive. Help lists the available names, aliases and
  default at every level. `CommandExecuteContext.OutputFormat` contains the canonical name.
- Command plugins must support every canonical format enabled by the host. Limit the host
  to a shared subset if needed. A legacy v2 manifest supports JSON and Markdown.

## Customize a format

The generator discovers concrete formatter classes in the application project and registers
them with DI. Their constructor dependencies come from the command scope. Use a specialization
to change how one declared result type appears.

```csharp
[OutputFormat("text", "txt")]
public sealed class ServerText : IOutputFormatter<Server>
{
    public async ValueTask WriteAsync(Server value, TextWriter writer, CancellationToken cancellationToken)
    {
        var line = $"{value.Name}:{value.Port}";
        await writer.WriteLineAsync(line.AsMemory(), cancellationToken);
    }
}
```

With the configuration above, `server get --output txt` prints `api:8080`. The specialization
matches `Server` exactly. A `List<Server>` result uses its own specialization or the general
formatter. An application specialization takes priority over a general formatter of the same
name. Duplicate registrations at the same priority for one type are build errors.

To handle many models, implement `IOutputFormatter` with public methods or inherit from
`OutputFormatterBase`. The generator supplies typed values to scalar methods and calls
`BeginObject`, `EndObject`, `BeginArray` and `EndArray` for structure. The base class
provides defaults for all operations except `WriteString`. For example, this format writes
each scalar on a separate line.

```csharp
[OutputFormat("lines")]
public sealed class Lines : OutputFormatterBase
{
    public override void WriteString(string? name, string value) => Writer.WriteLine(value);
}
```

Add `"lines"` to an explicit enabled list. With no list, discovered general formats are
enabled automatically. A specialization alone does not add a format to the list.

## Polymorphic models

With no subtype declarations, only the properties visible on the declared type are written.
Use explicit System.Text.Json attributes to include known subtypes.

```csharp
using System.Text.Json.Serialization;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(Started), "started")]
[JsonDerivedType(typeof(Finished), "finished")]
public abstract record JobEvent;
public sealed record Started(string Name) : JobEvent;
public sealed record Finished(int Count) : JobEvent;
```

JSON and JSONL use the configured discriminator field, defaulting to `$type`. A declaration
without a discriminator includes the subtype properties and omits that field. An unlisted
subtype under an explicitly polymorphic base is an output error. A specialization for the
declared base receives the whole value before subtype dispatch.

## Async streams

Return `IAsyncEnumerable<T>` to produce one result stream. The general path enumerates
once, forwards cancellation and awaits each write and flush before requesting the next
item. JSON writes an array. JSONL writes one compact line per item, so an empty stream
produces no lines. After a failure, previously written data remains on stdout and a JSON
array may be incomplete.

An exact `IOutputFormatter<IAsyncEnumerable<JobEvent>>` owns enumeration and flushing for
the entire stream. Pass the token to `WithCancellation` and await the supplied writer.
A formatter for `JobEvent` alone does not take over a stream.

## Optional manual output

Request the scoped `IOutput` service in a constructor or method parameter. Call it with a
statically known type and await completion. Pair manual output with a no-result command
to avoid writing twice.

```csharp
[Command("manual")]
public ValueTask Manual(IOutput output) => output.WriteAsync(new Server("api", 8080));
```

See [DI](di.md) for lifetimes and [Native AOT](aot.md) for publishing checks.
