# Full host comparison

Both versions use the builder and `RunAsync` without plugins. The baseline
is `94f6fd8`. The second version passes the scoped context through the
generated dispatcher and uses an ordinary DI async scope for local runs.
The probe, command tree and registrations are identical in both versions.

Measured on 2026-12-17 on Windows 11 x64, AMD Ryzen 7 9800X3D, .NET SDK
10.0.300, .NET 10.0.8 and BenchmarkDotNet 0.15.8.

## Steady state

Run this command on each revision, using a separate output directory for each.

```powershell
dotnet run -c Release --project benchmarks/SuperCli.Benchmarks -- --filter '*CommandBenchmarks*' --job short --artifacts artifacts/benchmarks/p1/after
```

Each pair shows before → after. Times are medians in nanoseconds.
Managed allocations are bytes per operation rounded to the nearest byte
from the BenchmarkDotNet GC counters. Full invocation includes building
and disposing the application. Reuse includes a fresh scope on every run.

| Case | Full (ns) | Full (B) | Reuse (ns) | Reuse (B) |
| --- | ---: | ---: | ---: | ---: |
| Ping | 6,014.9 → 2,616.7 | 20,920 → 15,328 | 654.8 → 422.9 | 2,920 → 1,448 |
| DeepPing | 5,916.6 → 2,689.6 | 21,032 → 15,440 | 708.0 → 481.7 | 3,032 → 1,560 |
| Arguments | 5,782.6 → 2,744.1 | 21,056 → 15,464 | 704.8 → 489.4 | 3,056 → 1,584 |
| Singleton | 6,088.1 → 2,965.9 | 21,520 → 15,928 | 734.4 → 482.2 | 3,056 → 1,584 |
| Scoped | 6,091.1 → 3,026.7 | 21,520 → 15,928 | 795.7 → 534.1 | 3,080 → 1,608 |
| Filter | 6,244.6 → 2,941.0 | 21,920 → 16,328 | 789.1 → 560.4 | 3,160 → 1,688 |

Each case used one worker, three warmups and three measured iterations.
ShortRun timing intervals were wide, particularly for Filter. Run the
adaptive job before drawing conclusions about small timing differences.

## Process launch through exit

The [startup harness](README.md#process-startup) shuffled both versions,
both runtimes and both commands in each round. All four executables used
`ProbeRunOnce=false`. After three warmups, all 160 measured processes
returned their expected exit codes with empty output and valid peak samples.

| Runtime | Case | Median ms, before → after | Median peak MiB, before → after | Faster rounds |
| --- | --- | ---: | ---: | ---: |
| JIT | Ping | 80.94 → 78.92 | 26.30 → 25.40 | 16/20 |
| JIT | Arguments | 91.00 → 89.79 | 27.51 → 26.69 | 13/20 |
| Native AOT | Ping | 12.62 → 12.11 | 8.60 → 8.62 | 11/20 |
| Native AOT | Arguments | 20.75 → 20.85 | 10.52 → 10.45 | 10/20 |

The JIT process showed a smaller peak working set. Native AOT launch times
showed no consistent improvement. Its executable grew by 1 KiB.
