# Cold-start CLI comparison

One sample starts one real CLI process, invokes one command and waits for exit.
There is no invocation loop in a probe. The controller starts separate processes
for validation, time and memory measurements. See the [local results](RESULTS.md).

## Run

Use Windows x64 and CPython 3.11 or later. The controller uses only the standard
library. Run from the repository root in PowerShell.

```powershell
python -m unittest discover -s benchmarks/ColdStart -v
python benchmarks/ColdStart/run.py
```

The default run builds all targets using the toolchains below on PATH.
For a portable Go install, the runner also looks for
`artifacts/cold-start/tools/go/bin/go.exe` when Go is absent from PATH.
Choose a subset to use just its dependencies. A missing tool or failed check
stops the run. There are no silent skips.

```powershell
python benchmarks/ColdStart/run.py --only jit aot --verify-only
python benchmarks/ColdStart/run.py --only rust go node python --rounds 10
python benchmarks/ColdStart/run.py --rounds 30 --allocation-rounds 5 --seed 42
```

| Group | Frameworks | Build and launch |
| --- | --- | --- |
| `jit` | SuperCli, ConsoleAppFramework, System.CommandLine, CliFx | .NET 10 SDK, self-contained Release single file for win-x64 |
| `aot` | Same .NET projects | .NET 10 SDK and Native AOT toolchain with the MSVC x64 linker and Windows SDK |
| `rust` | clap | Rust MSVC toolchain and Cargo, locked release build |
| `go` | Cobra | Go 1.24+, `go build -mod=readonly -trimpath` with default symbol settings |
| `node` | Commander | Node.js 20+ and npm, `npm ci` followed by direct Node execution |
| `python` | Click | CPython and pip, packages installed to the run directory, direct interpreter execution |

The .NET projects reference the SuperCli runtime and generator in this checkout.
Both .NET modes use runtime packs 10.0.16. SuperCli has two entries. The generated
`RunOnceAsync` path can invoke both synchronous commands directly. The full host
builds and disposes the application, including DI scope and Ctrl+C handling.
On this branch both SuperCli entries use `void` commands. The process adapter
reads their result from a static field to keep stdout empty and preserve
direct dispatch. Earlier measurements predate this step.
All probes register the same two command paths and check every bound value.
There are no user filters, plugins, business services or file operations in the commands.

## Command contract

Every launcher receives the same token array after its executable or script name.
Quoted strings are one argument. Successful checks produce empty stdout and stderr.

```text
probe run --text "hello world"
probe batch run --source "input file.csv" --target "output file.json" --format json --jobs 8 --retries 3 --limit 5000000000 --ratio 0.75 --timeout 120 --verbose --force
```

The first command exits with 5, the second with 7. These intentional exit codes
confirm dispatch. The controller also tests each option separately by changing
its value or removing a switch. All eleven mutations must exit with 3. No check
is included in the medians. Every timed invocation rechecks output and exit code.

## Four metrics

| Metric | Definition |
| --- | --- |
| Launch to exit | Wall time from immediately before process creation to the OS reporting exit. Includes runtime startup and shutdown. Excludes building, validation, reading output and collecting counters. |
| Peak memory | Windows peak working set of that process, queried after exit using the open process handle. Includes shared resident pages. |
| First managed allocation | Bytes allocated from just before CLI construction through command completion, once, in a separate fresh process. Includes framework initialization at the entry point. Excludes pre-entry runtime work, constructing argv, and printing the measurement. |
| Executable size | File length of the actual standalone release executable. External symbols are excluded. JIT bundles include the .NET runtime. Scripts use a shared interpreter and have no standalone executable. |

Normal processes run with `SUPERCLI_BENCH_ALLOC` unset. An allocation probe
receives `SUPERCLI_BENCH_ALLOC=1`, prints one decimal byte count and returns the
same command exit code. It does no numeric parsing before the first call.
.NET uses the difference of two precise `GC.GetTotalAllocatedBytes` readings.
Go uses the change in `runtime.MemStats.TotalAlloc` and excludes package
initialization before `main`. The counters cover different heaps. CliFx reads
the environment, which includes the diagnostic variable on allocation runs.
Rust has no managed heap. Node and CPython probes do not provide an equivalent
cumulative counter. These values stay blank in CSV and appear as N/A in the report.
A measured zero is retained as zero.

## Reading a run

The controller shuffles all selected entry and command pairs each round with
the supplied seed, runs them serially, then does a separate allocation pass.
The defaults are 30 normal and 5 diagnostic launches per eligible combination.
All results are medians. Validation can populate OS caches, extract .NET bundle
files and prepare interpreter caches. This measures new processes on a running
system, not the first launch after installation or reboot.

Each run gets a new folder in `artifacts/cold-start/`. Use `--out <new-directory>`
to choose another location. It contains the published probes, `run.json` with
versions and arguments, `samples.csv` with individual observations and
`results.md` with both tables. Run one comparison at a time. Compare revisions
on the same machine with the same runtime, toolchains, power profile and environment.

To add a target, implement both commands, add a build group and return a
`Probe` from `build.py`. Use an absolute executable path and any fixed arguments
as separate tokens. Avoid a shell or package manager in the measured command.
Only enable allocation diagnostics if the runtime exposes a cumulative counter.
