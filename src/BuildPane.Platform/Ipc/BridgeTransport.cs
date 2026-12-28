using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace BuildPane.Platform.Ipc;

internal static class BridgeTransport
{
    internal const int Backlog = 128;

    internal static string PipeName(string dataDirectory) =>
        "buildpane-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(dataDirectory)))).ToLowerInvariant()[..32];

    internal static string SocketPath(string runtimeDirectory) => Path.Combine(runtimeDirectory, "bridge.sock");

    internal static string? SocketPathProblem(string runtimeDirectory, bool macOS)
    {
        string path = SocketPath(runtimeDirectory);
        int bytes = Encoding.UTF8.GetByteCount(path);
        int limit = macOS ? 103 : 107;
        if (bytes <= limit) return null;
        string setting = macOS ? "Set BUILDPANE_HOME to a shorter path."
            : "Set BUILDPANE_HOME to a shorter path, or set XDG_RUNTIME_DIR to a short absolute directory when BUILDPANE_HOME is not set.";
        return $"Unix daemon socket path is too long: {path} ({bytes} UTF-8 bytes; limit {limit} bytes, {limit + 1} including the terminating NUL). {setting}";
    }

    internal static bool PipeExists(string dataDirectory)
    {
        if (WaitNamedPipe(@"\\.\pipe\" + PipeName(dataDirectory), 1)) return true;
        int error = Marshal.GetLastPInvokeError();
        return error != 2 && error != 3;
    }

    /// <param name="anyElevation">
    /// On Windows, also connect an elevated process to the daemon of the same user that is not elevated.
    /// </param>
    internal static async Task<Stream> ConnectAsync(string dataDirectory, string runtimeDirectory, CancellationToken cancellationToken, bool anyElevation = false)
    {
        if (OperatingSystem.IsWindows())
        {
            if (anyElevation) return await ConnectSameUserAsync(PipeName(dataDirectory), cancellationToken);
            var pipe = new NamedPipeClientStream(".", PipeName(dataDirectory), PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try { await pipe.ConnectAsync(cancellationToken); return pipe; }
            catch { await pipe.DisposeAsync(); throw; }
        }
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
        string path = SocketPath(runtimeDirectory);
        CheckDirectory(runtimeDirectory);
        CheckSocket(runtimeDirectory);
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch { socket.Dispose(); throw; }
    }

    /// <summary>
    /// <see cref="PipeOptions.CurrentUserOnly"/> compares the pipe's owner with the default owner of this process. In an
    /// elevated process, such as an administrator's SSH session, that is the Administrators group instead of the user.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal static async Task<Stream> ConnectSameUserAsync(string name, CancellationToken cancellationToken)
    {
        // Nothing is sent before the check, and an impostor must not be able to act as this user either.
        var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        try
        {
            await pipe.ConnectAsync(cancellationToken);
            using WindowsIdentity current = WindowsIdentity.GetCurrent();
            IdentityReference? owner = pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier));
            if (owner is null || !owner.Equals(current.User) && !owner.Equals(current.Owner))
                throw new UnauthorizedAccessException("The daemon belongs to another user.");
            return pipe;
        }
        catch { await pipe.DisposeAsync(); throw; }
    }

    internal static async Task<Stream> AcceptAsync(string dataDirectory, string runtimeDirectory, CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows())
        {
            var pipe = new NamedPipeServerStream(PipeName(dataDirectory), PipeDirection.InOut, 9,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try { await pipe.WaitForConnectionAsync(cancellationToken); return pipe; }
            catch { await pipe.DisposeAsync(); throw; }
        }
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
        throw new InvalidOperationException("Use a listener for Unix sockets.");
    }

    internal static Socket Listen(string runtimeDirectory)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (!Directory.Exists(runtimeDirectory))
            Directory.CreateDirectory(runtimeDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        CheckDirectory(runtimeDirectory);
        string path = SocketPath(runtimeDirectory);
        if (File.Exists(path) || Directory.Exists(path))
            throw new IOException("A bridge endpoint already exists. Only the supervision lock holder may remove it.");
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            socket.Bind(new UnixDomainSocketEndPoint(path));
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            socket.Listen(Backlog);
            return socket;
        }
        catch { socket.Dispose(); throw; }
    }

    internal static void RemoveSocket(string runtimeDirectory)
    {
        string path = SocketPath(runtimeDirectory);
        if (File.Exists(path)) File.Delete(path);
    }

    internal static void RemoveStaleSocket(string runtimeDirectory)
    {
        CheckDirectory(runtimeDirectory);
        string path = SocketPath(runtimeDirectory);
        if (!File.Exists(path)) return;
        if (GetStat(path, true) is not { } stat || (stat.Mode & 0xf000) != 0xc000 || stat.Uid != GetEuid())
            throw new IOException("The bridge endpoint is not a socket owned by the current user.");
        if ((stat.Mode & 0x3f) != 0) throw new UnauthorizedAccessException("The bridge socket must be private.");
        File.Delete(path);
    }

    internal static void CheckSocket(string runtimeDirectory)
    {
        string path = SocketPath(runtimeDirectory);
        if (!File.Exists(path)) throw new FileNotFoundException("No daemon socket is listening.", path);
        if (GetStat(path, true) is not { } stat || (stat.Mode & 0xf000) != 0xc000 || stat.Uid != GetEuid() ||
            (stat.Mode & 0x3f) != 0)
            throw new UnauthorizedAccessException("The bridge socket must be private and owned by the current user.");
    }

    internal static void CheckDirectory(string path)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;
        if (!Directory.Exists(path)) throw new DirectoryNotFoundException(path);
        var info = new DirectoryInfo(path);
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0) throw new UnauthorizedAccessException("The bridge directory must not be a link.");
        if ((info.UnixFileMode & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) != 0)
            throw new UnauthorizedAccessException("The bridge directory must be private.");
        if (GetStat(path, false) is not { } stat || stat.Uid != GetEuid())
            throw new UnauthorizedAccessException("The bridge directory belongs to another user.");
    }

    private static (uint Mode, uint Uid)? GetStat(string path, bool link)
    {
        if (OperatingSystem.IsMacOS())
        {
            var stat = new MacStat();
            bool intel = RuntimeInformation.ProcessArchitecture == Architecture.X64;
            int result = intel ? (link ? LStatMacIntel(path, ref stat) : StatMacIntel(path, ref stat))
                : (link ? LStatMac(path, ref stat) : StatMac(path, ref stat));
            return result == 0 ? (stat.Mode, stat.Uid) : null;
        }
        var linux = new LinuxStat();
        return StatxLinux(-100, path, link ? 0x100 : 0, 0x0b, out linux) == 0 ? (linux.Mode, linux.Uid) : null;
    }

    [DllImport("libc", EntryPoint = "geteuid", SetLastError = true)] internal static extern uint GetEuid();
    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int StatxLinux(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, out LinuxStat stat);
    [DllImport("libc", EntryPoint = "stat", SetLastError = true)]
    private static extern int StatMac([MarshalAs(UnmanagedType.LPUTF8Str)] string path, ref MacStat stat);
    [DllImport("libc", EntryPoint = "lstat", SetLastError = true)]
    private static extern int LStatMac([MarshalAs(UnmanagedType.LPUTF8Str)] string path, ref MacStat stat);
    [DllImport("libc", EntryPoint = "stat$INODE64", SetLastError = true)]
    private static extern int StatMacIntel([MarshalAs(UnmanagedType.LPUTF8Str)] string path, ref MacStat stat);
    [DllImport("libc", EntryPoint = "lstat$INODE64", SetLastError = true)]
    private static extern int LStatMacIntel([MarshalAs(UnmanagedType.LPUTF8Str)] string path, ref MacStat stat);
    [DllImport("kernel32.dll", EntryPoint = "WaitNamedPipeW", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WaitNamedPipe(string name, int timeout);

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxStat
    {
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(20)] public uint Uid;
    }

    [StructLayout(LayoutKind.Sequential, Size = 144)]
    private struct MacStat
    {
        public int Device;
        public ushort Mode, NumberOfLinks;
        public ulong Inode;
        public uint Uid, Gid;
        public int Rdev;
        public long Atime, AtimeNsec, Mtime, MtimeNsec, Ctime, CtimeNsec, Birthtime, BirthtimeNsec;
        public long Size, Blocks;
        public int BlockSize;
        public uint Flags, Gen, Lspare;
        public long Qspare1, Qspare2;
    }
}
