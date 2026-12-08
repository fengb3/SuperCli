# Dependency Injection

SuperCli is built on `Microsoft.Extensions.DependencyInjection`. `CliApplication.CreateBuilder()`
returns a `CliApplicationBuilder` whose `Services` is a real `IServiceCollection` — register
anything you need.

## The builder

```csharp
public class CliApplicationBuilder
{
    public IServiceCollection Services { get; } = new ServiceCollection();
}
```

`CreateBuilder()` registers these framework defaults. Calling `LoadPlugin` enables
per-command scopes for the context, global options, and formatter when the application is built.

| Registration | Ordinary CLI | Plugin-enabled CLI |
| --- | --- | --- |
| Each `[Command]` class and `[CommandFilter]` filter | Scoped | Scoped |
| The `[GlobalOptions]` class | Singleton | Scoped |
| `CommandExecuteContext` | Singleton | Scoped |
| `IOutputFormatter` → `OutputFormatterImpl` | Singleton | Scoped |

## Add your own services

```csharp
var builder = CliApplication.CreateBuilder();
builder.Services.AddSingleton<IHttpClient, MyHttpClient>();
builder.Services.AddScoped<IDbContext, SqlDbContext>();
var app = builder.Build();
```

## Inject into commands & filters

Use constructor injection for registered services. Command methods can also request
the framework parameters listed below.

```csharp
// Constructor injection (commands & filters)
[Command("server")]
internal partial class ServerCommand
{
    private readonly IOutputFormatter _fmt;
    private readonly IDbContext _db;
    public ServerCommand(IOutputFormatter fmt, IDbContext db) { /* ... */ }
}

// Method-parameter injection (commands)
[Command("port")]
public void Port(IOutputFormatter formatter) { /* ... */ }
```

### Auto-excluded parameter types

The generator **excludes** these parameter types from CLI option generation and resolves them via
DI instead (so they never become `--kebab` options):

- `CancellationToken` → the `Ctrl+C` token
- `CommandExecuteContext` → the current context
- `IOutputFormatter` → the formatter for this invocation

This is how `public void Port(IOutputFormatter formatter)` works without `formatter` becoming a
`--formatter` option.

## Lifetime notes

- Commands and filters are **scoped** — a fresh instance is created for each command invocation
  within the dispatch scope. Constructor state won't leak across runs.
- Resolve the plugin-enabled context and global options inside the command scope.
  Local commands and host services called back by a plugin see that invocation's values.
- Prefer constructor injection for dependencies used by many methods; use method-parameter injection
  for one-off dependencies like `IOutputFormatter`.

## Typed services in a commandless worker

Reference the same public interface and DTO assembly from the host and each plugin.
The host references `SuperCli`. Each independently published plugin references
the matching `SuperCli.PluginSdk`. Register these contracts before building
the application. This worker uses the fixture's `IJob` counter and `IReport.Write(string)`
interface. Pass the plugin directory as the worker's first argument.

```csharp
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Reports;
using SuperCli;

var queue = Channel.CreateUnbounded<string>();
queue.Writer.TryWrite("january");
queue.Writer.TryWrite("february");
queue.Writer.Complete();
await ProcessAsync(queue.Reader, args[0]);

static async Task ProcessAsync(ChannelReader<string> jobs, string plugins)
{
    var builder = CliApplication.CreateBuilder().LoadPlugin(plugins);
    builder.Services.AddScoped<Job>();
    builder.Services.ExportScoped<IJob>(sp => sp.GetRequiredService<Job>());
    builder.Services.ImportService<IReport>();
    builder.Services.ImportService<ITarget>();
    await using var app = builder.Build();
    await foreach (var work in jobs.ReadAllAsync())
    {
        await using var scope = app.CreateAsyncScope();
        var services = scope.ServiceProvider;
        foreach (var report in services.GetServices<IReport>())
            Console.WriteLine(report.Write(work));
        foreach (var target in services.GetKeyedServices<ITarget>("format"))
            Console.WriteLine(target.Name);
        Console.WriteLine(services.GetRequiredService<Job>().Count);
    }
}

internal sealed class Job : IJob
{
    public string Id { get; } = Guid.NewGuid().ToString();
    public int Count { get; private set; }
    public int Increment() => ++Count;
}
```

A plugin that imports `IJob` and exports `IReport` can increment the host's
same scoped counter during each call. Each job's scope owns its scoped
services on both sides. Await ongoing work before disposing that scope.
Dispose the application to drain admitted calls and release its singletons.

When an imported contract inherits `IDisposable` or `IAsyncDisposable`, disposing
its proxy invalidates that proxy locally. The provider's container disposes the
exported object at the end of its registered lifetime. Disposing an unused proxy
keeps the plugin unloaded.

The DI collection contains one proxy per matching export. Enumerating proxies
keeps the library unloaded until the first service call. For a given key,
providers and their export names are ordered ordinally. Single-service
resolution selects the last registration, and collection resolution returns all.
Keys are case-sensitive. Use different export names to expose multiple targets
under one key from a single plugin.

To forward plugin logs, register an `ILoggerFactory` in the host, call
`builder.Services.ExportPluginLogging()` and call `services.ImportHostLogging()`
in the plugin. Inject `ILogger<T>` normally. The host applies its category and
level filters and receives the template, typed fields, scopes and exception data.
