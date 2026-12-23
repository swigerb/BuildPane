using System.Globalization;

string? scenario = Environment.GetEnvironmentVariable("FAKE_LISTENER_SCENARIO");
string? stateDirectory = Environment.GetEnvironmentVariable("FAKE_LISTENER_STATE");
string job = Environment.GetEnvironmentVariable("FAKE_LISTENER_JOB") ?? "build";
string? finishFile = Environment.GetEnvironmentVariable("FAKE_LISTENER_FINISH_FILE");
string? startFile = Environment.GetEnvironmentVariable("FAKE_LISTENER_START_FILE");
int? exitOverride = null;
bool hold = false;

if (args.Length == 0 || args[0] != "run")
{
    Console.Error.WriteLine("Usage: BuildPane.FakeListener run [--scenario idle|success|failure|cancelled|crash|retry|update|registration-lost|ephemeral|drain|reconnect] [--job name] [--state-directory path] [--hold] [--start-file path] [--finish-file path] [--exit-code code]");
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
if (scenario is not ("idle" or "success" or "failure" or "cancelled" or "crash" or "retry" or "update" or "registration-lost" or "ephemeral" or "drain" or "reconnect"))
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
        File.WriteAllText(Path.Combine(stateDirectory, name), Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
    }
}

void Emit(string message, bool timestamp = true)
{
    Console.WriteLine(timestamp ? $"{DateTime.UtcNow.ToString("u", CultureInfo.InvariantCulture)}: {message}" : message);
    Console.Out.Flush();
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
Emit("Listening for Jobs");
Mark("listening");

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
        Emit("Runner connect error: Simulated connection failure. Retrying until reconnected.");
        Mark("connection-lost");
        Emit("Runner reconnected");
        Mark("reconnected");
        Emit("Listening for Jobs");
        await Task.Delay(Timeout.Infinite, stopping.Token);
    }

    if (scenario == "registration-lost")
    {
        Emit("The runner no longer exists on the server. Cleaning up local configuration.");
        Mark("registration-lost");
        return exitOverride ?? 1;
    }

    if (scenario == "update")
    {
        Emit("Runner update is available.", timestamp: false);
        Emit("Runner will exit shortly for update, should be back online within 10 seconds.", timestamp: false);
        Mark("update");
        return exitOverride ?? 3;
    }

    Emit($"Running job: {job}");
    Mark("started");
    started = true;

    if (hold && finishFile is null || scenario == "drain" && finishFile is null)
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
        return exitOverride ?? 0;
    }

    Complete(scenario == "failure" ? "Failed" : "Succeeded");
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
