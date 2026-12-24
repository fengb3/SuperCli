# SuperCli benchmarks

## Start here for CLI comparisons

The [cold-start suite](ColdStart/README.md) measures launch through exit,
peak working set, first-invocation managed allocation and executable size.
It runs the same two commands across languages. Each observation starts a new
process and executes one command. For just the .NET entries, use
`python benchmarks/ColdStart/run.py --only jit aot` on Windows x64.

## Output formatting

The [Native AOT formatter benchmark](Output/README.md) compares the 0.3.0
generated JSON and Markdown writers, generated calls to sealed formatters
and a shared typed visitor. It measures steady-state serialization, managed
allocation and published executable size.

## Earlier .NET diagnostics

The older projects below are retained to reproduce past experiments. They use
different command trees. Their repeated in-process timings and allocations
do not enter the cold-start comparison.

Run the commands below from the repository root with the .NET 10 SDK. The
BenchmarkDotNet runner references a small executable that uses the local SuperCli
runtime and source generator. Publishing the executable separately keeps the
measurement tools out of the process startup tests.

See the [initial measurements](BASELINE.md) after the P0 fixes, the
[one-shot comparison](RUN_ONCE.md) for generated direct calls, and the
[full host comparison](FULL_HOST.md) for context reuse, local DI scopes and
host construction. The optional [framework comparison](Comparison/README.md)
uses a separate, smaller command tree and installs its dependencies only
when you build those projects.

## Check the workloads

```powershell
dotnet run -c Release --project benchmarks/SuperCli.Benchmarks -- --verify
```

Verification runs the seven cases below twice on the same application and checks
that the input arrays remain unchanged. It also checks the one-shot workloads
through both entry points. Each measured invocation
checks its exit code. No command writes to the console or loads plugins. All
scenarios share the same command tree.

Run these probes serially. On this branch, plain commands return `void` and save
their result in a static field. The harness consumes it after each successful
call to keep the direct path free of context injection and console I/O.
The historical timings predate this extra step.

| Case | Command | Expected exit | What changes |
| --- | --- | ---: | --- |
| Ping | `probe ping` | 5 | Two command segments, no arguments |
| DeepPing | `probe deep level three ping` | 6 | Five segments, no arguments |
| Arguments | `probe run` | 7 | String, integer and flag |
| Singleton | `injected run` | 7 | One singleton constructor dependency |
| Scoped | `injected run` | 7 | Same command and service, scoped lifetime |
| Filter | `probe filtered` | 7 | One user filter increments the command's exit code from 6 to 7 |
| OutputAndTail | `probe --output markdown run` | 7 | Strip the format and keep `-- --help --output bad` after the command arguments |

The last five cases use `--str "hello world" --number 13 --flag`. Argument arrays
are prepared outside the timed operation. Only the two injection cases register a
business service.

## Steady state

```powershell
dotnet run -c Release --project benchmarks/SuperCli.Benchmarks -- --filter '*' --job short --artifacts artifacts/benchmarks/steady
```

Use the short job for a quick baseline. Omit `--job short` for BenchmarkDotNet's
normal adaptive run before evaluating small changes. Compare the median time and
allocated bytes per operation in the reports under `steady/results`.

| Benchmark | Timed operation |
| --- | --- |
| FullInvocation | Create the builder, register services, build, run once and dispose asynchronously |
| ReuseApplication | Call `RunAsync` on an existing application, including its per-call scope |
| BuildAndDispose | Build and dispose an application with no business service |
| CreateAndDisposeScope | Create and dispose a public scope on an existing application |

These measurements overlap. Adding the rows or subtracting them to infer exact
component costs would ignore lazy initialization and service resolution.

## Compare one-shot invocation

```powershell
dotnet run -c Release --project benchmarks/SuperCli.Benchmarks -- --filter '*RunOnceBenchmarks*' --job short --artifacts artifacts/benchmarks/once
```

`FullHost` builds, runs and disposes a default application per call. `RunOnce`
uses `CliApplication.RunOnceAsync` with the same inputs. Both select a prebuilt
argument array, await the result and check its exit code. Ping, DeepPing and
Arguments exercise the direct path. Mixed rotates four spellings and values.
EqualLength uses `--text`, `--size` and `--flag` to test option matching without
distinct token lengths. Filter checks that the full pipeline still runs.

## First invocation

```powershell
dotnet run -c Release --project benchmarks/SuperCli.Benchmarks -- --filter '*FullInvocation*' --strategy ColdStart --launchCount 5 --warmupCount 0 --iterationCount 1 --invocationCount 1 --unrollFactor 1 --artifacts artifacts/benchmarks/first
```

Each worker measures one complete invocation without a warmup. The worker process
and CLR have already started. Increase `--launchCount` for more samples. Use the
steady-state job for allocation comparisons.

## Process startup

The following PowerShell 7 example targets Windows x64. For other platforms,
adjust the runtime identifier and executable names. Native AOT needs the platform
toolchain. The `ProbeAot` property enables AOT only in the executable project.

```powershell
$probe = 'benchmarks/SuperCli.Benchmarks.Probe'
dotnet publish $probe -c Release -r win-x64 --self-contained false -o artifacts/benchmarks/jit
dotnet publish $probe -c Release -r win-x64 -p:ProbeAot=true -o artifacts/benchmarks/aot
./benchmarks/Measure-Startup.ps1 -JitPath artifacts/benchmarks/jit/SuperCli.Benchmarks.Probe.exe -AotPath artifacts/benchmarks/aot/SuperCli.Benchmarks.Probe.exe
```

For a side-by-side comparison, publish the one-shot variants as well. Keep all
four output directories separate.

```powershell
dotnet publish $probe -c Release -r win-x64 --self-contained false -p:ProbeRunOnce=true -o artifacts/benchmarks/once-jit
dotnet publish $probe -c Release -r win-x64 -p:ProbeAot=true -p:ProbeRunOnce=true -o artifacts/benchmarks/once-aot
$exe = 'SuperCli.Benchmarks.Probe.exe'
$dir = 'artifacts/benchmarks'
./benchmarks/Measure-Startup.ps1 -JitPath "$dir/jit/$exe" -AotPath "$dir/aot/$exe" `
    -RunOnceJitPath "$dir/once-jit/$exe" -RunOnceAotPath "$dir/once-aot/$exe" -Output "$dir/compare.csv"
```

Supply any subset of the executables. Each round shuffles the runtime and command
combinations for Ping and Arguments. The script checks the exit code and empty
output, times process launch through exit, and reads peak working set on Windows.
Missing memory samples are left blank. Defaults are `-Warmup 3` and `-Iterations 20`.
Use `-Output` to change the raw CSV path from `artifacts/benchmarks/startup.csv`.

Keep the machine, runtime, power settings, command tree and job settings fixed
when comparing revisions. Run one measurement at a time. The extra commands and
registrations here change the baseline relative to the smaller host in
[#24](https://github.com/fengb3/SuperCli/issues/24).
