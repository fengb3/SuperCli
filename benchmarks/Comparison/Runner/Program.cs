using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Running;
using SuperCli.Comparison;

if (args is ["--verify"])
{
    await FrameworkBenchmarks.VerifyAsync();
    return 0;
}

var summaries = BenchmarkSwitcher.FromAssembly(typeof(FrameworkBenchmarks).Assembly).Run(args);
return summaries.Any(summary => summary.HasCriticalValidationErrors ||
    summary.Reports.Any(report => !report.Success)) ? 1 : 0;

[MemoryDiagnoser]
[MedianColumn]
public class FrameworkBenchmarks
{
    private static readonly string[] Input = ["probe", "run", "--str", "hello world", "--number", "13", "--flag"];
    private static readonly Dictionary<string, string> EmptyEnvironment = [];

    private static int Check(int exit) => exit == 7 ? exit : throw new InvalidOperationException($"Unexpected exit {exit}");

    [Benchmark] public async ValueTask<int> SuperCliFull() => Check(await SuperCliProbe.FullHost(Input));
    [Benchmark] public async ValueTask<int> SuperCliOnce() => Check(await SuperCliProbe.RunOnce(Input));
    [Benchmark] public int ConsoleAppFramework() => Check(CafProbe.Main(Input));
    [Benchmark] public int SystemCommandLine() => Check(SystemCommandLineProbe.Main(Input));
    [Benchmark] public async ValueTask<int> CliFx() => Check(await CliFxProbe.Main(Input));
    [Benchmark] public async ValueTask<int> CliFxEmptyEnvironment() => Check(await CliFxProbe.Run(Input, EmptyEnvironment));

    internal static async Task VerifyAsync()
    {
        (string[] Args, int Exit)[] cases =
        [
            (["probe", "ping"], 5),
            (["probe", "deep", "level", "three", "ping"], 6),
            (Input, 7),
            (["probe", "run", "--str", "other", "--number", "13", "--flag"], 3),
            (["probe", "run", "--str", "hello world", "--number", "14", "--flag"], 3),
            (Input[..^1], 3)
        ];
        var originalExit = Environment.ExitCode;
        for (int round = 0; round < 2; round++)
        {
            foreach (var (args, expected) in cases)
            {
                var original = args.ToArray();
                void Verify(string name, int exit)
                {
                    if (exit != expected || !args.SequenceEqual(original) || Environment.ExitCode != originalExit)
                        throw new InvalidOperationException($"{name} failed on {string.Join(' ', original)} (exit {exit})");
                }
                Verify("SuperCli full", await SuperCliProbe.FullHost(args));
                Verify("SuperCli once", await SuperCliProbe.RunOnce(args));
                Verify("ConsoleAppFramework", CafProbe.Main(args));
                Verify("System.CommandLine", SystemCommandLineProbe.Main(args));
                Verify("CliFx", await CliFxProbe.Main(args));
                Verify("CliFx with an empty environment", await CliFxProbe.Run(args, EmptyEnvironment));
            }
        }
        Console.WriteLine("PASS 6 variants × 6 inputs × 2 rounds");
    }
}
