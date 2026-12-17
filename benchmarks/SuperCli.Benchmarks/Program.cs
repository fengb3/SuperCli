using BenchmarkDotNet.Running;
using SuperCli.Benchmarks;

if (args is ["--verify"])
{
    await Invocation.VerifyAsync();
    return 0;
}

var summaries = BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);
return summaries.Any(summary => summary.HasCriticalValidationErrors ||
    summary.Reports.Any(report => !report.Success)) ? 1 : 0;
