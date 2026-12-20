"""Launch one fresh Windows process for each observation. No shell or CLI wrapper."""
import ctypes as ct
from dataclasses import dataclass
import os
from pathlib import Path
import statistics
import subprocess
import time


CASES = {
    "simple": (["probe", "run", "--text", "hello world"], 5),
    "complex": ([
        "probe", "batch", "run", "--source", "input file.csv",
        "--target", "output file.json", "--format", "json", "--jobs", "8",
        "--retries", "3", "--limit", "5000000000", "--ratio", "0.75",
        "--timeout", "120", "--verbose", "--force",
    ], 7),
}
ALLOC_ENV = "SUPERCLI_BENCH_ALLOC"


@dataclass(frozen=True)
class Probe:
    name: str
    mode: str
    command: tuple[str, ...]  # executable, then interpreter options and script if needed
    allocations: bool
    image: Path | None  # no standalone executable for a script


def mutations(argv):
    """Each option must affect the exit code, including both switches."""
    for i, token in enumerate(argv):
        if not token.startswith("--"):
            continue
        if token in ("--verbose", "--force"):
            yield argv[:i] + argv[i + 1:]
        else:
            replacement = "other" if token in ("--text", "--source", "--target", "--format") else "2"
            yield argv[:i + 1] + [replacement] + argv[i + 2:]


def check(expected, actual, out, err, allocation):
    if actual == expected and not err:
        if allocation and out.strip().isdigit():
            return int(out)
        if not allocation and not out:
            return None
    raise ValueError(f"expected exit {expected}, got {actual}, allocation={allocation}, "
                     f"stdout={out[:300]!r}, stderr={err[:300]!r}")


class ProcessMemoryCounters(ct.Structure):
    # PROCESS_MEMORY_COUNTERS starts with two DWORDs followed by eight SIZE_Ts.
    _fields_ = [("size", ct.c_uint32), ("faults", ct.c_uint32),
                ("peak", ct.c_size_t), ("remaining", ct.c_size_t * 7)]


def peak_working_set(process):
    # Query the still-open handle after exit so a short-lived process cannot evade sampling.
    query = ct.WinDLL("kernel32", use_last_error=True).K32GetProcessMemoryInfo
    query.argtypes = (ct.c_void_p, ct.POINTER(ProcessMemoryCounters), ct.c_uint32)
    query.restype = ct.c_int
    counters = ProcessMemoryCounters()
    counters.size = ct.sizeof(counters)
    if not query(int(process._handle), ct.byref(counters), counters.size):
        raise ct.WinError(ct.get_last_error())
    if not counters.peak:
        raise RuntimeError("Missing peak working set")
    return counters.peak


def run_process(probe, argv, expected, cwd, allocation=False):
    env = os.environ.copy()
    env.pop(ALLOC_ENV, None)
    if allocation:
        env[ALLOC_ENV] = "1"
    args = [*probe.command, *argv]
    start = time.perf_counter_ns()
    with subprocess.Popen(args, cwd=cwd, env=env, stdin=subprocess.DEVNULL,
                          stdout=subprocess.PIPE, stderr=subprocess.PIPE) as process:
        try:
            code = process.wait(timeout=30)
        except subprocess.TimeoutExpired:
            process.kill()
            process.wait()
            raise
        elapsed = (time.perf_counter_ns() - start) / 1e6
        try:
            allocated = check(expected, code, process.stdout.read(), process.stderr.read(), allocation)
        except ValueError as exc:
            raise ValueError(f"{probe.name} {probe.mode} {argv!r}: {exc}") from exc
        if allocation:
            return {"allocated_bytes": allocated}
        return {"elapsed_ms": elapsed, "peak_bytes": peak_working_set(process)}


def verify(probe, cwd):
    for argv, expected in CASES.values():
        run_process(probe, argv, expected, cwd)
        for changed in mutations(argv):
            run_process(probe, changed, 3, cwd)
        if probe.allocations:
            run_process(probe, argv, expected, cwd, True)


def summarize(rows, image_bytes):
    def median(field):
        return statistics.median(r[field] for r in rows if field in r)

    allocation = median("allocated_bytes") if any("allocated_bytes" in r for r in rows) else None
    return median("elapsed_ms"), median("peak_bytes"), allocation, image_bytes
