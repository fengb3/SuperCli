using BenchmarkDotNet.Attributes;
using SuperCli.Benchmarks.Probe;

namespace SuperCli.Benchmarks;

public enum RunOnceCase { Ping, DeepPing, Arguments, Mixed, EqualLength, Filter }

[MemoryDiagnoser]
[MedianColumn]
public class RunOnceBenchmarks
{
    [ParamsAllValues]
    public RunOnceCase Case { get; set; }

    private Invocation[] inputs = null!;
    private int index;

    private static Invocation[] Inputs(RunOnceCase scenario) => scenario switch
    {
        RunOnceCase.Ping => [Invocation.For(Scenario.Ping)],
        RunOnceCase.DeepPing => [Invocation.For(Scenario.DeepPing)],
        RunOnceCase.Arguments => [Invocation.For(Scenario.Arguments)],
        RunOnceCase.Filter => [Invocation.For(Scenario.Filter)],
        RunOnceCase.EqualLength =>
        [
            new(["probe", "equal", "--text", "hello world", "--size", "13", "--flag"], 7)
        ],
        RunOnceCase.Mixed =>
        [
            Invocation.For(Scenario.Arguments),
            new(["probe", "run", "--flag", "--number", "13", "--str", "hello world"], 7),
            new(["probe", "run", "--NUMBER", "13", "--STR", "hello world", "--FLAG"], 7),
            new(["probe", "run", "--Str", "hello world", "--Flag", "--Number", "-2"], 3)
        ],
        _ => throw new ArgumentOutOfRangeException(nameof(scenario))
    };

    [GlobalSetup]
    public void Setup() => inputs = Inputs(Case);

    private Invocation NextInput()
    {
        var input = inputs[index];
        if (++index == inputs.Length) index = 0;
        return input;
    }

    [Benchmark(Baseline = true)]
    public async ValueTask<int> FullHost()
    {
        var input = NextInput();
        await using var app = ProbeHost.Build();
        return input.Check(await app.RunAsync(input.Args));
    }

    [Benchmark]
    public async ValueTask<int> RunOnce()
    {
        var input = NextInput();
        return input.Check(await CliApplication.RunOnceAsync(input.Args));
    }

    internal static async Task VerifyAsync()
    {
        await using var app = ProbeHost.Build();
        foreach (var scenario in Enum.GetValues<RunOnceCase>())
        {
            foreach (var input in Inputs(scenario))
            {
                input.Check(await app.RunAsync(input.Args));
                input.Check(await CliApplication.RunOnceAsync(input.Args));
            }
            Console.WriteLine($"PASS RunOnce {scenario}");
        }
    }
}
