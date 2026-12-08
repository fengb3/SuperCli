using System.Diagnostics;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reports;
using SuperCli;
using SuperCli.Exceptions;

string scenario = args.Single();
Require(!System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault, "JSON reflection enabled");
var builder = CliApplication.CreateBuilder().LoadPlugin(Path.Combine(AppContext.BaseDirectory, "plugins"));
var services = builder.Services;
services.AddSingleton<Gate>();
services.AddSingleton<ILoggerFactory, Capture>();
services.ExportPluginLogging();
services.ExportSingleton<IHostGate>(p => p.GetRequiredService<Gate>());
services.AddScoped<Job>();
services.ExportScoped<IJob>(p => p.GetRequiredService<Job>());
services.ImportService<IReport>();
services.ImportService<ITarget>();
services.ImportService<IExchange>();

await using var app = builder.Build(new ServiceProviderOptions { ValidateScopes = true });
var first = app.CreateAsyncScope();
var provider = first.ServiceProvider;
var reports = provider.GetServices<IReport>().ToArray();
var targets = provider.GetKeyedServices<ITarget>("format").ToArray();
var exchange = provider.GetService<IExchange>();
Require(!Loaded("ExporterA") && !Loaded("ExporterB"), "proxy resolution loaded a module");
Console.WriteLine("resolved-unloaded");

if (scenario == "empty")
{
    Require(reports.Length == 0 && targets.Length == 0 && exchange == null, "unexpected exports");
    try { provider.GetRequiredService<IReport>(); throw new Exception("missing service resolved"); }
    catch (InvalidOperationException error) when (error.Message.Contains(nameof(IReport))) { }
}
else if (scenario == "mismatch")
{
    try { _ = exchange!.Echo(new Batch([new Item("before bind")])); throw new Exception("incompatible DTO accepted"); }
    catch (PluginConfigurationException e) when (e.Message.Contains("mismatched fingerprint", StringComparison.Ordinal))
    { Console.WriteLine(e.Message); }
    Require(!Loaded("ExporterA") && provider.GetRequiredService<Gate>().Creations == 0, "incompatible business code ran");
}
else if (scenario == "one")
{
    Require(reports.Length == 1 && reports[0].Write("one") == "A/one/1/1" && Loaded("ExporterA"), "first installation");
    Require(!Loaded("ExporterB"), "absent exporter B loaded");
}
else if (scenario == "scope-drain")
{
    var gate = provider.GetRequiredService<Gate>();
    var job = provider.GetRequiredService<Job>();
    var processing = reports[0].FinishAsync("last");
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    await gate.Entered.Task.WaitAsync(deadline.Token);
    var closingScope = first.DisposeAsync().AsTask();
    Require(!closingScope.IsCompleted && Job.Disposed.Count == 0, "active scope disposed");
    gate.Release.SetResult();
    Require(await processing.WaitAsync(deadline.Token) == "A/last/1/1", "nested callback lost its scope");
    await closingScope.WaitAsync(deadline.Token);
    Require(job.Count == 1 && Job.Disposed.SequenceEqual(["1"]), "scope cleanup after nested callback");
}
else if (scenario == "jobs")
{
    Require(reports.Length == 2 && targets.Length == 3 && exchange != null, "missing exports");
    Require(targets[0].Name == "A.first" && Loaded("ExporterA") && !Loaded("ExporterB"), "first call loaded the wrong modules");
    Require(targets.Select(x => x.Name).SequenceEqual(["A.first","A.second","B.last"]), "keyed order");
    Require(provider.GetRequiredKeyedService<ITarget>("format").Name == "B.last" &&
        provider.GetRequiredKeyedService<ITarget>("Format").Name == "A.upper" &&
        provider.GetKeyedService<ITarget>("FORMAT") == null, "ordinal keys");
    Require(Loaded("ExporterA") && Loaded("ExporterB"), "first calls did not load both plugins");
    var gate = provider.GetRequiredService<Gate>();
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var concurrent = Enumerable.Range(0, 8).Select(async i =>
    {
        await start.Task;
        string value = i.ToString();
        Require(exchange!.Echo(value) == value, "concurrent first call");
    }).ToArray();
    start.SetResult();
    await Task.WhenAll(concurrent).WaitAsync(deadline.Token);
    Require(gate.Creations == 1, "singleton export resolved more than once");
    exchange!.Count = 7;
    var message = new Batch([new Item("数据\0尾"), new Item(null), new Item("")]);
    Require(exchange.Echo((string?)null) == null && exchange.Echo("") == "" && exchange.Echo("数据\0尾") == "数据\0尾" &&
        exchange.Echo(message).Items.SequenceEqual(message.Items), "overload or DTO mismatch");

    var queue = Channel.CreateUnbounded<string>();
    queue.Writer.TryWrite("jan");
    queue.Writer.TryWrite("feb");
    queue.Writer.Complete();
    await ProcessJobs(queue.Reader);
    var capture = (Capture)provider.GetRequiredService<ILoggerFactory>();
    Require(capture.Binds == 1 && capture.Writes == 2 && capture.OpenScopes == 0, "logging counts");
    Require(Job.Disposed.SequenceEqual(["1","2"]), "host scoped disposal count");
    await using var other = builder.Build();
    await using var independent = other.CreateAsyncScope();
    var survivor = independent.ServiceProvider.GetRequiredService<IExchange>();
    Require(survivor.Count == 0 && exchange.Count == 7, "plugin singleton shared between applications");

    // A singleton call survives disposal of the scope that resolved its proxy.
    var pending = exchange.WaitAsync("shutdown", default);
    await gate.Entered.Task.WaitAsync(deadline.Token);
    await first.DisposeAsync();
    var closing = app.DisposeAsync().AsTask();
    Require(!closing.IsCompleted, "app closed during the admitted operation");
    gate.Release.SetResult();
    Require(await pending.WaitAsync(deadline.Token) == "shutdown", "unfinished work lost");
    await closing.WaitAsync(deadline.Token);
    Require(survivor.Echo("alive") == "alive", "other connection closed");
    try { _ = exchange.Count; throw new Exception("expired singleton proxy worked"); }
    catch (ObjectDisposedException) { }

    var cancelGate = independent.ServiceProvider.GetRequiredService<Gate>();
    using var stop = new CancellationTokenSource();
    var waiting = survivor.WaitAsync("cancel", stop.Token);
    await cancelGate.Entered.Task.WaitAsync(deadline.Token);
    stop.Cancel();
    try { await waiting.WaitAsync(deadline.Token); throw new Exception("cancellation ignored"); }
    catch (OperationCanceledException) when (!deadline.IsCancellationRequested) { }
    Console.WriteLine("connections=2 binds=1 log-writes=2 jobs=2");

    async Task ProcessJobs(ChannelReader<string> reader)
    {
        await foreach (var work in reader.ReadAllAsync(deadline.Token))
        {
            IReport stale;
            await using (var scope = app.CreateAsyncScope())
            {
                var sp = scope.ServiceProvider;
                var job = sp.GetRequiredService<Job>();
                var implementations = sp.GetServices<IReport>().ToArray();
                stale = sp.GetRequiredService<IReport>();
                Require(ReferenceEquals(stale, implementations[1]), "scoped single selection");
                string id = work == "jan" ? "1" : "2";
                Require(job.Id == id && implementations[0].Write(work) == $"A/{work}/{id}/1" &&
                    stale.Write(work) == $"B/{work}/{id}/2" && job.Count == 2, "shared scoped counter");
                Require(ReferenceEquals(exchange, sp.GetRequiredService<IExchange>()) && exchange.Count == 7 &&
                    (await exchange.EchoAsync(message)).Items.SequenceEqual(message.Items), "singleton state or async DTO");
                Console.WriteLine($"job={work} scope={id} host-count={job.Count}");
            }
            try { stale.Write("expired"); throw new Exception("expired scoped proxy worked"); }
            catch (ObjectDisposedException) { }
        }
    }
}
else throw new ArgumentException(scenario);

if (scenario is not ("jobs" or "scope-drain")) await first.DisposeAsync();
Console.WriteLine($"PASS {scenario}");

static bool Loaded(string name)
{
    using var process = Process.GetCurrentProcess();
    return process.Modules.Cast<ProcessModule>().Any(m =>
        string.Equals(Path.GetFileNameWithoutExtension(m.FileName), name, StringComparison.OrdinalIgnoreCase));
}

static void Require(bool ok, string message)
{
    if (!ok) throw new InvalidOperationException(message);
}

internal sealed class Gate : IHostGate
{
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public int Creations;
    public void Created() => Interlocked.Increment(ref Creations);
    public async Task<string> WaitAsync(string value, CancellationToken token)
    {
        Entered.TrySetResult();
        await Release.Task.WaitAsync(token);
        return value;
    }
}

internal sealed class Job : IJob, IDisposable
{
    private static int nextId;
    public static List<string> Disposed { get; } = [];
    public string Id { get; } = Interlocked.Increment(ref nextId).ToString();
    public int Count { get; private set; }
    public int Increment() => ++Count;
    public void Dispose() => Disposed.Add(Id);
}
