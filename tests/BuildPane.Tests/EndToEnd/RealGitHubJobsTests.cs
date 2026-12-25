using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BuildPane.Tests.Integration;

namespace BuildPane.Tests.EndToEnd;

public sealed class RealGitHubJobsTests
{
    private const string Prefix = "bpe2e-";
    private const string Masked = "e2e-masked-value";
    private const string Visible = "e2e-visible-value";
    private static readonly string[] ScenarioSteps = ["Print a masked value", "Work long enough to watch", "Fail on purpose", "Wait to be cancelled", "Finish"];
    private static readonly string[] JobProperties = ["currentJob", "lastJob"];
    private static readonly string[] Scenarios = ["pass", "fail", "cancel"];
    private static readonly string[] ApiCollections = ["runners", "workflow_runs", "jobs"];
    private static readonly string[] Credentials = ["GH_TOKEN", "GITHUB_TOKEN", "GH_HOST", "BUILDPANE_E2E_TOKEN"];

    [Theory]
    [InlineData("bpe2e-1799996399-abc", "offline", false, true)]
    [InlineData("bpe2e-1799996399-abc-e", "offline", false, true)]
    [InlineData("bpe2e-1799996400-abc", "offline", false, false)]
    [InlineData("bpe2e-1800000000-abc", "offline", false, false)]
    [InlineData("bpe2e-1799996399-abc", "online", false, false)]
    [InlineData("bpe2e-1799996399-abc", "offline", true, false)]
    [InlineData("bpe2e-abc", "offline", false, false)]
    [InlineData("other-1799996399-abc", "offline", false, false)]
    [InlineData("bpe2e-1799996399-", "offline", false, false)]
    public void Stale_sweep_requires_timestamp_offline_and_idle(string name, string status, bool busy, bool expected)
    {
        Assert.Equal(expected, IsStaleRunner(name, status, busy, DateTimeOffset.FromUnixTimeSeconds(1_800_000_000)));
    }

    [Fact(Timeout = 1_440_000)]
    public async Task Real_jobs_match_github_history_stats_and_redaction()
    {
        string? repository = Environment.GetEnvironmentVariable("BUILDPANE_E2E_REPOSITORY");
        if (string.IsNullOrWhiteSpace(repository))
            Assert.Skip("Set BUILDPANE_E2E_REPOSITORY to a private test repository; this test registers and removes real runners.");
        if (repository.Split('/').Length != 2 || repository.Split('/').Any(string.IsNullOrWhiteSpace))
            throw new InvalidOperationException("BUILDPANE_E2E_REPOSITORY must be owner/repository.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(18));
        CancellationToken token = timeout.Token;
        string id = Guid.NewGuid().ToString("N")[..10];
        string runnerPrefix = Prefix + DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture) + "-" + id;
        string root = Path.Combine(Path.GetTempPath(), Prefix + id);
        Directory.CreateDirectory(root);
        var processes = new List<Child>();
        var terminals = new List<PseudoTerminal>();
        var output = new ConcurrentQueue<string>();
        var registrations = new List<string>();
        var runs = new List<long>();
        var pendingDispatches = new List<string>();
        var cleanupErrors = new List<Exception>();
        Exception? failure = null;
        string? credential = Environment.GetEnvironmentVariable("BUILDPANE_E2E_TOKEN");
        string? ghConfig = string.IsNullOrWhiteSpace(credential) ? null : Path.Combine(root, "gh");
        string home = Path.Combine(root, "home");
        var environment = new Dictionary<string, string?> { ["BUILDPANE_HOME"] = home, ["GH_CONFIG_DIR"] = ghConfig,
            [TestRunnerLocks.EnvironmentVariable] = TestRunnerLocks.DirectoryFor(home) };
        foreach (string key in Credentials.Concat(Environment.GetEnvironmentVariables().Keys.Cast<string>().Where(key => key.StartsWith("COPILOT_", StringComparison.OrdinalIgnoreCase))).Distinct(StringComparer.Ordinal))
            environment[key] = null;
        try
        {
            if (ghConfig is not null)
            {
                Directory.CreateDirectory(ghConfig);
                var login = await RunAsync("gh", ["auth", "login", "--hostname", "github.com", "--with-token", "--insecure-storage"], token,
                    input: credential, environment: new() { ["GH_CONFIG_DIR"] = ghConfig });
                Require(login, "gh login");
            }
            using (var repo = await ApiAsync(repository, "", credential, token))
                if (!repo.RootElement.GetProperty("private").GetBoolean()) throw new InvalidOperationException("The E2E repository must be private.");
            await CleanupOfflineAsync(repository, credential, token);
            string persistent = runnerPrefix;
            registrations.Add(persistent);
            await AddAsync(persistent, false);
            Child daemon = StartDaemon();
            await UntilAsync(async () => await StatusAsync("Listening"), TimeSpan.FromMinutes(3), "persistent runner listening", token);
            Child watch = StartWatch();
            PseudoTerminal terminal = StartTerminal();
            await terminal.WaitAsync(screen => screen.Contains("Listening for Jobs", StringComparison.Ordinal), "listening dashboard", token);
            foreach (string scenario in Scenarios)
                await ScenarioAsync(scenario, persistent, watch, daemon, terminal);
            await StatsAsync(3, 1, 1, 1);
            await StopAsync(token);
            await WaitForWatchAsync(watch);
            await CloseTerminalAsync(terminal, sendQuit: false);
            await RemoveAsync(persistent, token);
            registrations.Remove(persistent);

            string ephemeral = runnerPrefix + "-e";
            registrations.Add(ephemeral);
            await AddAsync(ephemeral, true);
            daemon = StartDaemon();
            await UntilAsync(async () => await StatusAsync("Listening"), TimeSpan.FromMinutes(3), "ephemeral runner listening", token);
            watch = StartWatch();
            terminal = StartTerminal();
            await terminal.WaitAsync(screen => screen.Contains("Listening for Jobs", StringComparison.Ordinal), "ephemeral listening dashboard", token);
            long initialId;
            using (var first = await RunnersAsync(repository, credential, token))
                initialId = first.RootElement.GetProperty("runners").EnumerateArray().Single(value => value.GetProperty("name").GetString() == ephemeral).GetProperty("id").GetInt64();
            await ScenarioAsync("pass", ephemeral, watch, daemon, terminal);
            await UntilAsync(async () =>
            {
                using var current = await RunnersAsync(repository, credential, token);
                var runner = current.RootElement.GetProperty("runners").EnumerateArray().SingleOrDefault(value => value.GetProperty("name").GetString() == ephemeral);
                return runner.ValueKind == JsonValueKind.Object && runner.GetProperty("id").GetInt64() != initialId &&
                    runner.GetProperty("status").GetString() == "online" && await StatusAsync("Listening");
            }, TimeSpan.FromMinutes(3), "ephemeral runner re-registration", token);
            await StatsAsync(4, 2, 1, 1);
            await CloseTerminalAsync(terminal, sendQuit: true);
            await StopAsync(token);
            await WaitForWatchAsync(watch);
            await RemoveAsync(ephemeral, token);
            registrations.Remove(ephemeral);
        }
        catch (Exception exception) { failure = exception; }
        finally
        {
            using var cleanupToken = new CancellationTokenSource(TimeSpan.FromMinutes(4));
            foreach (string correlation in pendingDispatches)
            {
                try
                {
                    using var list = await ApiAsync(repository, "/actions/runs?event=workflow_dispatch&per_page=50", credential, cleanupToken.Token);
                    foreach (var match in list.RootElement.GetProperty("workflow_runs").EnumerateArray().Where(value => value.GetProperty("name").GetString()?.EndsWith(correlation, StringComparison.Ordinal) == true))
                        runs.Add(match.GetProperty("id").GetInt64());
                }
                catch (Exception exception) { cleanupErrors.Add(exception); }
            }
            foreach (long run in runs)
                try { await CancelRunAsync(run, cleanupToken.Token); } catch (Exception exception) { cleanupErrors.Add(exception); }
            try { await StopAsync(cleanupToken.Token); } catch (Exception exception) { cleanupErrors.Add(exception); }
            foreach (PseudoTerminal terminal in terminals.ToArray())
            {
                terminals.Remove(terminal);
                try { await terminal.DisposeAsync(); } catch (Exception exception) { cleanupErrors.Add(exception); }
            }
            foreach (Child process in processes)
                try { process.Dispose(); } catch (Exception exception) { cleanupErrors.Add(exception); }
            foreach (string name in registrations)
            {
                try
                {
                    try { await RemoveAsync(name, cleanupToken.Token); continue; } catch (Exception) { }
                    using var remote = await RunnersAsync(repository, credential, cleanupToken.Token);
                    foreach (var runner in remote.RootElement.GetProperty("runners").EnumerateArray().Where(value => value.GetProperty("name").GetString() == name))
                        Require(await GhAsync(["api", "--method", "DELETE", $"repos/{repository}/actions/runners/{runner.GetProperty("id").GetInt64()}"], credential, cleanupToken.Token), "remove own runner");
                }
                catch (Exception exception) { cleanupErrors.Add(exception); }
            }
            try { await CleanupOfflineAsync(repository, credential, cleanupToken.Token); } catch (Exception exception) { cleanupErrors.Add(exception); }
            if (ghConfig is not null)
                try { DeleteTree(ghConfig); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { cleanupErrors.Add(exception); }
            try { DeleteTree(root); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { cleanupErrors.Add(exception); }
        }
        if (cleanupErrors.Count > 0)
        {
            if (failure is not null) cleanupErrors.Insert(0, failure);
            throw new AggregateException("E2E cleanup failed.", cleanupErrors);
        }
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
        Assert.DoesNotContain(output, line => line.Contains(Masked, StringComparison.Ordinal));

        async Task AddAsync(string name, bool ephemeral)
        {
            string[] arguments = ["runner", "add", "--repo", repository, "--name", name, "--labels", name, "--directory", Path.Combine(root, name)];
            if (ephemeral) arguments = [.. arguments, "--ephemeral"];
            var result = await CliAsync(arguments, token);
            Require(result, "runner add");
        }

        Child StartDaemon()
        {
            Child process = StartCli(["daemon"], environment);
            processes.Add(process);
            return process;
        }

        Child StartWatch()
        {
            Child process = StartCli(["watch", "--no-tui"], environment);
            processes.Add(process);
            return process;
        }

        PseudoTerminal StartTerminal()
        {
            var terminal = PseudoTerminal.Start("dotnet", [CliPath, "watch"], environment, 140, 45);
            terminals.Add(terminal);
            return terminal;
        }

        async Task CloseTerminalAsync(PseudoTerminal terminal, bool sendQuit)
        {
            if (sendQuit) await terminal.SendAsync("q");
            Assert.Equal(0, await terminal.WaitForExitAsync(token));
            terminals.Remove(terminal);
            await terminal.DisposeAsync();
        }

        async Task WaitForWatchAsync(Child watch)
        {
            await watch.Completion.WaitAsync(token);
            Assert.True(watch.Process.ExitCode == 0, watch.Text);
        }

        async Task<bool> StatusAsync(string expected)
        {
            var result = await CliAsync(["status", "--json"], token);
            if (result.ExitCode != 0) return false;
            using var json = JsonDocument.Parse(result.Output);
            return json.RootElement.GetProperty("daemonRunning").GetBoolean() &&
                json.RootElement.GetProperty("snapshot").GetProperty("runners").EnumerateArray().Any(value =>
                    value.GetProperty("status").GetString() == expected);
        }

        async Task ScenarioAsync(string scenario, string name, Child watch, Child daemon, PseudoTerminal terminal)
        {
            string correlation = id + "-" + scenario + "-" + Guid.NewGuid().ToString("N")[..6];
            pendingDispatches.Add(correlation);
            var dispatch = await GhAsync(["workflow", "run", "scenario.yml", "--repo", repository, "-f", $"scenario={scenario}", "-f", $"label={name}", "-f", $"correlation={correlation}"], credential, token);
            Require(dispatch, "dispatch");
            long run = 0;
            await UntilAsync(async () =>
            {
                using var list = await ApiAsync(repository, "/actions/runs?event=workflow_dispatch&per_page=50", credential, token);
                var match = list.RootElement.GetProperty("workflow_runs").EnumerateArray().SingleOrDefault(value => value.GetProperty("name").GetString()?.EndsWith(correlation, StringComparison.Ordinal) == true);
                if (match.ValueKind != JsonValueKind.Object) return false;
                run = match.GetProperty("id").GetInt64();
                if (!runs.Contains(run)) runs.Add(run);
                pendingDispatches.Remove(correlation);
                return true;
            }, TimeSpan.FromMinutes(2), "workflow dispatch " + scenario, token);
            var observed = new Dictionary<string, string>(StringComparer.Ordinal);
            bool canceled = false;
            bool screenChecked = false;
            JsonElement apiJob = default;
            await UntilAsync(async () =>
            {
                if (daemon.Process.HasExited) throw new InvalidOperationException("Daemon exited: " + daemon.Text);
                if (watch.Process.HasExited) throw new InvalidOperationException("Watch exited: " + watch.Text);
                if (terminal.HasExited) throw new InvalidOperationException("Dashboard exited: " + terminal.Diagnostic());
                var status = await CliAsync(["status", "--json"], token);
                if (status.ExitCode == 0)
                {
                    using var snapshot = JsonDocument.Parse(status.Output);
                    foreach (var runner in snapshot.RootElement.GetProperty("snapshot").GetProperty("runners").EnumerateArray())
                    {
                        foreach (string property in JobProperties)
                            if (runner.TryGetProperty(property, out var job) && job.ValueKind == JsonValueKind.Object &&
                                job.TryGetProperty("runId", out var id) && id.ValueKind == JsonValueKind.Number && id.GetInt64() == run)
                                if (job.TryGetProperty("steps", out var localSteps))
                                    foreach (var step in localSteps.EnumerateArray())
                                        observed[step.GetProperty("name").GetString()!] = step.GetProperty("status").GetString()!;
                    }
                }
                using var jobs = await ApiAsync(repository, $"/actions/runs/{run}/jobs", credential, token);
                apiJob = jobs.RootElement.GetProperty("jobs").EnumerateArray().SingleOrDefault(value => value.GetProperty("name").GetString() == "Scenario " + scenario);
                if (apiJob.ValueKind != JsonValueKind.Object) return false;
                if (!screenChecked && apiJob.TryGetProperty("steps", out var running) && running.EnumerateArray().Any(step => step.GetProperty("name").GetString() == "Work long enough to watch" && step.GetProperty("status").GetString() == "in_progress"))
                {
                    await terminal.WaitAsync(screen => screen.Contains("Scenario " + scenario, StringComparison.Ordinal) && screen.Contains("Work long enough to watch", StringComparison.Ordinal), "real job and steps on dashboard", token);
                    screenChecked = true;
                }
                if (scenario == "cancel" && !canceled && apiJob.TryGetProperty("steps", out var steps) && steps.EnumerateArray().Any(step => step.GetProperty("name").GetString() == "Wait to be cancelled" && step.GetProperty("status").GetString() == "in_progress"))
                {
                    var cancel = await GhAsync(["run", "cancel", run.ToString(CultureInfo.InvariantCulture), "--repo", repository], credential, token);
                    Require(cancel, "cancel own run");
                    canceled = true;
                }
                if (apiJob.GetProperty("status").GetString() != "completed") return false;
                apiJob = apiJob.Clone();
                return true;
            }, TimeSpan.FromMinutes(8), "real " + scenario + " job", token);
            runs.Remove(run);
            string expected = scenario switch { "pass" => "success", "fail" => "failure", _ => "cancelled" };
            Assert.Equal(expected, apiJob.GetProperty("conclusion").GetString());
            Assert.True(screenChecked);
            if (scenario == "cancel") Assert.True(canceled);
            string historyResult = scenario switch { "pass" => "Succeeded", "fail" => "Failed", _ => "Canceled" };
            await UntilAsync(async () =>
            {
                var history = await CliAsync(["history", "--json"], token);
                if (history.ExitCode != 0) return false;
                using var json = JsonDocument.Parse(history.Output);
                return json.RootElement.EnumerateArray().Any(value => value.TryGetProperty("runId", out var id) && id.ValueKind == JsonValueKind.Number && id.GetInt64() == run && value.GetProperty("result").GetString() == historyResult);
            }, TimeSpan.FromMinutes(2), "history " + scenario, token);
            var saved = await CliAsync(["history", "--json"], token);
            Require(saved, "history");
            using (var history = JsonDocument.Parse(saved.Output))
            {
                var job = history.RootElement.EnumerateArray().Single(value => value.GetProperty("runId").GetInt64() == run);
                Assert.Equal("Scenario " + scenario, job.GetProperty("jobName").GetString());
                Assert.Equal(repository, job.GetProperty("repository").GetString());
                Assert.Equal("Private", job.GetProperty("visibility").GetString());
                Assert.True(job.GetProperty("completedAt").ValueKind != JsonValueKind.Null);
            }
            await UntilAsync(() => Task.FromResult(watch.Text.Contains("Scenario " + scenario, StringComparison.Ordinal) && watch.Text.Contains(historyResult, StringComparison.Ordinal)), TimeSpan.FromSeconds(20), "plain watch result " + scenario, token);
            string[] glyphs = scenario == "pass" ? ["✓", "+"] : ["✖", "×", "x"];
            await terminal.WaitAsync(screen => screen.Split('\n').Any(line => line.Contains("Last:", StringComparison.Ordinal) &&
                line.Contains("Scenario " + scenario, StringComparison.Ordinal) && glyphs.Any(glyph => line.Contains(glyph, StringComparison.Ordinal))), "final result on dashboard", token);
            Assert.DoesNotContain(Masked, terminal.Text);
            foreach (var step in apiJob.GetProperty("steps").EnumerateArray().Where(step => ScenarioSteps.Contains(step.GetProperty("name").GetString())))
            {
                string stepName = step.GetProperty("name").GetString()!;
                string conclusion = step.GetProperty("conclusion").GetString() ?? "unknown";
                if (observed.TryGetValue(stepName, out string? local))
                    Assert.True((conclusion switch { "success" => "Succeeded", "failure" => "Failed", "cancelled" => "Canceled", "skipped" => "Skipped", _ => "Unknown" }) == local,
                        $"{stepName}: GitHub={conclusion}, BuildPane={local}; " + string.Join(", ", observed.Select(value => value.Key + "=" + value.Value)));
            }
            string[] required = scenario switch
            {
                "pass" => ["Print a masked value", "Work long enough to watch", "Finish"],
                "fail" => ["Print a masked value", "Work long enough to watch", "Fail on purpose"],
                _ => ["Print a masked value", "Work long enough to watch", "Wait to be cancelled"],
            };
            foreach (string step in required)
                Assert.True(observed.ContainsKey(step), "BuildPane did not observe " + step + ": " + string.Join(", ", observed.Keys));
            Assert.Contains(Visible, watch.Text);
            Assert.DoesNotContain(Masked, watch.Text);
            Assert.DoesNotContain(Masked, daemon.Text);
            foreach (string path in new[] { Path.Combine(root, "home", "config.json"), Path.Combine(root, "home", "history.db"), Path.Combine(root, "home", "history.db-wal"), Path.Combine(root, "home", "logs", "daemon.log") })
                if (File.Exists(path)) Assert.DoesNotContain(Masked, Encoding.UTF8.GetString(await File.ReadAllBytesAsync(path, token)));
        }

        async Task StopAsync(CancellationToken cancellation)
        {
            var result = await CliAsync(["stop", "--force"], cancellation);
            Require(result, "stop");
        }

        async Task CancelRunAsync(long run, CancellationToken cancellation)
        {
            var result = await GhAsync(["run", "cancel", run.ToString(CultureInfo.InvariantCulture), "--repo", repository], credential, cancellation);
            if (result.ExitCode == 0) return;
            using var current = await ApiAsync(repository, $"/actions/runs/{run}", credential, cancellation);
            if (current.RootElement.GetProperty("status").GetString() != "completed") Require(result, "cancel own run");
        }

        async Task RemoveAsync(string name, CancellationToken cancellation)
        {
            var result = await CliAsync(["runner", "remove", name], cancellation);
            Require(result, "runner remove");
            using var remote = await RunnersAsync(repository, credential, cancellation);
            Assert.DoesNotContain(remote.RootElement.GetProperty("runners").EnumerateArray(), value => value.GetProperty("name").GetString() == name);
        }

        async Task StatsAsync(int total, int succeeded, int failed, int other)
        {
            var result = await CliAsync(["stats", "--json"], token);
            Require(result, "stats");
            using var json = JsonDocument.Parse(result.Output);
            Assert.Equal(total, json.RootElement.GetProperty("totalRuns").GetInt32());
            Assert.Equal(succeeded, json.RootElement.GetProperty("succeeded").GetInt32());
            Assert.Equal(failed, json.RootElement.GetProperty("failed").GetInt32());
            Assert.Equal(other, json.RootElement.GetProperty("other").GetInt32());
        }

        async Task<Result> CliAsync(string[] arguments, CancellationToken cancellation)
        {
            var result = await RunAsync("dotnet", [CliPath, .. arguments], cancellation, environment: environment);
            output.Enqueue(result.Output);
            output.Enqueue(result.Error);
            return result;
        }
    }

    private static string CliPath => Path.Combine(AppContext.BaseDirectory, "buildpane.dll");

    private static async Task CleanupOfflineAsync(string repository, string? credential, CancellationToken token)
    {
        using var runners = await RunnersAsync(repository, credential, token);
        foreach (var runner in runners.RootElement.GetProperty("runners").EnumerateArray())
        {
            if (!IsStaleRunner(runner.GetProperty("name").GetString(), runner.GetProperty("status").GetString(), runner.GetProperty("busy").GetBoolean(), DateTimeOffset.UtcNow)) continue;
            var result = await GhAsync(["api", "--method", "DELETE", $"repos/{repository}/actions/runners/{runner.GetProperty("id").GetInt64()}"], credential, token);
            Require(result, "remove stale offline runner");
        }
    }

    internal static bool IsStaleRunner(string? name, string? status, bool busy, DateTimeOffset now)
    {
        if (name is null || !name.StartsWith(Prefix, StringComparison.Ordinal) || status != "offline" || busy) return false;
        string[] parts = name[Prefix.Length..].Split('-');
        return parts.Length >= 2 && parts.Skip(1).All(part => part.Length > 0 && part.All(char.IsAsciiLetterOrDigit)) &&
            long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out long created) && created < now.ToUnixTimeSeconds() - 3600;
    }

    private static Task<JsonDocument> RunnersAsync(string repository, string? credential, CancellationToken token) =>
        ApiAsync(repository, "/actions/runners?per_page=100", credential, token);

    private static async Task<JsonDocument> ApiAsync(string repository, string path, string? credential, CancellationToken token)
    {
        var result = await GhAsync(["api", $"repos/{repository}{path}", "--paginate", "--slurp"], credential, token);
        Require(result, "GitHub API " + path);
        using var pages = JsonDocument.Parse(result.Output);
        var root = JsonNode.Parse(pages.RootElement[0].GetRawText())!.AsObject();
        foreach (string field in ApiCollections)
            if (root[field] is JsonArray values)
                foreach (var page in pages.RootElement.EnumerateArray().Skip(1))
                    if (page.TryGetProperty(field, out var items))
                        foreach (var item in items.EnumerateArray())
                            values.Add(JsonNode.Parse(item.GetRawText()));
        return JsonDocument.Parse(root.ToJsonString());
    }

    private static Task<Result> GhAsync(string[] arguments, string? credential, CancellationToken token) =>
        RunAsync("gh", arguments, token, environment: credential is null ? null : new() { ["GH_TOKEN"] = credential });

    private static Child StartCli(string[] arguments, Dictionary<string, string?> environment) =>
        new("dotnet", [CliPath, .. arguments], environment);

    private static async Task<Result> RunAsync(string file, string[] arguments, CancellationToken token, string? input = null, Dictionary<string, string?>? environment = null)
    {
        using var process = new Child(file, arguments, environment);
        if (input is not null)
        {
            await process.Process.StandardInput.WriteAsync(input);
            await process.Process.StandardInput.WriteLineAsync();
        }
        process.Process.StandardInput.Close();
        await process.Process.WaitForExitAsync(token);
        await process.Completion;
        return new(process.Process.ExitCode, process.Output.ToString(), process.Error.ToString());
    }

    private static async Task UntilAsync(Func<Task<bool>> condition, TimeSpan timeout, string message, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        while (true)
        {
            if (await condition()) return;
            try { await Task.Delay(500, deadline.Token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new TimeoutException("Timed out waiting for " + message); }
        }
    }

    private static void Require(Result result, string operation)
    {
        if (result.ExitCode != 0) throw new InvalidOperationException($"{operation} exited {result.ExitCode}: {result.Output}\n{result.Error}");
    }

    private static void DeleteTree(string root)
    {
        if (!Directory.Exists(root)) return;
        if (OperatingSystem.IsWindows())
            foreach (string file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(root, true);
    }

    private sealed record Result(int ExitCode, string Output, string Error);

    private sealed class Child : IDisposable
    {
        public Process Process { get; }
        public StringBuilder Output { get; } = new();
        public StringBuilder Error { get; } = new();
        public Task Completion { get; }
        public string Text { get { lock (Output) lock (Error) return Output.ToString() + "\n" + Error.ToString(); } }

        public Child(string file, string[] arguments, Dictionary<string, string?>? environment)
        {
            var start = new ProcessStartInfo(file) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (string argument in arguments) start.ArgumentList.Add(argument);
            foreach (string key in start.Environment.Keys.Where(key => key.StartsWith("COPILOT_", StringComparison.OrdinalIgnoreCase) || Credentials.Contains(key)).ToArray())
                start.Environment.Remove(key);
            if (environment is not null)
                foreach (var pair in environment)
                    if (pair.Value is null) start.Environment.Remove(pair.Key);
                    else start.Environment[pair.Key] = pair.Value;
            Process = Process.Start(start)!;
            Process.OutputDataReceived += (_, data) => { if (data.Data is not null) lock (Output) Output.AppendLine(data.Data); };
            Process.ErrorDataReceived += (_, data) => { if (data.Data is not null) lock (Error) Error.AppendLine(data.Data); };
            Process.BeginOutputReadLine();
            Process.BeginErrorReadLine();
            Completion = Process.WaitForExitAsync();
        }

        public void Dispose()
        {
            if (!Process.HasExited)
            {
                Process.Kill(true);
                Process.WaitForExit();
            }
            Process.Dispose();
        }
    }
}
