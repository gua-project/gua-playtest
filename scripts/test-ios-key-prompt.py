"""Exercise the production macOS key prompt with terminal echo initially enabled."""
import os
import pty
import secrets
import select
import signal
import sys
import termios
import time

key = secrets.token_hex(32).encode()
pid, tty = pty.fork()
if pid == 0:
    mode = termios.tcgetattr(0)
    mode[3] |= termios.ECHO
    termios.tcsetattr(0, termios.TCSANOW, mode)
    os.execvp(sys.argv[1], sys.argv[1:])

output = bytearray()
sent = False
deadline = time.monotonic() + 30
try:
    while time.monotonic() < deadline:
        if not select.select([tty], [], [], 0.25)[0]:
            continue
        try:
            chunk = os.read(tty, 4096)
        except OSError:
            break
        if not chunk:
            break
        output.extend(chunk)
        if not sent and "共有キー (非表示): ".encode() in output:
            echo_during_prompt = bool(termios.tcgetattr(tty)[3] & termios.ECHO)
            os.write(tty, key + b"\n")
            sent = True
    else:
        raise AssertionError("key prompt timed out")
    _, status = os.waitpid(pid, 0)
    pid = None
    if not sent or status or echo_during_prompt or key in output:
        raise AssertionError("the key prompt must disable terminal echo and accept the hidden key")
finally:
    os.close(tty)
    if pid is not None:
        try:
            os.kill(pid, signal.SIGKILL)
        except ProcessLookupError:
            pass
        os.waitpid(pid, 0)
