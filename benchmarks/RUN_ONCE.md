# One-shot invocation results

Measured on 2026-12-17 on Windows 11 x64, AMD Ryzen 7 9800X3D, .NET SDK
10.0.300, .NET 10.0.8 and BenchmarkDotNet 0.15.8. Both entry points use the
same Release probe and command tree. The tree gained an equal-length option
case since the [initial measurements](BASELINE.md). Use the paired results
below to compare the entry points. See [benchmark commands](README.md) to
repeat the measurements.

## Steady state

Each cell shows the median time or managed bytes allocated per call.
BenchmarkDotNet ShortRun used one worker per case, three warmups and three
measured iterations. Inputs were prepared in advance. FullHost builds and
disposes a default application on every call.

| Case | FullHost (ns) | RunOnce (ns) | FullHost (B) | RunOnce (B) |
| --- | ---: | ---: | ---: | ---: |
| Ping | 7,983.66 | 13.58 | 20,920 | 0 |
| DeepPing | 10,122.28 | 20.58 | 21,032 | 0 |
| Arguments | 6,409.65 | 35.32 | 21,056 | 0 |
| Mixed | 5,935.69 | 34.00 | 21,056 | 0 |
| EqualLength | 6,209.16 | 36.16 | 21,056 | 0 |
| Filter | 6,549.68 | 7,598.66 | 21,920 | 21,920 |

The first five cases run directly. Zero measured allocations apply to these
small command bodies and prebuilt inputs on this JIT. Filter falls back to
the full host and was slower in this run. The short job has wide timing
intervals, so use the adaptive job to quantify small differences.

## Process launch through exit

The harness shuffled all eight combinations in each round. Medians cover
20 launches per combination after three warmups. All 160 measured processes
returned the expected exit code and produced no output.

| Runtime | Case | FullHost (ms) | RunOnce (ms) | FullHost peak (MiB) | RunOnce peak (MiB) |
| --- | --- | ---: | ---: | ---: | ---: |
| JIT | Ping | 78.15 | 45.87 | 26.30 | 23.07 |
| JIT | Arguments | 85.22 | 53.60 | 27.50 | 24.24 |
| Native AOT | Ping | 12.18 | 11.52 | 8.62 | 7.81 |
| Native AOT | Arguments | 19.91 | 19.25 | 10.46 | 9.77 |

For Arguments, RunOnce was faster in all 20 JIT rounds with a median saving
of 31.48 ms across paired launches. Native AOT showed a smaller, inconsistent
difference, with RunOnce faster in 12 of 20 rounds. The Native AOT executable
grew by 5.5 KiB when the probe selected RunOnce.
