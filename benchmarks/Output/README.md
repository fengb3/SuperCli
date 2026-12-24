# Output formatting under Native AOT

Run from the repository root with Python 3.11+, a .NET SDK supporting
`net10.0`, the MSVC x64 linker and the Windows SDK.

```powershell
python benchmarks/Output/run.py
```

The runner publishes Release binaries for `win-x64`, checks the outputs,
then cycles through all six permutations of the three implementations.
With the default 18 rounds each implementation runs first, second and last
six times each. It writes generated C#,
isolated build directories, binaries and raw samples to
`artifacts/benchmarks/output/`. Use `--skip-build` only when those binaries
are current. Choose another logical CPU with `--cpu N` or disable affinity
with `--cpu -1`. The defaults are CPU 2, 18 rounds and `--ms 100` per sample.
The [original 18-round run](RESULTS.md) used project references at `b274c6e`.
The runtime and generator sources there match tag `v0.3.0`. Rebuild all
variants once after switching to the pinned package below.

## What changes

All three probes pin the [SuperCli 0.3.0 NuGet package](https://www.nuget.org/packages/SuperCli/0.3.0)
in [Probe.csproj](Probe.csproj). Only Direct loads the packaged generator.
Skill installation is disabled. Changes under `src/` do not affect these probes.

* **Direct** uses the [0.3.0 generator](https://github.com/fengb3/SuperCli/blob/v0.3.0/src/SuperCli.SourceGenerator/OutputFormatterEmitter.cs)
  and its `OutputFormatterImpl.Serialize`. It selects the format from
  `CommandExecuteContext`, matches the runtime type and calls a generated writer.
* **Concrete** uses [fixture-generated methods](fixture.py) with literal field
  names and the same format-first, type-second dispatch order as Direct.
  Each method receives a [sealed formatter](Concrete.cs) as its concrete type.
  The interface describes the contract. Each call such as
  `f.WriteInt32("port", row.Port)` is bound to a specific implementation.
  No inlining hints are used. A single formatter instance handles each full
  serialization, including all 100 rows of a list.
* **Visitor** generates one [shape per DTO](fixture.py). A single type switch
  selects a shape for an object, list or array. The [renderer](Visitor.cs)
  reads the same context once per serialization. It uses one visitor instance
  for the entire payload, including every row in a list. Each property calls a
  typed interface overload. No lookup by format name occurs inside the row loop.

Each synthetic DTO has ten scalar properties. One name varies by model to
avoid identical generated methods. The input includes a pipe, a newline and a
64-bit number. All three JSON implementations use indented `Utf8JsonWriter`,
`MemoryStream`, `ToArray()` and UTF-8 decoding. The Markdown implementations
produce the same text using different code. Direct embeds headings, table
headers and row interpolation in generated methods. Concrete embeds the headers
and writes individual cells through the concrete formatter. Visitor enumerates
columns and appends individual cells. The full-format results include those
differences.

## Checks and metrics

* **Correctness** — Compare stdout byte for byte for every model in each
  size build. Cover a single object, empty and 100-row lists, empty and
  three-row arrays. Parse the JSON and check model IDs and counts. In the
  timing builds, check that the isolated JSON writer matches the full serializer.
* **Size** — Count only the published `Probe.exe` from [Program.cs](Program.cs).
  All models and payload forms are reachable at runtime. PDBs and timing code
  are excluded. The JSON-only control calls the same generated `OutputJson.Write*`
  methods via a dedicated switch, bypassing the dual-format entry point so the
  linker can remove Markdown. The two prototypes compile out Markdown there too.
* **Fields** — [Timing.cs](Timing.cs) resets the same buffer and writer for
  each object. It calls the direct JSON method, passes a reused concrete
  formatter, or visits a preselected shape with a reused visitor.
  This includes object delimiters, ten property
  writes, escaping and flushing. There is no model or format selection here.
* **Full serialization** — Measure a model in the middle of the ordered type
  switch and a list of 100 references to that object. Input construction,
  process startup, CLI parsing and printing are outside the timer. Each sample
  warms up for at least 30 ms. The probe counts current-thread managed bytes
  and checks output length totals. All publishing ends before timing begins.
* **Type selection** — Repeat single-object JSON serialization using models
  early and late in each switch. The 10-model run uses IDs 1, 6 and 9. The
  100-model run uses IDs 11, 51 and 99. Their serialized lengths are checked
  within each run. The format stays fixed. Differences here can reflect type
  matching and generated code layout, even though every object has ten fields.

These probes cover flat DTOs. Costs for nested values, polymorphism, async
streams and full CLI startup remain unmeasured. The size comparison is between
standalone serialization executables, so absolute sizes will differ in a host.
