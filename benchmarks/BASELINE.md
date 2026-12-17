# Initial measurements after the P0 fixes

Measured on 2026-12-17 with the SuperCli runtime and generator at `87e8d1a`.
The [benchmark commands](README.md) use Release builds on Windows 11 x64,
AMD Ryzen 7 9800X3D, .NET SDK 10.0.300, .NET 10.0.8 and BenchmarkDotNet 0.15.8.
These are local reference measurements. Use a fresh run on the same machine and
command tree when evaluating a change.

## Managed invocation

Times are medians. The first invocation used five separate workers, each
running a single operation without warmup. The steady-state ShortRun used one
worker, three warmup iterations and three measured iterations per case.
Allocations are managed bytes per operation in the steady-state run, shown in KiB.

| Case | First full call (ms) | Full call (µs) | Full (KiB) | Reused app (µs) | Reused (KiB) |
| --- | ---: | ---: | ---: | ---: | ---: |
| Ping | 34.91 | 6.703 | 20.43 | 0.680 | 2.85 |
| DeepPing | 30.51 | 7.706 | 20.54 | 0.764 | 2.96 |
| Arguments | 31.75 | 8.165 | 20.56 | 0.863 | 2.98 |
| Singleton | 33.45 | 6.978 | 21.02 | 0.830 | 2.98 |
| Scoped | 33.50 | 7.688 | 21.02 | 0.859 | 3.01 |
| Filter | 32.03 | 7.005 | 21.41 | 0.818 | 3.09 |

Building and disposing an application alone took 1.788 µs and allocated
11.74 KiB. Creating and disposing an empty public scope took 0.211 µs and
allocated 1.59 KiB. The short run has wide timing intervals. Use the longer
job before drawing conclusions about the relative cost of individual cases.
BenchmarkDotNet flagged short iterations in the first-call run, where each
worker deliberately executes only one timed call.

## New process

Each cell reports the median across 20 measured launches after three warmups
per combination. The harness shuffled the combinations each round, checked all
80 exit codes and captured all 80 peak working sets.

| Command | JIT (ms) | JIT peak (MiB) | Native AOT (ms) | Native AOT peak (MiB) |
| --- | ---: | ---: | ---: | ---: |
| Ping | 82.98 | 26.36 | 16.05 | 8.59 |
| Arguments | 93.25 | 27.53 | 23.78 | 10.46 |
