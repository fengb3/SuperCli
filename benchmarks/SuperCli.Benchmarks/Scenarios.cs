using Microsoft.Extensions.DependencyInjection;
using SuperCli.Benchmarks.Probe;

namespace SuperCli.Benchmarks;

public enum Scenario { Ping, DeepPing, Arguments, Singleton, Scoped, Filter, OutputAndTail }

internal sealed record Invocation(string[] Args, int Expected, ServiceLifetime? Lifetime = null)
{
    internal static Invocation For(Scenario scenario)
    {
        string[] options = ["--str", "hello world", "--number", "13", "--flag"];
        return scenario switch
        {
            Scenario.Ping => new(["probe", "ping"], 5),
            Scenario.DeepPing => new(["probe", "deep", "level", "three", "ping"], 6),
            Scenario.Arguments => new(["probe", "run", .. options], 7),
            Scenario.Singleton => new(["injected", "run", .. options], 7, ServiceLifetime.Singleton),
            Scenario.Scoped => new(["injected", "run", .. options], 7, ServiceLifetime.Scoped),
            Scenario.Filter => new(["probe", "filtered", .. options], 7),
            Scenario.OutputAndTail => new(["probe", "--output", "markdown", "run", .. options,
                "--", "--help", "--output", "bad"], 7),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
    }

    internal int Check(int exitCode)
    {
        var code = ProbeHost.ConsumeResult(exitCode);
        return code == Expected ? code :
            throw new InvalidOperationException($"{string.Join(' ', Args)} returned {code}, expected {Expected}.");
    }

    internal static async Task VerifyAsync()
    {
        foreach (var scenario in Enum.GetValues<Scenario>())
        {
            var input = For(scenario);
            var original = input.Args.ToArray();
            await using var app = ProbeHost.Build(input.Lifetime);
            input.Check(await app.RunAsync(input.Args));
            input.Check(await app.RunAsync(input.Args));
            if (!original.SequenceEqual(input.Args))
                throw new InvalidOperationException($"{scenario} modified its input array.");
            Console.WriteLine($"PASS {scenario}");
        }
        await RunOnceBenchmarks.VerifyAsync();
    }
}
