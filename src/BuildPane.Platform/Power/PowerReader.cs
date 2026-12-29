using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using BuildPane.Core.Abstractions;

namespace BuildPane.Platform.Power;

public sealed class PowerReader(IProcessRunner processes) : IPowerReader
{
    public async ValueTask<PowerState?> ReadAsync(CancellationToken cancellationToken = default)
    {
        if (OperatingSystem.IsWindows()) return GetSystemPowerStatus(out SystemPowerStatus status) ? Windows(status.AcLine, status.BatteryFlag, status.Percent) : null;
        if (OperatingSystem.IsLinux()) return Linux("/sys/class/power_supply");
        if (!OperatingSystem.IsMacOS()) return null;
        try
        {
            ProcessResult result = await processes.RunAsync(new("pmset", ["-g", "batt"]), TimeSpan.FromSeconds(5), cancellationToken);
            return result.ExitCode == 0 ? MacOS(result.StandardOutput) : null;
        }
        catch (Exception error) when (error is Win32Exception or TimeoutException or IOException) { return null; }
    }

    internal static PowerState? Windows(byte line, byte battery, byte percent)
    {
        const byte NoBattery = 128, Unknown = 255;
        return battery != Unknown && (battery & NoBattery) != 0 || line == Unknown ? null : new(line == 0, percent <= 100 ? percent : null);
    }

    internal static PowerState? MacOS(string output)
    {
        Match percent = Regex.Match(output, @"InternalBattery.*?\b(\d{1,3})%", RegexOptions.Singleline);
        return percent.Success ? new(output.Contains("'Battery Power'", StringComparison.Ordinal), int.Parse(percent.Groups[1].Value, CultureInfo.InvariantCulture)) : null;
    }

    internal static PowerState? Linux(string root)
    {
        bool battery = false, discharging = false, mains = false;
        List<int> percent = [];
        try
        {
            foreach (string supply in Directory.EnumerateDirectories(root))
            {
                string type = Read(supply, "type");
                if (type is "Mains" or "USB") mains |= Read(supply, "online") == "1";
                // Mice and headsets have a battery too, with the scope Device.
                if (type != "Battery" || Read(supply, "scope") == "Device") continue;
                battery = true;
                discharging |= Read(supply, "status") == "Discharging";
                if (int.TryParse(Read(supply, "capacity"), NumberStyles.None, CultureInfo.InvariantCulture, out int value)) percent.Add(value);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
        return battery ? new(discharging && !mains, percent.Count > 0 ? (int)percent.Average() : null) : null;
    }

    private static string Read(string supply, string name)
    {
        try { return File.ReadAllText(Path.Combine(supply, name)).Trim(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return ""; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte AcLine;
        public byte BatteryFlag;
        public byte Percent;
        private readonly byte saver;
        private readonly int remaining;
        private readonly int full;
    }

    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);
}
