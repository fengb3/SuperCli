# Comparing CLI entry points

For the current single-command, cross-language comparison, use the
[cold-start suite](../ColdStart/README.md). This directory reproduces the
earlier .NET-only measurements.

These optional .NET 10 projects are outside the solution. They compare a single
invocation from a prebuilt argument array and a fresh process from launch to
exit. Each executable has the same three leaves and no business dependencies,
user filters, plugins or console output on success.

| Command | Expected exit |
| --- | ---: |
| `probe ping` | 5 |
| `probe deep level three ping` | 6 |
| `probe run --str "hello world" --number 13 --flag` | 7 |

The third command returns 3 for a different string or number, or an omitted
flag. Verification checks all six inputs twice, including argument immutability
and the worker's exit code. The CAF and CliFx adapters save and restore
`Environment.ExitCode`, so run them serially. Run SuperCli serially too.
On this branch its `void` commands write a static result that the adapter reads
after each successful invocation. This keeps stdout empty and the direct
path eligible. The local results below predate this extra step.

## Reproduce

From the repository root, run one measurement at a time.

```powershell
$runner = 'benchmarks/Comparison/Runner'
dotnet run -c Release --project $runner -- --verify
dotnet run -c Release --project $runner -- --filter '*FrameworkBenchmarks*' --job short --artifacts artifacts/benchmarks/frameworks/steady
./benchmarks/Comparison/Measure-Frameworks.ps1
```

The .NET 10 SDK builds the runner and four probes. The startup script uses
PowerShell 7 and publishes Windows x64, including two SuperCli executables
that select different entry points at compile time. Use `-JitOnly` to skip
the Native AOT toolchain. The harness checks all exit codes and empty output
and saves raw process samples to `artifacts/benchmarks/frameworks/startup.csv`.

## What each timed call does

| Entry | Per-call work |
| --- | --- |
| SuperCli full | Build, run and asynchronously dispose the default host with a DI scope and Ctrl+C handling |
| SuperCli once | Call the generated `RunOnceAsync` direct path for these synchronous instance commands |
| ConsoleAppFramework 5.8.1 | Create the builder, add instance commands and run synchronously |
| System.CommandLine 3.0.1 | Construct the command and option objects, parse and invoke synchronously |
| CliFx 3.0.1 | Build the application with generated command discovery and call `RunAsync` |

The extra CliFx in-process control supplies an empty environment dictionary.
The default entry point reads the process environment. The effect varies with
the number and size of variables. All process measurements use the default.

This workload measures the cost of one invocation including setup. Applications
that cache a command tree or reuse a host have different costs. The SuperCli
probe has fewer commands and registrations than the main benchmark suite.
CliFx 3.0.1 works with the compiler in SDK 10.0.300. The generator in 3.1.0
required a newer compiler on this machine.

## Local results

Measured on December 18, 2026 with the P1.3 changes, Windows 11 x64,
AMD Ryzen 7 9800X3D, .NET SDK 10.0.300, .NET 10.0.8 and BenchmarkDotNet 0.15.8.

### Steady state

BenchmarkDotNet ShortRun measured `probe run` with one worker per entry,
three warmups and three measured iterations. Each operation checks the exit
code. These short runs are useful for scale. Rerun without `--job short` for
small timing differences.

| Entry | Median (ns) | Managed bytes per call |
| --- | ---: | ---: |
| SuperCli full | 1,963.47 | 9,736 |
| SuperCli once | 34.67 | 0 |
| ConsoleAppFramework | 28.55 | 32 |
| System.CommandLine | 2,287.50 | 11,192 |
| CliFx | 15,211.21 | 75,952 |
| CliFx with an empty environment | 7,640.52 | 45,120 |

The CAF entry point is synchronous. SuperCli once returns a `ValueTask<int>`.
Its zero observed allocations apply to the prebuilt input and this simple
command body. The full SuperCli entry point includes DI setup, scope
management, cancellation handling and disposal.

### New process

Times cover process launch through exit. Peak memory is the process working set.
Each median covers 20 measured launches after three warmups. The harness
randomized the 20 combinations each round. All 400 launches passed output
and exit checks and yielded peak samples. The ten binaries also passed the
deep command and all three negative cases. Binary sizes exclude symbols.

| Entry | Command | JIT (ms) | Peak (MiB) | Native AOT (ms) | Peak (MiB) | AOT exe (MiB) |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| SuperCli full | run | 90.72 | 26.29 | 22.94 | 10.38 | 3.20 |
| SuperCli once | run | 61.64 | 24.15 | 22.01 | 9.75 | 3.20 |
| ConsoleAppFramework | run | 59.40 | 24.03 | 21.64 | 9.55 | 1.07 |
| System.CommandLine | run | 73.88 | 25.34 | 22.83 | 10.59 | 2.96 |
| CliFx | run | 72.48 | 25.11 | 14.59 | 8.97 | 3.14 |
| SuperCli full | ping | 81.29 | 24.99 | 14.50 | 8.50 | 3.20 |
| SuperCli once | ping | 52.96 | 22.95 | 13.99 | 7.80 | 3.20 |
| ConsoleAppFramework | ping | 51.85 | 22.92 | 13.13 | 7.75 | 1.07 |
| System.CommandLine | ping | 61.50 | 23.91 | 15.46 | 9.35 | 2.96 |
| CliFx | ping | 71.17 | 25.00 | 14.39 | 8.91 | 3.14 |

For `run`, ConsoleAppFramework finished first in 13 JIT rounds and SuperCli
once in the other seven. CliFx finished first in all 20 Native AOT rounds.
