"""Deliver an actual CTRL_C_EVENT to a test process in its own Windows console."""

import ctypes
import os
import queue
import subprocess
import sys
import threading


def send_ctrl_c(pid):
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel.FreeConsole()
    if not kernel.AttachConsole(pid):
        raise ctypes.WinError(ctypes.get_last_error())
    try:
        if not kernel.SetConsoleCtrlHandler(None, True):
            raise ctypes.WinError(ctypes.get_last_error())
        attached = (ctypes.c_uint32 * 8)()
        count = kernel.GetConsoleProcessList(attached, len(attached))
        if count != 2 or set(attached[:count]) != {pid, os.getpid()}:
            raise RuntimeError("Expected only the test process and sender in this console")
        if not kernel.GenerateConsoleCtrlEvent(0, 0):
            raise ctypes.WinError(ctypes.get_last_error())
    finally:
        kernel.FreeConsole()


def run_test(expected_ready, command):
    startup = subprocess.STARTUPINFO()
    startup.dwFlags = subprocess.STARTF_USESHOWWINDOW
    startup.wShowWindow = subprocess.SW_HIDE
    with subprocess.Popen(
        command, startupinfo=startup, creationflags=subprocess.CREATE_NEW_CONSOLE,
        stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, encoding="utf-8",
    ) as process:
        try:
            ready = queue.Queue()
            threading.Thread(
                target=lambda: ready.put(process.stdout.readline().rstrip("\r\n")), daemon=True
            ).start()
            line = ready.get(timeout=30)
            if line != expected_ready:
                raise RuntimeError(f"Expected {expected_ready!r}, got {line!r}")
            subprocess.run(
                [sys.executable, __file__, "--send", str(process.pid)], check=True, timeout=10
            )
            stdout, stderr = process.communicate(timeout=30)
            print(f"{line}\n{stdout}stderr={stderr!r}\nexit={process.returncode}")
            return 0 if process.returncode == 130 else 1
        finally:
            if process.poll() is None:
                process.kill()


if __name__ == "__main__":
    if sys.argv[1] == "--send":
        send_ctrl_c(int(sys.argv[2]))
    else:
        sys.exit(run_test(sys.argv[1], sys.argv[2:]))
