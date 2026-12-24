"""Publish isolated Native AOT executables and compare them on one logical CPU."""
import argparse
from itertools import permutations
import json
from pathlib import Path
from statistics import median
import subprocess
import time

from fixture import generate

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
OUT = ROOT / "artifacts/benchmarks/output"
VARIANTS = ("direct", "concrete", "visitor")
ORDERS = tuple(permutations(VARIANTS))


def build(directory, variant, count, json_only, timing):
    dest = directory / variant
    dest.mkdir(parents=True, exist_ok=True)
    fixture = dest / "Fixture.g.cs"
    generate(fixture, count, variant, json_only)
    print("Publishing", dest.relative_to(ROOT), flush=True)
    subprocess.run([
        "dotnet", "publish", HERE / "Probe.csproj", "-c", "Release", "-r", "win-x64",
        "--artifacts-path", dest / "build", "-o", dest / "publish", "-v:q",
        f"-p:Fixture={fixture}", f"-p:Variant={variant}",
        f"-p:JsonOnly={json_only}", f"-p:Timing={timing}",
    ], check=True, cwd=directory)
    return dest / "publish/Probe.exe"


def verify(probes, count, json_only):
    for fmt in (("json",) if json_only else ("json", "markdown")):
        for kind, rows in (("one", 1), ("list", 0), ("list", 100), ("array", 0), ("array", 3)):
            outputs = {v: subprocess.check_output([exe, fmt, kind, str(rows)]) for v, exe in probes.items()}
            direct = outputs["direct"]
            for variant, payload in outputs.items():
                if not payload.strip() or payload != direct:
                    raise ValueError(f"Output mismatch for {variant}, {count} models, {fmt} {kind} {rows}")
            if fmt == "json":
                decoder = json.JSONDecoder()
                tail = direct.decode().lstrip()
                for model in range(count):
                    value, end = decoder.raw_decode(tail)
                    tail = tail[end:].lstrip()
                    items = [value] if kind == "one" else value
                    if len(items) != rows or any(item[f"id{model:03}"] != model + 1 for item in items):
                        raise ValueError(f"Invalid JSON payload for {model}, {kind} {rows}")
                if tail:
                    raise ValueError("Trailing JSON data")


def timed(exe, cpu, milliseconds):
    lines = subprocess.check_output([exe, str(cpu), str(milliseconds)], text=True).splitlines()
    result = {}
    for line in lines:
        name, *values = line.split()
        ticks, frequency, calls, allocated, length = map(int, values)
        result[name] = dict(ns=ticks * 1e9 / frequency / calls, bytes=allocated / calls,
                            calls=calls, length=length)
    if set(result) != {"fields", "json-one", "json-list", "markdown-one", "markdown-list",
                       "json-early", "json-late"}:
        raise ValueError(f"Unexpected timing results: {result}")
    return result


def measure(probes, args):
    samples = []
    for i in range(args.rounds):
        order = ORDERS[i % len(ORDERS)]
        sample = {key: timed(probes[key], args.cpu, args.ms) for key in order}
        for name, value in sample["direct"].items():
            if any(value["length"] != sample[v][name]["length"] for v in VARIANTS):
                raise ValueError(f"Different payload lengths: {name}")
        samples.append(sample)
        print(".", end="", flush=True)
    print()
    for name in samples[0]["direct"]:
        def mid(key, metric):
            return median(s[key][name][metric] for s in samples)
        parts = []
        for v in VARIANTS:
            ratios = [s[v][name]["ns"] / s["direct"][name]["ns"] for s in samples]
            parts.append(f"{v} {mid(v,'ns'):.1f} ns ({median(ratios)-1:+.1%}), {mid(v,'bytes'):.0f} B")
        print(f"{name:15} {' | '.join(parts)}")
    return samples


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--rounds", type=int, default=18)
    parser.add_argument("--ms", type=int, default=100, help="minimum measured time per sample")
    parser.add_argument("--cpu", type=int, default=2, help="logical CPU index, -1 to disable affinity")
    parser.add_argument("--skip-build", action="store_true", help="use the existing published probes")
    args = parser.parse_args()
    if args.rounds < 1 or args.ms < 1 or not -1 <= args.cpu < 64:
        parser.error("Expected positive rounds and ms, and CPU between -1 and 63")
    report = dict(settings=vars(args), sizes={}, samples={})
    report["sdk"] = subprocess.check_output(["dotnet", "--version"], text=True, cwd=ROOT).strip()
    timers = {}
    for mode, count in (("both", 1), ("both", 10), ("both", 100), ("json", 100),
                        ("timing", 10), ("timing", 100)):
        key = f"{mode}-{count}"
        directory = OUT / key
        probes = {}
        for variant in VARIANTS:
            if args.skip_build:
                probes[variant] = directory / variant / "publish/Probe.exe"
            else:
                probes[variant] = build(directory, variant, count, mode == "json", mode == "timing")
        if mode == "timing":
            timers[key] = probes
        else:
            verify(probes, count, mode == "json")
            sizes = {v: exe.stat().st_size for v, exe in probes.items()}
            report["sizes"][key] = sizes
            print(f"{key}: identical output, {sizes} B", flush=True)

    for key, probes in timers.items():
        print(key, end=" ", flush=True)
        report["samples"][key] = measure(probes, args)
    result = OUT / f"results-{time.time_ns()}.json"
    result.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    print(result)


if __name__ == "__main__":
    main()
