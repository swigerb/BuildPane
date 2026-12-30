using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using Microsoft.Win32.SafeHandles;

namespace BuildPane.Platform.Processes;

/// <summary>
/// Windows: a priority class and a job object with a CPU rate, both of which children inherit. Linux: a nice value, and a
/// systemd scope for the limit, whose weight also makes a low priority count against programs outside of BuildPane's own
/// control group. macOS: a nice value.
/// </summary>
public sealed class ProcessLimiter(IProcessRunner processes) : IProcessLimiter, IDisposable
{
    private const string NoMacLimit = "macOS cannot limit processor time. settings.jobs.priority works.";
    private const string NoSystemd = "a processor limit needs Linux with systemd and version 2 of control groups. settings.jobs.priority works.";
    private readonly object gate = new();
    private readonly Dictionary<Guid, SafeFileHandle> objects = [];
    private readonly Dictionary<Guid, (string Unit, string Before)> scopes = [];

    public string? Check(JobLimitSettings limits) => !limits.HasCpuLimit || OperatingSystem.IsWindows() ? null
        : OperatingSystem.IsMacOS() ? NoMacLimit : HasSystemd() ? null : NoSystemd;

    public async Task<string?> LimitAsync(Guid job, IReadOnlyList<ProcessUsage> tree, JobLimitSettings limits, CancellationToken cancellationToken = default)
    {
        if (tree.Count == 0) return null;
        if (OperatingSystem.IsWindows()) return Windows(job, tree, limits);
        string? problem = limits.HasPriority ? Nice(tree, limits.Priority == JobPriority.Lowest ? 19 : 10) : null;
        if (Check(limits) is { } impossible) return impossible;
        if (!OperatingSystem.IsLinux() || !HasSystemd()) return problem;
        string? scope = await ScopeAsync(job, tree, limits, cancellationToken);
        // The nice value alone is less, but it is still a lower priority.
        return problem ?? (limits.HasCpuLimit ? scope : null);
    }

    public void Release(Guid job)
    {
        lock (gate)
        {
            scopes.Remove(job);
            // What still runs keeps its limit without the handle.
            if (objects.Remove(job, out SafeFileHandle? handle)) handle.Dispose();
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            foreach (SafeFileHandle handle in objects.Values) handle.Dispose();
            objects.Clear();
        }
    }

    private static string? Nice(IReadOnlyList<ProcessUsage> tree, int value)
    {
        const int noSuchProcess = 3;
        string? problem = null;
        for (int index = 0; index < tree.Count; index++)
        {
            foreach (int id in Threads(tree[index].Id))
            {
                if (SetPriority(0, id, value) == 0 || index > 0 || Marshal.GetLastPInvokeError() is var error && error == noSuchProcess) continue;
                problem = "the priority could not be changed: " + new Win32Exception(error).Message;
            }
        }
        return problem;
    }

    /// <summary>On Linux each thread has a priority of its own, and a child gets that of the thread that starts it.</summary>
    private static int[] Threads(int process)
    {
        if (!OperatingSystem.IsLinux()) return [process];
        try { return [.. Directory.EnumerateDirectories($"/proc/{process}/task").Select(path => int.Parse(Path.GetFileName(path), CultureInfo.InvariantCulture))]; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return []; }
    }

    private static bool HasSystemd() => OperatingSystem.IsLinux() && Directory.Exists("/run/systemd/system") && File.Exists("/sys/fs/cgroup/cgroup.controllers");

    private async Task<string?> ScopeAsync(Guid job, IReadOnlyList<ProcessUsage> tree, JobLimitSettings limits, CancellationToken cancellationToken)
    {
        (string Unit, string Before) scope;
        bool known;
        lock (gate) known = scopes.TryGetValue(job, out scope);
        if (!known)
        {
            if (Group(tree[0].Id) is not { } before) return null;
            scope = ("buildpane-job-" + job.ToString("N") + ".scope", before);
            if (await CallAsync(ScopeArguments(scope.Unit, tree[0].Id, limits, Environment.ProcessorCount, Service(before, Environment.UserName == "root")), cancellationToken) is { } refused) return "systemd refused the limit: " + refused;
            lock (gate) scopes[job] = scope;
            // systemd answers before it has moved the process, and until then it takes no others.
            for (int attempt = 0; Group(tree[0].Id) is { } now && !now.EndsWith("/" + scope.Unit, StringComparison.Ordinal); attempt++)
            {
                if (attempt == 40) return "systemd did not apply the limit.";
                await Task.Delay(50, cancellationToken);
            }
        }
        // Moving the first process does not move those that it had already started. One that is elsewhere by now is there on purpose.
        string[] left = [.. tree.Skip(1).Where(process => Group(process.Id) == scope.Before).Select(process => process.Id.ToString(CultureInfo.InvariantCulture))];
        if (left.Length > 0 && await CallAsync(["AttachProcessesToUnit", "ssau", scope.Unit, "", left.Length.ToString(CultureInfo.InvariantCulture), .. left], cancellationToken) is { } kept
            && left.Any(id => Group(int.Parse(id, CultureInfo.InvariantCulture)) == scope.Before)) return "a program that had already started is not limited: " + kept;
        // systemd does not say when it may not limit processor time.
        return !limits.HasCpuLimit || Group(tree[0].Id) is not { } group || File.Exists($"/sys/fs/cgroup{group}/cpu.max") ? null
            : "systemd does not let your account limit processor time. Add Delegate=cpu to user@.service.";
    }

    /// <summary>The service that a control group belongs to, when the systemd that is asked for the scope runs it.</summary>
    internal static string? Service(string group, bool system)
    {
        string name = group[(group.LastIndexOf('/') + 1)..];
        return name.EndsWith(".service", StringComparison.Ordinal) && !name.StartsWith("user@", StringComparison.Ordinal) && group.Contains("/user@", StringComparison.Ordinal) != system ? name : null;
    }

    /// <summary>Starts a scope around a process that already runs, which no command of systemd's does.</summary>
    internal static string[] ScopeArguments(string unit, int process, JobLimitSettings limits, int processors, string? service = null)
    {
        List<string> properties = ["PIDs", "au", "1", process.ToString(CultureInfo.InvariantCulture), "Description", "s", "BuildPane job", "CollectMode", "s", "inactive-or-failed",
            // systemd moves more processes only into units like this.
            "Delegate", "b", "true"];
        int count = 4;
        if (limits.HasCpuLimit)
        {
            count++;
            // Microseconds of one processor in each second.
            properties.AddRange(["CPUQuotaPerSecUSec", "t", (limits.CpuPercent!.Value * 10_000L * processors).ToString(CultureInfo.InvariantCulture)]);
        }
        if (limits.HasPriority)
        {
            count++;
            // 100 is what every other group has.
            properties.AddRange(["CPUWeight", "t", limits.Priority == JobPriority.Lowest ? "1" : "20"]);
        }
        if (service is not null)
        {
            count += 2;
            // The job must not outlive BuildPane after a crash, as systemd then starts it again. The order is for the
            // other case: when the service is asked to stop, it waits for the job, and the scope goes after it.
            properties.AddRange(["BindsTo", "as", "1", service, "Before", "as", "1", service]);
        }
        return ["StartTransientUnit", "ssa(sv)a(sa(sv))", unit, "fail", count.ToString(CultureInfo.InvariantCulture), .. properties, "0"];
    }

    private async Task<string?> CallAsync(string[] arguments, CancellationToken cancellationToken)
    {
        try
        {
            ProcessResult result = await processes.RunAsync(new("busctl", [Environment.UserName == "root" ? "--system" : "--user", "call", "org.freedesktop.systemd1", "/org/freedesktop/systemd1",
                "org.freedesktop.systemd1.Manager", .. arguments]), TimeSpan.FromSeconds(5), cancellationToken);
            return result.ExitCode == 0 ? null : result.StandardError.Trim() is { Length: > 0 } error ? error : "busctl ended with " + result.ExitCode;
        }
        catch (Exception error) when (error is Win32Exception or TimeoutException or IOException) { return error.Message; }
    }

    /// <summary>The path of the control group of a process, or null once it ended.</summary>
    private static string? Group(int process)
    {
        try { return File.ReadLines($"/proc/{process}/cgroup").FirstOrDefault(line => line.StartsWith("0::", StringComparison.Ordinal))?[3..]; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private string? Windows(Guid job, IReadOnlyList<ProcessUsage> tree, JobLimitSettings limits)
    {
        string? problem = null;
        SafeFileHandle? handle = null;
        if (limits.HasCpuLimit)
        {
            lock (gate)
            {
                if (!objects.TryGetValue(job, out handle))
                {
                    handle = CreateJobObject(0, null);
                    // Hundredths of a percent of all processors, as a hard cap.
                    var rate = new CpuRate { Flags = 1 | 4, Rate = (uint)limits.CpuPercent!.Value * 100 };
                    if (handle.IsInvalid || !SetInformationJobObject(handle, 15, ref rate, Marshal.SizeOf<CpuRate>()))
                    {
                        problem = "Windows refused the processor limit: " + new Win32Exception(Marshal.GetLastPInvokeError()).Message;
                        handle.Dispose();
                        handle = null;
                    }
                    else objects[job] = handle;
                }
            }
        }
        for (int index = 0; index < tree.Count; index++)
        {
            try
            {
                using Process process = Process.GetProcessById(tree[index].Id);
                // An open handle keeps the id from being used again, and the time tells whether that happened before.
                _ = process.SafeHandle;
                if (process.StartTime.ToFileTimeUtc() != tree[index].Started) continue;
                if (handle is not null && !(IsProcessInJob(process.SafeHandle, handle, out bool inside) && inside) && !AssignProcessToJobObject(handle, process.SafeHandle) && index == 0)
                    problem = "Windows refused the processor limit: " + new Win32Exception(Marshal.GetLastPInvokeError()).Message;
                if (limits.HasPriority) process.PriorityClass = limits.Priority == JobPriority.Lowest ? ProcessPriorityClass.Idle : ProcessPriorityClass.BelowNormal;
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException) { }
            catch (Win32Exception error) { if (index == 0) problem ??= "the priority could not be changed: " + error.Message; }
        }
        return problem;
    }

    /// <summary>For tests, on Windows: whether the job object holds a process.</summary>
    internal bool Includes(Guid job, int process)
    {
        using Process found = Process.GetProcessById(process);
        lock (gate) return IsProcessInJob(found.SafeHandle, objects[job], out bool inside) && inside;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CpuRate
    {
        internal uint Flags;
        internal uint Rate;
    }

    [DllImport("libc", EntryPoint = "setpriority", SetLastError = true)]
    private static extern int SetPriority(int which, int id, int value);
    [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObject(nint attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref CpuRate information, int length);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsProcessInJob(SafeProcessHandle process, SafeFileHandle job, [MarshalAs(UnmanagedType.Bool)] out bool inside);
}
