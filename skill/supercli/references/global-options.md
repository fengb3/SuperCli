# Global Options

Global options are flags/values available to **every** command, parsed before dispatch. Define them
on a single class marked with `[GlobalOptions]`.

## Define a global options class

```csharp
using SuperCli.Attributes;

[GlobalOptions]
public class MyGlobalOptions
{
    [Option("--verbose", ShortName = "-v")]
    public bool Verbose { get; set; }

    [Option("--profile", ShortName = "-p")]
    public string Profile { get; set; } = "default";
}
```

```bash
app --verbose calc add --x 1 --y 2
app -v -p dev tool greet Alice
```

> Define one `[GlobalOptions]` class per project. By default, each `RunAsync` call gets
> a fresh instance.

## Attributes

```csharp
[AttributeUsage(AttributeTargets.Class)]
public sealed class GlobalOptionsAttribute : Attribute;

[AttributeUsage(AttributeTargets.Property)]
public sealed class OptionAttribute(string name) : Attribute
{
    public string Name { get; }       // long form, e.g. "--verbose"
    public string? ShortName { get; set; } // optional, e.g. "-v"
}
```

- `Name` is the long form (`--kebab`). Always include the `--` prefix.
- `ShortName` is optional (e.g. `-v`). Omit it for long-form-only options.
- A `bool` property is a **flag** (presence sets it to `true`).
- Numeric values follow the [same invariant format as command arguments](arguments.md#numeric-input).

## Default values & environment variables

The property initializer runs, then recognized tokens override it. This makes environment-variable
defaults natural:

```csharp
[Option("--verbose", ShortName = "-v")]
public bool Verbose { get; set; } =
    Environment.GetEnvironmentVariable("VERBOSE") == "true";
```

## Inject global options into commands

Use constructor injection to access the current run's options.

```csharp
[Command("calc")]
internal partial class CalcCommand
{
    private readonly MyGlobalOptions _opts;
    public CalcCommand(MyGlobalOptions opts) => _opts = opts;

    [Command("add")]
    public void Add(int x, int y)
    {
        if (_opts.Verbose)
            Console.WriteLine($"[verbose] add x={x}, y={y}");
    }
}
```

## Parse order

Inside `RunAsync`, the framework applies options in this order before dispatch:

1. `--output` is stripped (framework-intrinsic — see [output-formatting.md](output-formatting.md))
2. Global options are stripped and applied to the current run's options object
3. The remainder is dispatched to the command

You can mix `--verbose` and `--output json` with the command path and its options up to the
[`--` separator](arguments.md#argument-separator).

## Built-in global option: `--output`

SuperCli handles `--output <format>` even without a `[GlobalOptions]` class. Unconfigured apps
support JSON and Markdown and default to JSON. Use assembly-level `[DefaultOutputFormat]` and
`[EnabledOutputFormats]` to configure the application. See [output-formatting.md](output-formatting.md).
