# Cross-language CLI results

Measured on an AMD Ryzen 7 9800X3D, using the SuperCli runtime and generator at
`80cf84e` (v0.3.0). The [method and commands](README.md) describe how to repeat
the run. All 14 entries passed the two commands and all eleven argument mutations.
The controller used seed 42 for 840 timed processes and 110 allocation probes.

Rust clap finished first in all 30 rounds for both commands. Among .NET Native
AOT entries, ConsoleAppFramework and SuperCli RunOnceAsync had similar simple
command times. CliFx finished first among the .NET entries in every Native AOT
complex round. Small differences can vary with machine load. Startup timings
include the language runtime and should not be interpreted as parser-only costs.

Windows-11-10.0.26300-SP0 · 2026-12-21T01:30:05+08:00 · 30 launches and 5 independent allocation samples where supported.

Medians. Each sample starts a new process. OS and filesystem caches may be warm.
Allocation covers the first framework call only. .NET and Go count different heaps.
N/A means no comparable counter or no standalone executable.

## Simple

`probe run --text "hello world"`

| Framework | Mode | Launch to exit (ms) | Peak (MiB) | First allocation (B) | Exe (MiB) |
| --- | --- | ---: | ---: | ---: | ---: |
| clap | Rust native | 4.840 | 4.53 | N/A | 0.71 |
| ConsoleAppFramework | .NET Native AOT | 8.224 | 7.69 | 32 | 1.10 |
| SuperCli RunOnceAsync | .NET Native AOT | 8.267 | 7.79 | 112 | 3.22 |
| SuperCli full | .NET Native AOT | 8.725 | 8.46 | 25,360 | 3.22 |
| CliFx | .NET Native AOT | 9.493 | 8.97 | 111,072 | 3.20 |
| System.CommandLine | .NET Native AOT | 9.676 | 9.41 | 85,800 | 2.97 |
| Cobra | Go native | 21.974 | 7.70 | 31,768 | 3.79 |
| SuperCli RunOnceAsync | .NET JIT | 38.144 | 23.55 | 200 | 70.60 |
| ConsoleAppFramework | .NET JIT | 38.800 | 23.45 | 56 | 70.17 |
| Commander | Node.js | 39.375 | 41.35 | N/A | N/A |
| System.CommandLine | .NET JIT | 48.994 | 24.77 | 31,056 | 70.54 |
| CliFx | .NET JIT | 55.180 | 25.72 | 94,152 | 70.37 |
| SuperCli full | .NET JIT | 60.308 | 25.81 | 25,968 | 70.60 |
| Click | CPython | 63.901 | 19.16 | N/A | N/A |

## Complex

`probe batch run --source "input file.csv" --target "output file.json" --format json --jobs 8 --retries 3 --limit 5000000000 --ratio 0.75 --timeout 120 --verbose --force`

| Framework | Mode | Launch to exit (ms) | Peak (MiB) | First allocation (B) | Exe (MiB) |
| --- | --- | ---: | ---: | ---: | ---: |
| clap | Rust native | 4.733 | 4.59 | N/A | 0.71 |
| CliFx | .NET Native AOT | 9.583 | 9.05 | 122,720 | 3.20 |
| ConsoleAppFramework | .NET Native AOT | 14.758 | 9.57 | 8,240 | 1.10 |
| SuperCli full | .NET Native AOT | 15.305 | 10.34 | 33,784 | 3.22 |
| SuperCli RunOnceAsync | .NET Native AOT | 15.526 | 9.75 | 8,464 | 3.22 |
| System.CommandLine | .NET Native AOT | 15.973 | 10.64 | 96,024 | 2.97 |
| Cobra | Go native | 21.739 | 7.66 | 35,856 | 3.79 |
| Commander | Node.js | 40.129 | 41.47 | N/A | N/A |
| SuperCli RunOnceAsync | .NET JIT | 45.024 | 24.91 | 2,096 | 70.60 |
| ConsoleAppFramework | .NET JIT | 45.306 | 25.03 | 1,760 | 70.17 |
| System.CommandLine | .NET JIT | 56.281 | 26.03 | 40,744 | 70.54 |
| CliFx | .NET JIT | 56.360 | 25.87 | 105,360 | 70.37 |
| Click | CPython | 63.833 | 19.11 | N/A | N/A |
| SuperCli full | .NET JIT | 68.647 | 27.25 | 28,048 | 70.60 |

## Toolchains and dependencies

- .NET SDK 10.0.300
- .NET 10.0.16
- SuperCli 0.3.0
- ConsoleAppFramework 5.8.1
- System.CommandLine 3.0.1
- CliFx 3.0.1
- rustc 1.91.0 (f8297e351 2025-10-28)
- clap 4.6.10
- Go go1.27.5 windows/amd64
- Cobra v1.10.2
- node v22.21.0
- Commander 14.0.3
- CPython 3.13.7
- Click 8.3.0
