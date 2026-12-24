import fcntl, os, pty, select, signal, struct, sys, termios

executable, width, height, *arguments = sys.argv[1:]
pid, master = pty.fork()
if pid == 0:
    fcntl.ioctl(0, termios.TIOCSCTTY, 0)
    os.tcsetpgrp(0, os.getpgrp())
    fcntl.ioctl(0, termios.TIOCSWINSZ, struct.pack("HHHH", int(height), int(width), 0, 0))
    os.execvp(executable, [executable, *arguments])

def resize(value):
    width, height = map(int, value.split(','))
    fcntl.ioctl(master, termios.TIOCSWINSZ, struct.pack("HHHH", height, width, 0, 0))

pending = b""
quit = False
while True:
    ready, _, _ = select.select([sys.stdin, master], [], [], 0 if b"\n" in pending else None)
    if sys.stdin in ready:
        data = os.read(sys.stdin.fileno(), 4096)
        if not data:
            try: os.kill(pid, signal.SIGTERM)
            except ProcessLookupError: pass
            break
        pending += data
    while b"\n" in pending:
        command, pending = pending.split(b"\n", 1)
        if command.startswith(b'q'):
            try: os.kill(pid, signal.SIGTERM)
            except ProcessLookupError: pass
            quit = True
            break
        if command.startswith(b'k'): os.write(master, command[1:])
        if command.startswith(b'r'): resize(command[1:].decode())
    if quit: break
    if master in ready:
        try:
            data = os.read(master, 65536)
            if not data: break
            sys.stdout.buffer.write(data)
            sys.stdout.buffer.flush()
        except OSError: break
try:
    _, status = os.waitpid(pid, 0)
    code = os.waitstatus_to_exitcode(status)
except ChildProcessError: code = 1
os.close(master)
sys.exit(code if code >= 0 else 128 - code)
