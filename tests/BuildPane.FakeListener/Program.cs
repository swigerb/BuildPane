using System.Diagnostics;
using System.Globalization;

string? scenario = Environment.GetEnvironmentVariable("FAKE_LISTENER_SCENARIO");
string? stateDirectory = Environment.GetEnvironmentVariable("FAKE_LISTENER_STATE");
string job = Environment.GetEnvironmentVariable("FAKE_LISTENER_JOB") ?? "build";
string? finishFile = Environment.GetEnvironmentVariable("FAKE_LISTENER_FINISH_FILE");
string? startFile = Environment.GetEnvironmentVariable("FAKE_LISTENER_START_FILE");
int? exitOverride = null;
bool hold = false;
bool secondJob = false;
string? secondFile = Environment.GetEnvironmentVariable("FAKE_LISTENER_SECOND_FILE");
hold = Environment.GetEnvironmentVariable("FAKE_LISTENER_HOLD") == "1";
if (int.TryParse(Environment.GetEnvironmentVariable("FAKE_LISTENER_EXIT_CODE"), CultureInfo.InvariantCulture, out int environmentExit)) exitOverride = environmentExit;

if (args is ["--terminal"])
{
    Console.WriteLine("TERMINAL READY");
    Console.Out.Flush();
    while (true)
    {
        ConsoleKeyInfo key = Console.ReadKey(true);
        int width = Console.WindowWidth, height = Console.WindowHeight;
        if (!OperatingSystem.IsWindows())
        {
            var start = new ProcessStartInfo("stty") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add("size");
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start stty.");
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            if (process.ExitCode != 0) throw new InvalidOperationException($"stty size exited {process.ExitCode}: {await error}");
            string[] dimensions = (await output).Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (dimensions.Length != 2 || !int.TryParse(dimensions[0], CultureInfo.InvariantCulture, out height) ||
                !int.TryParse(dimensions[1], CultureInfo.InvariantCulture, out width)) throw new InvalidOperationException("Invalid stty size output.");
        }
        Console.WriteLine($"KEY:{key.KeyChar}:{width}x{height}");
        Console.Out.Flush();
        if (key.KeyChar == 'q') return 0;
    }

}

if (args.Length == 0 || args[0] != "run")
{
    Console.Error.WriteLine("Usage: BuildPane.FakeListener run [--scenario idle|success|failure|cancelled|crash|retry|update|registration-lost|registration-create-failed|ephemeral|drain|reconnect] [--job name] [--state-directory path] [--hold] [--start-file path] [--finish-file path] [--second-file path] [--exit-code code]");
    return 64;
}

for (int index = 1; index < args.Length; index++)
{
    string argument = args[index];
    if (argument == "--hold")
    {
        hold = true;
        continue;
    }
    if (argument == "--second-job") { secondJob = true; continue; }

    if (index + 1 == args.Length)
    {
        Console.Error.WriteLine($"Missing value for {argument}");
        return 64;
    }

    string value = args[++index];
    switch (argument)
    {
        case "--scenario": scenario = value; break;
        case "--job": job = value; break;
        case "--state-directory": stateDirectory = value; break;
        case "--start-file": startFile = value; break;
        case "--finish-file": finishFile = value; break;
        case "--second-file": secondFile = value; break;
        case "--exit-code":
            if (!int.TryParse(value, CultureInfo.InvariantCulture, out int parsed))
            {
                Console.Error.WriteLine($"Invalid exit code: {value}");
                return 64;
            }
            exitOverride = parsed;
            break;
        default:
            Console.Error.WriteLine($"Unknown option: {argument}");
            return 64;
    }
}

scenario ??= "idle";
if (scenario is not ("idle" or "success" or "failure" or "cancelled" or "crash" or "retry" or "update" or "registration-lost" or "registration-create-failed" or "ephemeral" or "drain" or "reconnect"))
{
    Console.Error.WriteLine($"Unknown scenario: {scenario}");
    return 64;
}

if (stateDirectory is not null)
{
    Directory.CreateDirectory(stateDirectory);
}

using var stopping = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stopping.Cancel();
};

void Mark(string name)
{
    if (stateDirectory is not null)
    {
        using var file = new FileStream(Path.Combine(stateDirectory, name), FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        byte[] value = System.Text.Encoding.UTF8.GetBytes(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        file.Write(value);
        file.SetLength(value.Length);
    }
}

void Emit(string message, bool timestamp = true, bool error = false)
{
    TextWriter writer = error ? Console.Error : Console.Out;
    writer.WriteLine(timestamp ? $"{DateTime.UtcNow.ToString("u", CultureInfo.InvariantCulture)}: {message}" : message);
    writer.Flush();
}

async Task WaitForFileAsync(string path)
{
    while (!File.Exists(path))
    {
        await Task.Delay(25, stopping.Token);
    }
}

void Complete(string result)
{
    Emit($"Job {job} completed with result: {result}");
    Mark("completed");
}

Emit("Current runner version: '2.339.1'", timestamp: false);
Mark("pid-" + Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
if (scenario != "registration-create-failed")
{
    Emit("Listening for Jobs");
    Mark("listening");
}

bool started = false;
try
{
    if (startFile is not null)
    {
        await WaitForFileAsync(startFile);
    }

    if (scenario == "idle")
    {
        await Task.Delay(Timeout.Infinite, stopping.Token);
    }

    if (scenario == "reconnect")
    {
        Emit("Runner connect error: Simulated connection failure. Retrying until reconnected.", error: true);
        Mark("connection-lost");
        Emit("Runner reconnected.");
        Mark("reconnected");
        await Task.Delay(Timeout.Infinite, stopping.Token);
    }

    if (scenario == "registration-lost")
    {
        Emit("The runner no longer exists on the server. Cleaning up local configuration.", timestamp: false, error: true);
        Mark("registration-lost");
        return exitOverride ?? 0;
    }

    if (scenario == "registration-create-failed")
    {
        Emit("Failed to create a session. The runner registration has been deleted from the server, please re-configure.", timestamp: false, error: true);
        Mark("registration-lost");
        return exitOverride ?? 1;
    }

    if (scenario == "update")
    {
        Emit("Runner update in progress, do not shutdown runner.", timestamp: false);
        Emit("Downloading 2.340.0 runner", timestamp: false);
        Emit("Runner will exit shortly for update, should be back online within 10 seconds.", timestamp: false);
        Mark("update");
        return exitOverride ?? 3;
    }

    Emit($"Running job: {job}");
    Mark("started");
    started = true;

    if ((hold || scenario == "drain") && finishFile is null)
    {
        await Task.Delay(Timeout.Infinite, stopping.Token);
    }
    if (finishFile is not null)
    {
        await WaitForFileAsync(finishFile);
    }

    if (scenario == "crash")
    {
        Emit("Simulated listener crash.");
        Mark("crashed");
        return exitOverride ?? 42;
    }

    if (scenario == "retry")
    {
        Emit("Simulated retryable listener failure.");
        Mark("retry");
        return exitOverride ?? 2;
    }

    if (scenario == "cancelled")
    {
        Complete("Canceled");
    }
    else Complete(scenario == "failure" ? "Failed" : "Succeeded");
    if (scenario == "ephemeral") return exitOverride ?? 0;
    if (secondJob || secondFile is not null)
    {
        if (secondFile is not null) await WaitForFileAsync(secondFile);
        job += " second";
        Emit($"Running job: {job}");
        Mark("second-started");
        await Task.Delay(Timeout.Infinite, stopping.Token);
    }
    await Task.Delay(Timeout.Infinite, stopping.Token);
    return exitOverride ?? 0;
}
catch (OperationCanceledException) when (stopping.IsCancellationRequested)
{
    if (started)
    {
        Complete("Canceled");
    }
    Mark("interrupted");
    return exitOverride ?? 0;
}
