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

Each `RunAsync` call gets its own DI scope, with or without plugins. By default, the
command, filters, `[GlobalOptions]` object, `CommandExecuteContext` and `IOutput`
are scoped to that call. The generator registers enabled custom formatters as transient
concrete classes. Their constructor dependencies come from the invocation scope.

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
    private readonly IDbContext _db;
    public ServerCommand(IDbContext db) => _db = db;

    [Command("port")]
    public int Port() => 8080;

    // Manual output is optional. A non-generic ValueTask prevents a second result.
    [Command("manual-port")]
    public ValueTask ManualPort(IOutput output) => output.WriteAsync(8080);
}
```

### Auto-excluded parameter types

The generator **excludes** these parameter types from CLI option generation and resolves them via
DI instead (so they never become `--kebab` options):

- `CancellationToken` → the `Ctrl+C` token
- `CommandExecuteContext` → the current context
- `IOutput` → manual output for this invocation

Prefer returning the result directly. Implement `IOutputFormatter` or `IOutputFormatter<T>`
only when adding a custom [output formatter](output-formatting.md).

## Lifetime notes

- Commands and filters are **scoped** — a fresh instance is created for each command invocation
  within the dispatch scope. Constructor state won't leak across runs.
- Local commands and host services called back by a plugin share the invocation's values.
- Avoid injecting scoped services into singletons. Pass the values needed for each call
  as method arguments instead.
- Prefer constructor injection for services. A single method can request `IOutput` directly.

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
