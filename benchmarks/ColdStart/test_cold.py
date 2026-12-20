import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

from cold import CASES, Probe, check, mutations, run_process, summarize
from run import sample


class ColdStartTests(unittest.TestCase):
    def test_contract_checks_every_value_and_flag(self):
        self.assertEqual(list(CASES), ["simple", "complex"])
        for case, (argv, expected) in CASES.items():
            cases = list(mutations(argv))
            self.assertEqual(len(cases), 1 if case == "simple" else 10)
            self.assertEqual(len({tuple(args) for args in cases}), len(cases))
            self.assertNotIn(argv, cases)
            self.assertIn(expected, (5, 7))
            self.assertIn("hello world" if case == "simple" else "input file.csv", argv)

    def test_fail_closed(self):
        check(5, 5, b"", b"", False)
        self.assertEqual(check(7, 7, b"0\n", b"", True), 0)
        for code, out, err, alloc in [(3, b"", b"", False), (5, b"x", b"", False),
                                      (5, b"", b"x", False), (5, b"", b"", True),
                                      (5, b"12\n34", b"", True), (5, b"-1", b"", True)]:
            with self.subTest(out=out, code=code), self.assertRaises(ValueError):
                check(5, code, out, err, alloc)

    @unittest.skipUnless(sys.platform == "win32", "Windows working set")
    def test_arguments_and_allocation_are_separate_new_processes(self):
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "example script.py"
            path.write_text(
                "import os,sys\n"
                "assert sys.argv[1:] == ['probe','run','--text','hello world']\n"
                "with open('calls', 'a') as f: print(os.getpid(), file=f)\n"
                "if os.getenv('SUPERCLI_BENCH_ALLOC') == '1': print(1234)\n"
                "sys.exit(5)\n")
            target = Probe("fixture", "test", (sys.executable, str(path)), True, None)
            normal = run_process(target, *CASES["simple"], Path(tmp))
            allocation = run_process(target, *CASES["simple"], Path(tmp), True)
            self.assertGreater(normal["elapsed_ms"], 0)
            self.assertGreater(normal["peak_bytes"], 0)
            self.assertNotIn("allocated_bytes", normal)
            self.assertEqual(allocation, {"allocated_bytes": 1234})
            self.assertEqual(len((Path(tmp) / "calls").read_text().splitlines()), 2)

    def test_medians_exclude_diagnostics_and_preserve_unavailable(self):
        rows = [dict(elapsed_ms=5, peak_bytes=100), dict(elapsed_ms=2, peak_bytes=300)]
        self.assertEqual(summarize(rows, 123), (3.5, 200, None, 123))
        rows += [dict(allocated_bytes=0), dict(allocated_bytes=64)]
        self.assertEqual(summarize(rows, None), (3.5, 200, 32, None))

    def test_each_round_launches_each_case_once_and_separates_allocations(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            exe = root / "app.exe"
            exe.write_bytes(b"fixture")
            native = Probe("native", "aot", (str(exe),), True, exe)
            script = Probe("script", "python", ("python", "app.py"), False, None)
            launches = []

            def record(probe, argv, expected, cwd, allocation):
                launches.append((probe, argv, expected, allocation))
                if allocation:
                    return {"allocated_bytes": 0}
                return {"elapsed_ms": 1, "peak_bytes": 1024}

            with patch("run.run_process", side_effect=record):
                values = sample([native, script], root, rounds=3, allocation_rounds=2, seed=42)
            expected = [(p, *case, False) for case in CASES.values() for p in (native, script)]
            for offset in (0, 4, 8):
                self.assertCountEqual(launches[offset:offset+4], expected)
            self.assertCountEqual(launches[12:], [(native, *case, True) for case in CASES.values()] * 2)
            for case in CASES:
                self.assertEqual(values[case, native], (1, 1024, 0, 7))
                self.assertEqual(values[case, script], (1, 1024, None, None))


if __name__ == "__main__":
    unittest.main()
