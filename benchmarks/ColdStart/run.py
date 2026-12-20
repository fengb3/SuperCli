"""New process per command, for all runtimes. Run from any directory on Windows x64."""
import argparse
import csv
from datetime import datetime
import json
from pathlib import Path
import platform
import random
import subprocess
import sys

from build import GROUPS, ROOT, build
from cold import CASES, run_process, summarize, verify


def positive(value):
    if int(value) < 1:
        raise argparse.ArgumentTypeError("expected a positive count")
    return int(value)


def sample(probes, out, rounds, allocation_rounds, seed):
    rng = random.Random(seed)
    observations = {(case, probe): [] for case in CASES for probe in probes}
    sizes = {probe: probe.image.stat().st_size if probe.image else None for probe in probes}
    with (out / "samples.csv").open("w", newline="", encoding="utf-8") as stream:
        writer = csv.writer(stream)
        writer.writerow(["case", "framework", "mode", "round", "elapsed_ms", "peak_bytes",
                         "allocated_bytes", "exe_bytes"])
        for allocation, count in [(False, rounds), (True, allocation_rounds)]:
            order = [key for key in observations if not allocation or key[1].allocations]
            for i in range(1, count + 1):
                rng.shuffle(order)
                for case, probe in order:
                    result = run_process(probe, *CASES[case], out, allocation)
                    observations[case, probe].append(result)
                    writer.writerow([case, probe.name, probe.mode, i, result.get("elapsed_ms"),
                                     result.get("peak_bytes"), result.get("allocated_bytes"), sizes[probe]])
                stream.flush()
    return {key: summarize(rows, sizes[key[1]]) for key, rows in observations.items()}


def report(values, out, metadata):
    def size(n):
        return "N/A" if n is None else f"{n / 2**20:.2f}"

    lines = ["# Single-command process measurements", "",
             f"{metadata['platform']} · {metadata['date']} · {metadata['rounds']} launches and "
             f"{metadata['allocation_rounds']} independent allocation samples where supported.",
             "", "Medians. Each sample starts a new process. OS and filesystem caches may be warm.",
             "Allocation covers the first framework call only. .NET and Go count different heaps.",
             "N/A means no comparable counter or no standalone executable.", ""]
    for case, (argv, _) in CASES.items():
        lines.extend([f"## {case.capitalize()}", "", "`" + subprocess.list2cmdline(argv) + "`", "",
                      "| Framework | Mode | Launch to exit (ms) | Peak (MiB) | First allocation (B) | Exe (MiB) |",
                      "| --- | --- | ---: | ---: | ---: | ---: |"])
        items = [(probe, v) for (label, probe), v in values.items() if label == case]
        for probe, (ms, peak, allocated, exe) in sorted(items, key=lambda item: item[1][0]):
            count = f"{allocated:,}" if allocated is not None else "N/A"
            lines.append(f"| {probe.name} | {probe.mode} | {ms:.3f} | {size(peak)} | {count} | {size(exe)} |")
        lines.append("")
    lines.extend(["## Toolchains and dependencies", ""])
    lines += [f"- {k} {v}" for k, v in metadata["versions"].items()]
    text = "\n".join(lines) + "\n"
    (out / "results.md").write_text(text, encoding="utf-8")
    print(text)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--only", nargs="+", choices=GROUPS, default=GROUPS)
    parser.add_argument("--rounds", type=positive, default=30)
    parser.add_argument("--allocation-rounds", type=positive, default=5)
    parser.add_argument("--seed", type=int, default=42)
    parser.add_argument("--verify-only", action="store_true")
    parser.add_argument("--out", type=Path, help="New output directory. Defaults to a timestamped folder.")
    args = parser.parse_args()
    if sys.platform != "win32" or platform.machine().upper() not in ("AMD64", "X86_64"):
        parser.error("This harness measures peak working set on Windows x64.")
    date = datetime.now().astimezone()
    out = (args.out or ROOT / "artifacts/cold-start" / date.strftime("%Y%m%d-%H%M%S")).resolve()
    if out.exists():
        parser.error(f"Use a new directory so outputs cannot mix: {out}")
    out.mkdir(parents=True)
    print(f"Output: {out}", flush=True)
    versions = {}
    probes = list(build(out, args.only, versions))
    metadata = dict(date=date.isoformat(timespec="seconds"), platform=platform.platform(),
                    versions=versions, cases=CASES, groups=args.only, rounds=args.rounds,
                    allocation_rounds=args.allocation_rounds, seed=args.seed)
    (out / "run.json").write_text(json.dumps(metadata, indent=2), encoding="utf-8")
    for probe in probes:
        verify(probe, out)
        print(f"Verified {probe.name} ({probe.mode})", flush=True)
    if not args.verify_only:
        values = sample(probes, out, args.rounds, args.allocation_rounds, args.seed)
        report(values, out, metadata)


if __name__ == "__main__":
    main()
