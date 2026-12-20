"""Prepare all probes outside the timed region. No package manager launches a sample."""
import json
from pathlib import Path
import platform
import re
import shutil
import subprocess
import sys
import tomllib
import xml.etree.ElementTree as ET

from cold import Probe


SOURCE = Path(__file__).resolve().parent
ROOT = SOURCE.parents[1]
GROUPS = ("jit", "aot", "rust", "go", "node", "python")


def tool(name):
    path = shutil.which(name)
    if path is None and name == "go":
        portable = ROOT / "artifacts/cold-start/tools/go/bin/go.exe"
        if portable.is_file():
            return str(portable)
    if path is None:
        raise SystemExit(f"Missing {name} on PATH. Install it or choose a subset with --only.")
    return path


def run(*args, cwd=SOURCE):
    subprocess.run(args, cwd=cwd, check=True)


def version(*args):
    return subprocess.check_output(args, text=True, cwd=SOURCE).strip()


def dotnet_probes(out, groups, versions):
    project = SOURCE / "dotnet" / "Probe.csproj"
    xml = ET.parse(project)
    versions["sdk"] = version(tool("dotnet"), "--version")
    versions[".NET"] = xml.findtext(".//RuntimeFrameworkVersion")
    versions["SuperCli"] = ET.parse(ROOT / "src/SuperCli.Version.props").findtext(".//Version")
    versions.update({r.get("Include"): r.get("Version") for r in xml.iter("PackageReference")})
    entries = {"SuperCli": "SuperCli RunOnceAsync", "SuperCliFull": "SuperCli full",
               "Caf": "ConsoleAppFramework", "Scl": "System.CommandLine", "CliFx": "CliFx"}
    for group, mode in (("jit", ".NET JIT"), ("aot", ".NET Native AOT")):
        if group not in groups:
            continue
        for entry, name in entries.items():
            print(f"Publishing {name} ({mode})", flush=True)
            directory = out / f"{entry}-{group}"
            run(tool("dotnet"), "publish", project, "-c", "Release", "-r", "win-x64",
                "--self-contained", "true", f"-p:Entry={entry}", f"-p:Native={group == 'aot'}",
                "-o", directory, "-v:q")
            image = directory / "Probe.exe"
            yield Probe(name, mode, (str(image),), True, image)


def build(out, groups, versions):
    # Check prerequisites before starting long native builds.
    for group, commands in {"jit": ["dotnet"], "aot": ["dotnet"], "rust": ["rustc", "cargo"],
                            "node": ["node", "npm.cmd"], "go": ["go"]}.items():
        if group in groups:
            for name in commands:
                tool(name)
    if {"jit", "aot"}.intersection(groups):
        yield from dotnet_probes(out, groups, versions)

    if "rust" in groups:
        directory = SOURCE / "rust"
        versions["rustc"] = version(tool("rustc"), "--version")
        lock = tomllib.loads((directory / "Cargo.lock").read_text())
        versions["clap"] = next(p["version"] for p in lock["package"] if p["name"] == "clap")
        run(tool("cargo"), "build", "--release", "--locked", "--target-dir", out / "rust", cwd=directory)
        image = out / "rust/release/probe-clap.exe"
        yield Probe("clap", "Rust native", (str(image),), False, image)

    if "go" in groups:
        directory = SOURCE / "go"
        go = tool("go")
        versions["go"] = version(go, "version")
        versions["Cobra"] = re.search(r"github.com/spf13/cobra (\S+)", (directory / "go.mod").read_text())[1]
        image = out / "probe-cobra.exe"
        run(go, "build", "-mod=readonly", "-trimpath", "-o", image, ".", cwd=directory)
        yield Probe("Cobra", "Go native", (str(image),), True, image)

    if "node" in groups:
        directory = out / "node"
        directory.mkdir()
        for name in ("package.json", "package-lock.json", "probe.cjs"):
            shutil.copyfile(SOURCE / "node" / name, directory / name)
        node = tool("node")
        versions["node"] = version(node, "--version")
        versions["Commander"] = json.loads((directory / "package.json").read_text())["dependencies"]["commander"]
        run(tool("npm.cmd"), "ci", "--ignore-scripts", "--no-audit", "--no-fund",
            "--prefer-offline", cwd=directory)
        yield Probe("Commander", "Node.js", (node, str(directory / "probe.cjs")), False, None)

    if "python" in groups:
        directory = out / "python"
        directory.mkdir()
        requirements = SOURCE / "python/requirements.txt"
        versions["CPython"] = platform.python_version()
        versions["Click"] = re.search(r"click==(\S+)", requirements.read_text())[1]
        run(sys.executable, "-m", "pip", "install", "--disable-pip-version-check", "--target",
            directory, "-r", requirements)
        shutil.copyfile(SOURCE / "python/probe.py", directory / "probe.py")
        # On Windows the venv executable can be a redirector. Measure the interpreter directly.
        python = getattr(sys, "_base_executable", sys.executable)
        yield Probe("Click", "CPython", (python, "-s", str(directory / "probe.py")), False, None)
