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

while True:
    ready, _, _ = select.select([sys.stdin, master], [], [])
    if sys.stdin in ready:
        command = sys.stdin.readline()
        if not command or command.startswith('q'):
            try: os.kill(pid, signal.SIGTERM)
            except ProcessLookupError: pass
            break
        if command.startswith('k'): os.write(master, command[1:-1].encode())
        if command.startswith('r'): resize(command[1:-1])
    if master in ready:
        try:
            data = os.read(master, 65536)
            if data:
                sys.stdout.buffer.write(data)
                sys.stdout.buffer.flush()
        except OSError: break
try:
    _, status = os.waitpid(pid, 0)
    code = os.waitstatus_to_exitcode(status)
except ChildProcessError: code = 1
os.close(master)
sys.exit(code if code >= 0 else 128 - code)
