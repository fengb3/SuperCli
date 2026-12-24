# Generated writers, sealed formatters and a shared visitor

Local run on 2026-12-24 at SuperCli `b274c6e`, Windows 11 x64, Intel Core
i7-1260P, logical CPU 2, SDK 11.0.101 targeting .NET 10, Native AOT runtime
and ILCompiler 10.0.16. Run `python benchmarks/Output/run.py` from the root.
See [methodology](README.md) for the fixture and scope.

## Published executable size

| Formats | Models | Direct (KiB) | Concrete (KiB) | Visitor (KiB) | Concrete vs Direct |
| --- | ---: | ---: | ---: | ---: | ---: |
| JSON | 100 | 1,494 | 1,500.5 | 1,599 | +6.5 KiB (+0.4%) |
| JSON + Markdown | 1 | 1,246.5 | 1,242.5 | 1,245.5 | −4 KiB (−0.3%) |
| JSON + Markdown | 10 | 1,312 | 1,281.5 | 1,285.5 | −30.5 KiB (−2.3%) |
| JSON + Markdown | 100 | 1,963 | 1,667 | 1,702.5 | −296 KiB (−15.1%) |

At 100 models, adding Markdown and its dispatch increased the executable by
469 KiB for Direct, 166.5 KiB for Concrete and 103.5 KiB for Visitor.
Concrete shares cell formatting code across models. Direct generates separate
interpolation code for every model's list and array. The difference between
the dual-format binaries includes this change in Markdown rendering strategy.
All size probes passed byte-for-byte output comparisons.

## Native AOT performance

Median ns per operation across 18 rounds, with at least 100 ms of timed work
per sample. A list operation returns one 100-row string. Changes use the
median of the 18 within-round time ratios relative to Direct, followed by
the 25th and 75th percentiles with linear interpolation. Positive changes
mean longer elapsed time. These paired changes can differ from the ratio of
time medians. Allocations are managed bytes per operation in the order
Direct / Concrete / Visitor.

| Models | Operation | Direct | Concrete | Change (middle 50%) | Visitor | Change (middle 50%) | B/op |
| ---: | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 10 | JSON, preselected | 639.3 | 633.8 | -0.2% (-3.1% to +6.6%) | 650.2 | +3.5% (-0.5% to +7.5%) | 0 / 0 / 0 |
| 10 | JSON, early | 879.2 | 882.6 | +0.6% (-1.4% to +2.2%) | 930.6 | +7.2% (+3.5% to +8.8%) | 1,456 / 1,480 / 1,480 |
| 10 | JSON, middle | 901.6 | 903.6 | -0.8% (-5.0% to +3.0%) | 918.0 | +2.3% (-3.2% to +7.2%) | 1,456 / 1,480 / 1,480 |
| 10 | JSON, late | 893.0 | 900.3 | +1.7% (-0.9% to +10.5%) | 934.1 | +4.6% (+3.3% to +7.1%) | 1,456 / 1,480 / 1,480 |
| 10 | JSON, list | 73,933.0 | 72,765.0 | -2.9% (-4.4% to -0.7%) | 74,729.9 | +0.3% (-3.0% to +5.3%) | 140,632 / 140,656 / 140,656 |
| 10 | Markdown, middle | 471.7 | 593.2 | +26.2% (+24.1% to +29.1%) | 626.6 | +32.7% (+30.2% to +46.8%) | 1,400 / 1,432 / 1,432 |
| 10 | Markdown, list | 44,555.9 | 45,226.0 | +1.1% (-0.5% to +6.4%) | 44,839.1 | -1.2% (-2.8% to +6.3%) | 54,800 / 54,832 / 49,264 |
| 100 | JSON, preselected | 690.4 | 645.2 | +0.4% (-17.8% to +5.7%) | 683.6 | +5.3% (-3.5% to +11.3%) | 0 / 0 / 0 |
| 100 | JSON, early | 930.0 | 914.6 | +0.0% (-8.6% to +4.4%) | 1,067.4 | +15.1% (+8.7% to +21.3%) | 1,456 / 1,480 / 1,480 |
| 100 | JSON, middle | 1,158.8 | 1,060.3 | -3.0% (-15.5% to +5.3%) | 1,209.2 | +14.3% (+0.3% to +20.5%) | 1,456 / 1,480 / 1,480 |
| 100 | JSON, late | 1,198.6 | 1,193.9 | +1.6% (-0.7% to +7.6%) | 1,721.8 | +48.4% (+43.6% to +52.5%) | 1,456 / 1,480 / 1,480 |
| 100 | JSON, list | 78,014.7 | 73,672.0 | -3.3% (-13.7% to +3.8%) | 75,218.7 | -1.2% (-10.4% to +4.2%) | 141,048 / 141,072 / 141,072 |
| 100 | Markdown, middle | 608.0 | 718.7 | +21.0% (+13.0% to +26.4%) | 935.4 | +53.4% (+47.6% to +57.7%) | 1,408 / 1,440 / 1,440 |
| 100 | Markdown, list | 46,622.2 | 44,661.7 | -1.4% (-8.2% to +3.6%) | 47,439.3 | +0.1% (-5.5% to +3.4%) | 55,000 / 55,032 / 49,464 |

## Interpretation

* Concrete JSON performance was close to Direct. At 100 models the middle
  half of the paired changes included zero for every JSON workload. There
  is no consistent speed advantage here. Full JSON serialization allocated
  an additional 24 bytes per payload, even for a list of 100 objects. All
  three preselected writer tests measured zero managed allocations.
* Single-object Markdown cost 26% more at 10 models and 21% more at 100
  models with Concrete. Its field-by-field formatting differs from Direct's
  generated string interpolation. List times were close. Concrete allocated
  an additional 32 bytes per Markdown payload.
* The late JSON case took 1,194 ns with Concrete and 1,199 ns with Direct
  at 100 models. Both still used the run-time model switch. The Visitor
  version used a distinct switch and shape traversal and took 1,722 ns.
  These results include differences in model dispatch and generated code
  layout, so they do not isolate the cost of an interface call.

## Native code check

In both 100-model JSON + Markdown builds (size and timing), MSVC `dumpbin /disasm:nobytes`
on the Native AOT `Probe.obj` files showed all 100 Concrete JSON row
methods calling `Utf8JsonWriter` directly. Each had 12 writer calls,
matching Direct (start, ten fields and end). The forwarding calls to
`JsonFormatter.Write*` had been inlined. The generated code still loaded
the underlying writer from the formatter. This check is specific to the
toolchain and methods above.

To inspect the first row after a run, use a Visual Studio Developer PowerShell.

```powershell
$probe = 'artifacts/benchmarks/output/both-100/concrete/build/obj/Probe'
$object = Get-Item "$probe/*/native/Probe.obj"
dumpbin /nologo /disasm:nobytes $object.FullName |
    Select-String '^Probe_OutputProbe_Renderer__WriteRow000:$' -Context 0,85
```
