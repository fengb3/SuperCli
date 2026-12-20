# Full host comparison

All versions use the builder and `RunAsync` without plugins. The first comparison
starts at `94f6fd8`. Revision `78b7a3f` passes the scoped context through the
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

## Host construction and lazy plugin state

The second comparison starts at `78b7a3f` and measures the P1.3 changes.
Both builds ran on the same machine with the same Release probe and ShortRun
settings described above, on December 17–18, 2026. The baseline was measured
again for this comparison. To include lifecycle costs, use
`--filter '*CommandBenchmarks*' '*LifecycleBenchmarks*'`.

The local host now builds DI directly from the service collection, checks
the empty service catalog without constructing lookup tables, and creates
plugin resources only on demand. It still owns any public scopes.

| Case | Full (ns) | Full (B) | Reuse (ns) | Reuse (B) |
| --- | ---: | ---: | ---: | ---: |
| Ping | 3,015.4 → 1,920.2 | 15,328 → 10,264 | 482.8 → 460.3 | 1,448 → 1,448 |
| DeepPing | 3,219.2 → 2,137.8 | 15,440 → 10,376 | 510.8 → 536.4 | 1,560 → 1,560 |
| Arguments | 3,156.4 → 2,032.5 | 15,464 → 10,400 | 592.9 → 543.3 | 1,584 → 1,584 |
| Singleton | 3,364.0 → 2,342.0 | 15,928 → 10,864 | 577.9 → 631.9 | 1,584 → 1,584 |
| Scoped | 3,278.9 → 2,489.5 | 15,928 → 10,864 | 608.6 → 574.0 | 1,608 → 1,608 |
| Filter | 3,123.7 → 2,201.8 | 16,328 → 11,264 | 591.4 → 587.0 | 1,688 → 1,688 |

| Lifecycle operation | Median ns | Allocated B |
| --- | ---: | ---: |
| Build and dispose | 1,910.9 → 830.3 | 12,024 → 6,960 |
| Create and dispose a public scope | 234.5 → 138.6 | 1,624 → 408 |

Each full invocation saved 5,064 bytes. Reused applications showed unchanged
allocations and mixed timing differences. Public scope creation is a separate
workload since local invocations already use ordinary DI scopes.

### Process measurements

The same startup harness checked 160 processes across 20 randomized rounds
after three warmups. Each revision used the full host for both runtime modes.

| Runtime | Case | Median ms, before → after | Median peak MiB, before → after | Faster rounds |
| --- | --- | ---: | ---: | ---: |
| JIT | Ping | 87.93 → 85.59 | 25.41 → 25.03 | 16/20 |
| JIT | Arguments | 96.67 → 93.81 | 26.68 → 26.33 | 15/20 |
| Native AOT | Ping | 15.10 → 15.29 | 8.61 → 8.60 | 8/20 |
| Native AOT | Arguments | 23.33 → 24.31 | 10.54 → 10.37 | 11/20 |

JIT launch times generally improved. Native AOT results varied across
rounds. Both Native AOT binaries were 3,386,368 bytes.

## Command pipelines and argument copies

Measured on December 18, 2026 using the same machine and SDK. Both runs
used the seven [command workloads](README.md#check-the-workloads) and
`--filter '*CommandBenchmarks*' --job short`. The baseline reran P1.3.
The second run used P1.4 and P1.5 together. Times are medians and allocations
are managed bytes per operation. Small timing changes can vary with machine load.

| Case | Full (ns) | Full (B) | Reuse (ns) | Reuse (B) |
| --- | ---: | ---: | ---: | ---: |
| Ping | 1,573.4 → 1,494.2 | 10,264 → 9,976 | 381.4 → 354.7 | 1,448 → 1,160 |
| DeepPing | 1,799.2 → 1,572.1 | 10,376 → 10,000 | 461.3 → 393.4 | 1,560 → 1,184 |
| Arguments | 1,670.5 → 1,534.0 | 10,400 → 10,024 | 463.1 → 404.4 | 1,584 → 1,208 |
| Singleton | 1,987.7 → 1,771.4 | 10,864 → 10,488 | 469.4 → 421.4 | 1,584 → 1,208 |
| Scoped | 1,911.7 → 1,783.1 | 10,864 → 10,488 | 491.3 → 453.4 | 1,608 → 1,232 |
| Filter | 1,830.9 → 1,783.4 | 11,264 → 11,088 | 499.0 → 462.2 | 1,688 → 1,512 |
| OutputAndTail | 1,747.9 → 1,641.6 | 10,512 → 10,184 | 489.4 → 436.5 | 1,696 → 1,368 |

Arguments saved 376 bytes per call. Filter retained the middleware chain
and saved 176 bytes. Both use an invocation-local array that filters may
edit. OutputAndTail exercises the extra copy needed when removing options
and preserving the separator and trailing arguments.

### Startup with the full host

The harness checked all 160 exits and peak working sets across 20 randomized
rounds after three warmups. Both JIT and Native AOT also passed the filtered
and unfiltered commands with `--output markdown` and a literal tail.

| Runtime | Case | Median ms, before → after | Median peak MiB, before → after | Faster rounds |
| --- | --- | ---: | ---: | ---: |
| JIT | Ping | 60.85 → 58.83 | 25.03 → 25.03 | 14/20 |
| JIT | Arguments | 67.43 → 65.71 | 26.32 → 26.36 | 14/20 |
| Native AOT | Ping | 9.65 → 9.23 | 8.52 → 8.53 | 11/20 |
| Native AOT | Arguments | 15.20 → 15.30 | 10.41 → 10.37 | 10/20 |

JIT times were lower in most rounds. Native AOT showed no consistent
timing change. The AOT executable shrank by 3,584 bytes.
