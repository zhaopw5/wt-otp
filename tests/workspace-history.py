"""Linux smoke test for real interactive PowerShell and the desktop's worker channel."""

import fcntl
import os
from pathlib import Path
import pty
import select
import struct
import subprocess
import tempfile
import termios
import time


CHECKS = Path(__file__).resolve().parent / "WorkspaceChecks/bin/Release/net10.0/WorkspaceChecks"


def start_worker():
    process = subprocess.Popen(
        [CHECKS, "--coexist"], stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True
    )
    if select.select([process.stdout], [], [], 12)[0] and process.stdout.readline().strip() == "READY":
        return process
    process.kill()
    process.wait()
    raise RuntimeError("The workspace test worker did not start")


def exercise(directory, shell_first):
    history = directory / "data/powershell/PSReadLine/ConsoleHost_history.txt"
    env = dict(os.environ, HOME=str(directory), XDG_DATA_HOME=str(directory / "data"),
               XDG_CONFIG_HOME=str(directory / "config"), TERM="xterm-256color",
               POWERSHELL_TELEMETRY_OPTOUT="1")
    output = bytearray()
    master, slave = pty.openpty()
    fcntl.ioctl(slave, termios.TIOCSWINSZ, struct.pack("HHHH", 35, 140, 0, 0))
    worker = shell = None

    def pump_until(marker, timeout=10):
        deadline = time.monotonic() + timeout
        while marker not in output and time.monotonic() < deadline:
            if not select.select([master], [], [], 0.1)[0]:
                continue
            data = os.read(master, 65536)
            output.extend(data)
            # Reply to cursor position queries like an ordinary terminal.
            if b"\x1b[6n" in data:
                os.write(master, b"\x1b[2;3R" * data.count(b"\x1b[6n"))
        if marker not in output:
            raise RuntimeError("PowerShell did not produce the expected output")

    def execute(stage):
        os.write(master, f"Write-Output ('{stage}' + '-ok')\r".encode())
        pump_until((stage + "-ok").encode())
        assert stage in history.read_text(), "PSReadLine did not persist the test command"

    try:
        if not shell_first:
            worker = start_worker()
        shell = subprocess.Popen(
            ["pwsh", "-NoLogo", "-NoProfile"], env=env, cwd=directory,
            stdin=slave, stdout=slave, stderr=slave, start_new_session=True
        )
        pump_until(b"> ")
        execute("before")
        if shell_first:
            worker = start_worker()
        execute("during")
        assert worker.poll() is None
        result, _ = worker.communicate("check\n", timeout=12)
        assert worker.returncode == 0 and "PASS" in result
        execute("after")
        os.write(master, b"exit\r")
        pump_until(b"exit")
        assert shell.wait(timeout=5) == 0
        assert b"Error reading or writing history" not in output
        assert b"Access to the path" not in output
        print("PASS", "PowerShell first" if shell_first else "workspace first")
    finally:
        for child in (worker, shell):
            if child and child.poll() is None:
                child.kill()
                child.wait()
        os.close(master)
        os.close(slave)


if __name__ == "__main__":
    for order in (True, False):
        with tempfile.TemporaryDirectory(prefix="workspace-history-") as root:
            exercise(Path(root), order)
