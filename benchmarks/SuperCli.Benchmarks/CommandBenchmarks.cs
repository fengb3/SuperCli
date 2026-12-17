using BenchmarkDotNet.Attributes;
using SuperCli.Benchmarks.Probe;

namespace SuperCli.Benchmarks;

[MemoryDiagnoser]
[MedianColumn]
public class CommandBenchmarks
{
    [ParamsAllValues]
    public Scenario Case { get; set; }

    private Invocation input = null!;
    private CliApplication app = null!;

    [GlobalSetup(Target = nameof(FullInvocation))]
    public void PrepareInput() => input = Invocation.For(Case);

    [GlobalSetup(Target = nameof(ReuseApplication))]
    public void BuildOnce()
    {
        PrepareInput();
        app = ProbeHost.Build(input.Lifetime);
    }

    [GlobalCleanup(Target = nameof(ReuseApplication))]
    public async Task DisposeApplication() => await app.DisposeAsync();

    [Benchmark]
    public async Task<int> FullInvocation()
    {
        await using var application = ProbeHost.Build(input.Lifetime);
        return input.Check(await application.RunAsync(input.Args));
    }

    [Benchmark]
    public async Task<int> ReuseApplication() => input.Check(await app.RunAsync(input.Args));
}

[MemoryDiagnoser]
[MedianColumn]
public class LifecycleBenchmarks
{
    private CliApplication app = null!;

    [GlobalSetup(Target = nameof(CreateAndDisposeScope))]
    public void BuildOnce() => app = ProbeHost.Build();

    [GlobalCleanup(Target = nameof(CreateAndDisposeScope))]
    public async Task DisposeApplication() => await app.DisposeAsync();

    [Benchmark]
    public async Task BuildAndDispose()
    {
        await using var application = ProbeHost.Build();
    }

    [Benchmark]
    public async Task CreateAndDisposeScope()
    {
        await using var scope = app.CreateAsyncScope();
    }
}
