using System.ComponentModel;
using BuildPane.Core.Processes;
using BuildPane.Runner.Processes;

namespace BuildPane.Tests.Runner;

public sealed class ProgramPathTests
{
    [Fact]
    public void Windows_looks_in_the_system_folder_and_then_in_absolute_folders()
    {
        List<string> asked = [];
        string? Find(string program, string path, string found) =>
            ProgramPath.Find(program, true, path, @"C:\Windows\System32", file => { asked.Add(file); return file == found; });

        Assert.Equal(@"D:\Tools\gh.exe", Find("gh", @".;;tools;\rooted;C:tools;""C:\Program Files\x"";D:\Tools\", @"D:\Tools\gh.exe"));
        Assert.Equal([@"C:\Windows\System32\gh.exe", @"C:\Program Files\x\gh.exe", @"D:\Tools\gh.exe"], asked);
        Assert.Equal(@"C:\Windows\System32\reg.exe", Find("reg.exe", "", @"C:\Windows\System32\reg.exe"));
        Assert.Null(Find("gh", @"C:\a", ""));
        Assert.Equal(@"C:\x\Runner.Listener.exe", Find(@"C:\x\Runner.Listener.exe", "", ""));
    }

    [Fact]
    public void Unix_uses_only_absolute_folders()
    {
        List<string> asked = [];
        Assert.Equal("/usr/bin/gh", ProgramPath.Find("gh", false, ".::bin:/opt/x:/usr/bin", null, file => { asked.Add(file); return file == "/usr/bin/gh"; }));
        Assert.Equal(["/opt/x/gh", "/usr/bin/gh"], asked);
    }

    [Fact]
    public async Task Programs_started_by_name_come_from_the_path()
    {
        string name = "buildpane-test-" + Guid.NewGuid().ToString("N");
        string file = Path.Combine(Environment.CurrentDirectory, OperatingSystem.IsWindows() ? name + ".exe" : name);
        if (OperatingSystem.IsWindows()) File.Copy(Path.Combine(Environment.SystemDirectory, "whoami.exe"), file);
        else
        {
            await File.WriteAllTextAsync(file, "#!/bin/sh\nexit 0\n", TestContext.Current.CancellationToken);
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        try
        {
            Win32Exception error = await Assert.ThrowsAsync<Win32Exception>(() => new ProcessRunner().RunAsync(new(name, []), TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            Assert.Contains(name, error.Message, StringComparison.Ordinal);
        }
        finally { File.Delete(file); }
    }
}
