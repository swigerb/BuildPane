using System.Diagnostics;
using System.Globalization;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using Microsoft.Data.Sqlite;

namespace BuildPane.Core.History;

public sealed class SqliteRunHistoryStore(IAppPaths paths) : IRunHistoryStore, IDisposable
{
    private const int SchemaVersion = 4;

    /// <summary>How many earlier runs a job or a step is compared with.</summary>
    internal const int ComparedRuns = 20;

    /// <summary>A step took much longer when it is over both: half as long again as usual, and by enough seconds to matter.</summary>
    internal const double SlowerFactor = 1.5;
    internal static readonly TimeSpan SlowerBy = TimeSpan.FromSeconds(10);

    private const int SqliteBusy = 5, SqliteLocked = 6;
    private const string Columns = "id,runner,name,started,completed,result,repository,workflow,jobkey,runid,runnumber,branch,sha,actor,visibility,billable,equivalent,dollars,failingstep,runurl";
    private readonly SemaphoreSlim gate = new(1, 1);
    private bool initialized;
    private long changes;

    public long? Changes => Interlocked.Read(ref changes);

    public void Dispose() => gate.Dispose();

    public async Task SaveAsync(JobExecution job, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO runs (id, runner, name, started, completed, result, repository, workflow, jobkey, runid, runnumber, branch, sha, actor, visibility, billable, equivalent, dollars, failingstep, runurl, excerpt)
            VALUES ($id,$runner,$name,$started,$completed,$result,$repository,$workflow,$jobkey,$runid,$runnumber,$branch,$sha,$actor,$visibility,$billable,$equivalent,$dollars,$failingstep,$runurl,$excerpt)
            ON CONFLICT(id) DO UPDATE SET runner=excluded.runner,name=excluded.name,started=excluded.started,completed=excluded.completed,result=excluded.result,
            repository=excluded.repository,workflow=excluded.workflow,jobkey=excluded.jobkey,runid=excluded.runid,runnumber=excluded.runnumber,
            branch=excluded.branch,sha=excluded.sha,actor=excluded.actor,visibility=excluded.visibility,billable=excluded.billable,equivalent=excluded.equivalent,dollars=excluded.dollars,
            failingstep=COALESCE(excluded.failingstep,failingstep),runurl=COALESCE(excluded.runurl,runurl),excerpt=COALESCE(excluded.excerpt,excerpt);
            """;
        command.Parameters.AddWithValue("$id", job.Id.ToString("D"));
        command.Parameters.AddWithValue("$runner", job.RunnerId);
        command.Parameters.AddWithValue("$name", job.JobName);
        command.Parameters.AddWithValue("$started", job.StartedAt.UtcTicks);
        command.Parameters.AddWithValue("$completed", (object?)job.CompletedAt?.UtcTicks ?? DBNull.Value);
        command.Parameters.AddWithValue("$result", (int)job.Result);
        command.Parameters.AddWithValue("$repository", (object?)job.Repository ?? DBNull.Value);
        command.Parameters.AddWithValue("$workflow", (object?)job.Workflow ?? DBNull.Value);
        command.Parameters.AddWithValue("$jobkey", (object?)job.JobKey ?? DBNull.Value);
        command.Parameters.AddWithValue("$runid", (object?)job.RunId ?? DBNull.Value);
        command.Parameters.AddWithValue("$runnumber", (object?)job.RunNumber ?? DBNull.Value);
        command.Parameters.AddWithValue("$branch", (object?)job.Branch ?? DBNull.Value);
        command.Parameters.AddWithValue("$sha", (object?)job.CommitSha ?? DBNull.Value);
        command.Parameters.AddWithValue("$actor", (object?)job.Actor ?? DBNull.Value);
        command.Parameters.AddWithValue("$visibility", (int)job.Visibility);
        command.Parameters.AddWithValue("$billable", (object?)job.Saved?.BillableMinutes ?? DBNull.Value);
        command.Parameters.AddWithValue("$equivalent", job.Saved is null ? DBNull.Value : job.Saved.LinuxEquivalentMinutes.ToString(CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$dollars", (object?)job.Saved?.Dollars?.ToString(CultureInfo.InvariantCulture) ?? DBNull.Value);
        command.Parameters.AddWithValue("$failingstep", (object?)job.FailingStep ?? DBNull.Value);
        command.Parameters.AddWithValue("$runurl", (object?)job.RunUrl ?? DBNull.Value);
        command.Parameters.AddWithValue("$excerpt", (object?)job.LogExcerpt ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
        if (job.Steps.Count > 0) await SaveStepsAsync(connection, transaction, job, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        Interlocked.Increment(ref changes);
    }

    private static async Task SaveStepsAsync(SqliteConnection connection, SqliteTransaction transaction, JobExecution job, CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM steps WHERE job = $job";
        command.Parameters.AddWithValue("$job", job.Id.ToString("D"));
        await command.ExecuteNonQueryAsync(cancellationToken);
        command.CommandText = "INSERT OR REPLACE INTO steps (job, number, name, status, started, completed) VALUES ($job,$number,$name,$status,$started,$completed)";
        SqliteParameter number = command.Parameters.Add("$number", SqliteType.Integer), name = command.Parameters.Add("$name", SqliteType.Text), status = command.Parameters.Add("$status", SqliteType.Integer),
            started = command.Parameters.Add("$started", SqliteType.Integer), completed = command.Parameters.Add("$completed", SqliteType.Integer);
        foreach (JobStep step in job.Steps)
        {
            number.Value = step.Number;
            name.Value = step.Name;
            // Nothing runs any more once the job has ended; the log just did not say how the step did.
            status.Value = (int)(job.CompletedAt is not null && step.Status == StepStatus.Running ? StepStatus.Unknown : step.Status);
            started.Value = step.StartedAt.UtcTicks;
            completed.Value = (object?)step.CompletedAt?.UtcTicks ?? DBNull.Value;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    public async Task<IReadOnlyList<JobExecution>> QueryAsync(RunHistoryQuery query, CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        string where = Filter(query, command);
        command.CommandText = "SELECT " + Columns + (query.IncludeExcerpt ? ",excerpt" : ",NULL AS excerpt") + " FROM runs" + where + " ORDER BY started DESC, id DESC LIMIT $limit";
        command.Parameters.AddWithValue("$limit", Math.Max(0, query.Limit));
        List<JobExecution> jobs = [];
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) jobs.Add(Read(reader));
        if (query.IncludeSteps)
            for (int index = 0; index < jobs.Count; index++) jobs[index] = jobs[index] with { Steps = await ReadStepsAsync(connection, jobs[index], cancellationToken) };
        return jobs;
    }

    private static async Task<IReadOnlyList<JobStep>> ReadStepsAsync(SqliteConnection connection, JobExecution job, CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT number, name, status, started, completed FROM steps WHERE job = $job ORDER BY number";
        command.Parameters.AddWithValue("$job", job.Id.ToString("D"));
        List<JobStep> steps = [];
        await using (SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
                steps.Add(new(reader.GetInt32(0), reader.GetString(1), (StepStatus)reader.GetInt32(2), new(reader.GetInt64(3), TimeSpan.Zero), reader.IsDBNull(4) ? null : new DateTimeOffset(reader.GetInt64(4), TimeSpan.Zero)));
        if (steps.Count == 0 || job.Repository is null || job.Workflow is null || job.JobKey is null) return steps;

        // Matrix jobs share a key but not a name, and can take very different times.
        command.CommandText = """
            SELECT steps.job, steps.name, steps.status, steps.started, steps.completed FROM steps JOIN
            (SELECT id FROM runs WHERE repository = $repository COLLATE NOCASE AND workflow = $workflow AND jobkey = $jobkey AND name = $name AND id <> $job
             AND started <= $started AND EXISTS (SELECT 1 FROM steps WHERE job = id) ORDER BY started DESC, id DESC LIMIT $limit) AS earlier
            ON steps.job = earlier.id ORDER BY steps.job, steps.number
            """;
        command.Parameters.AddWithValue("$repository", job.Repository);
        command.Parameters.AddWithValue("$workflow", job.Workflow);
        command.Parameters.AddWithValue("$jobkey", job.JobKey);
        command.Parameters.AddWithValue("$name", job.JobName);
        command.Parameters.AddWithValue("$started", job.StartedAt.UtcTicks);
        command.Parameters.AddWithValue("$limit", ComparedRuns);
        // The number changes when a step is added before it, so steps match by name, and by order among those of the same name.
        Dictionary<(string Name, int Occurrence), List<long>> earlier = [];
        await using (SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            string? current = null;
            Dictionary<string, int> seen = new(StringComparer.Ordinal);
            while (await reader.ReadAsync(cancellationToken))
            {
                if (reader.GetString(0) != current) { current = reader.GetString(0); seen.Clear(); }
                string name = reader.GetString(1);
                (string, int) key = (name, seen[name] = seen.GetValueOrDefault(name) + 1);
                // A step that failed or was canceled says little about how long it takes.
                if ((StepStatus)reader.GetInt32(2) != StepStatus.Succeeded || reader.IsDBNull(4)) continue;
                if (!earlier.TryGetValue(key, out List<long>? times)) earlier[key] = times = [];
                times.Add(Math.Max(0, reader.GetInt64(4) - reader.GetInt64(3)));
            }
        }
        Dictionary<string, int> counts = new(StringComparer.Ordinal);
        return [.. steps.Select(step =>
        {
            int occurrence = counts[step.Name] = counts.GetValueOrDefault(step.Name) + 1;
            if (!earlier.TryGetValue((step.Name, occurrence), out List<long>? times)) return step;
            TimeSpan average = TimeSpan.FromTicks((long)times.Average());
            TimeSpan? took = step.Status is StepStatus.Skipped ? null : step.CompletedAt - step.StartedAt;
            return step with { Average = average, Slower = took is null ? null : took > average * SlowerFactor && took - average >= SlowerBy };
        })];
    }

    public async Task<RunHistorySummary> SummarizeAsync(RunHistoryQuery query, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<JobExecution> jobs = await QueryAsync(query, cancellationToken);
        (IReadOnlyList<SlowerJob> slower, IReadOnlyList<FlakyJob> flaky) = JobTrends.Find(jobs);
        return new()
        {
            SlowerJobs = slower,
            FlakyJobs = flaky,
            TotalRuns = jobs.Count,
            Succeeded = jobs.Count(job => job.Result is JobResult.Succeeded or JobResult.SucceededWithIssues),
            Failed = jobs.Count(job => job.Result == JobResult.Failed),
            Other = jobs.Count(job => job.Result is not (JobResult.Succeeded or JobResult.SucceededWithIssues or JobResult.Failed)),
            AverageDuration = Average(jobs),
            TotalDuration = Total(jobs),
            BillableMinutesSaved = jobs.Sum(job => job.Saved?.BillableMinutes ?? 0),
            LinuxEquivalentMinutesSaved = jobs.Sum(job => job.Saved?.LinuxEquivalentMinutes ?? 0),
            DollarsSaved = Dollars(jobs),
            UnpricedRuns = jobs.Count(Unpriced),
            Repositories = jobs.GroupBy(job => job.Repository, StringComparer.OrdinalIgnoreCase).Select(group =>
            {
                JobExecution[] runs = group.ToArray();
                return new RepositorySummary(group.Key, runs.Length, runs.Count(job => job.Result is JobResult.Succeeded or JobResult.SucceededWithIssues),
                    runs.Count(job => job.Result == JobResult.Failed), Average(runs), runs.Sum(job => job.Saved?.LinuxEquivalentMinutes ?? 0))
                {
                    TotalDuration = Total(runs),
                    BillableMinutesSaved = runs.Sum(job => job.Saved?.BillableMinutes ?? 0),
                    DollarsSaved = Dollars(runs),
                    UnpricedRuns = runs.Count(Unpriced),
                };
            }).ToArray(),
        };
    }

    public async Task<TimeSpan?> AverageDurationAsync(string repository, string workflow, string jobKey, string jobName, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(workflow);
        ArgumentNullException.ThrowIfNull(jobKey);
        ArgumentNullException.ThrowIfNull(jobName);
        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT AVG(took) FROM (SELECT MAX(completed - started, 0) AS took FROM runs
            WHERE repository = $repository COLLATE NOCASE AND workflow = $workflow AND jobkey = $jobkey AND name = $name
            AND completed IS NOT NULL AND result IN ($succeeded, $issues) ORDER BY started DESC, id DESC LIMIT $limit)
            """;
        command.Parameters.AddWithValue("$repository", repository);
        command.Parameters.AddWithValue("$workflow", workflow);
        command.Parameters.AddWithValue("$jobkey", jobKey);
        command.Parameters.AddWithValue("$succeeded", (int)JobResult.Succeeded);
        command.Parameters.AddWithValue("$issues", (int)JobResult.SucceededWithIssues);
        command.Parameters.AddWithValue("$name", jobName);
        command.Parameters.AddWithValue("$limit", ComparedRuns);
        return await command.ExecuteScalarAsync(cancellationToken) is double ticks ? TimeSpan.FromTicks((long)ticks) : null;
    }

    public async Task<int> PruneAsync(DateTimeOffset olderThan, CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$older", olderThan.UtcTicks);
        command.CommandText = "DELETE FROM steps WHERE job IN (SELECT id FROM runs WHERE started < $older)";
        await command.ExecuteNonQueryAsync(cancellationToken);
        command.CommandText = "DELETE FROM runs WHERE started < $older";
        int deleted = await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        if (deleted > 0) Interlocked.Increment(ref changes);
        return deleted;
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        paths.EnsureCreated();
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = paths.DatabaseFile, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false, DefaultTimeout = 10 }.ToString());
        bool ready = false;
        try
        {
            await connection.OpenAsync(cancellationToken);
            if (!initialized)
            {
                await gate.WaitAsync(cancellationToken);
                try
                {
                    if (!initialized)
                    {
                        await EnableWalAsync(connection, cancellationToken);
                        if (await VersionAsync(connection, null, cancellationToken) < SchemaVersion) await MigrateAsync(connection, cancellationToken);
                        initialized = true;
                    }
                }
                finally { gate.Release(); }
            }
            ready = true;
            return connection;
        }
        finally
        {
            if (!ready) await connection.DisposeAsync();
        }
    }

    private static async Task EnableWalAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await using SqliteCommand command = connection.CreateCommand();
                command.CommandTimeout = 1;
                command.CommandText = "PRAGMA journal_mode";
                if (string.Equals(await command.ExecuteScalarAsync(cancellationToken) as string, "wal", StringComparison.OrdinalIgnoreCase)) return;
                command.CommandText = "PRAGMA journal_mode=WAL";
                string? mode = await command.ExecuteScalarAsync(cancellationToken) as string;
                if (!string.Equals(mode, "wal", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"Could not enable WAL for run history: journal mode is '{mode}'.");
                return;
            }
            catch (SqliteException exception) when ((exception.SqliteErrorCode & 0xff) is SqliteBusy or SqliteLocked)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (elapsed.Elapsed >= TimeSpan.FromSeconds(10)) throw;
                await Task.Delay(25, cancellationToken);
            }
        }
    }

    private static async Task<long> VersionAsync(SqliteConnection connection, SqliteTransaction? transaction, CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA user_version";
        long version = (long)(await command.ExecuteScalarAsync(cancellationToken))!;
        if (version > SchemaVersion) throw new InvalidOperationException($"Run history schema version {version} is newer than this application supports.");
        return version;
    }

    private static async Task MigrateAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        // Takes the write lock first, so of several processes that start together one migrates and the others see the result.
        await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
        long version = await VersionAsync(connection, transaction, cancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        if (version < 1)
        {
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS runs (id TEXT PRIMARY KEY, runner TEXT NOT NULL, name TEXT NOT NULL, started INTEGER NOT NULL,
                completed INTEGER, result INTEGER NOT NULL, repository TEXT, workflow TEXT, jobkey TEXT, runid INTEGER, runnumber INTEGER,
                branch TEXT, sha TEXT, actor TEXT, visibility INTEGER NOT NULL, billable INTEGER, equivalent TEXT);
                CREATE INDEX IF NOT EXISTS runs_started ON runs(started);
                CREATE INDEX IF NOT EXISTS runs_repository_nocase ON runs(repository COLLATE NOCASE);
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        if (version < 2)
        {
            command.CommandText = """
                ALTER TABLE runs ADD COLUMN failingstep TEXT;
                ALTER TABLE runs ADD COLUMN runurl TEXT;
                ALTER TABLE runs ADD COLUMN excerpt TEXT;
                CREATE INDEX runs_runid ON runs(runid);
                PRAGMA user_version=2;
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        if (version < 3)
        {
            command.CommandText = """
                CREATE TABLE steps (job TEXT NOT NULL, number INTEGER NOT NULL, name TEXT NOT NULL, status INTEGER NOT NULL,
                started INTEGER NOT NULL, completed INTEGER, PRIMARY KEY (job, number)) WITHOUT ROWID;
                PRAGMA user_version=3;
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        if (version < 4)
        {
            command.CommandText = "ALTER TABLE runs ADD COLUMN dollars TEXT; PRAGMA user_version=4;";
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    private static string Filter(RunHistoryQuery query, SqliteCommand command)
    {
        ArgumentNullException.ThrowIfNull(query);
        List<string> clauses = [];
        if (query.Id is not null) { clauses.Add("id = $id"); command.Parameters.AddWithValue("$id", query.Id.Value.ToString("D")); }
        if (query.Since is not null) { clauses.Add("started >= $since"); command.Parameters.AddWithValue("$since", query.Since.Value.UtcTicks); }
        if (query.Repository is not null) { clauses.Add("repository = $repository COLLATE NOCASE"); command.Parameters.AddWithValue("$repository", query.Repository); }
        if (query.RunnerId is not null) { clauses.Add("runner = $runner"); command.Parameters.AddWithValue("$runner", query.RunnerId); }
        if (query.Result is not null) { clauses.Add("result = $result"); command.Parameters.AddWithValue("$result", (int)query.Result.Value); }
        if (query.RunId is not null) { clauses.Add("runid = $runid"); command.Parameters.AddWithValue("$runid", query.RunId.Value); }
        return clauses.Count == 0 ? "" : " WHERE " + string.Join(" AND ", clauses);
    }

    private static JobExecution Read(SqliteDataReader reader)
    {
        string? Text(string name) => reader.IsDBNull(reader.GetOrdinal(name)) ? null : reader.GetString(reader.GetOrdinal(name));
        long? Number(string name) => reader.IsDBNull(reader.GetOrdinal(name)) ? null : reader.GetInt64(reader.GetOrdinal(name));
        return new()
        {
            Id = Guid.Parse(reader.GetString(reader.GetOrdinal("id"))),
            RunnerId = reader.GetString(reader.GetOrdinal("runner")),
            JobName = reader.GetString(reader.GetOrdinal("name")),
            StartedAt = new DateTimeOffset(reader.GetInt64(reader.GetOrdinal("started")), TimeSpan.Zero),
            CompletedAt = Number("completed") is long completed ? new DateTimeOffset(completed, TimeSpan.Zero) : null,
            Result = (JobResult)reader.GetInt32(reader.GetOrdinal("result")),
            Repository = Text("repository"), Workflow = Text("workflow"), JobKey = Text("jobkey"), RunId = Number("runid"), RunNumber = Number("runnumber"),
            Branch = Text("branch"), CommitSha = Text("sha"), Actor = Text("actor"), Visibility = (RepositoryVisibility)reader.GetInt32(reader.GetOrdinal("visibility")),
            RunUrl = Text("runurl"), FailingStep = Text("failingstep"), LogExcerpt = Text("excerpt"),
            Saved = Number("billable") is long billable ? new((int)billable, decimal.Parse(Text("equivalent")!, CultureInfo.InvariantCulture))
            {
                Dollars = Text("dollars") is { } dollars ? decimal.Parse(dollars, CultureInfo.InvariantCulture) : null,
            } : null,
        };
    }

    private static bool Unpriced(JobExecution job) => job.Saved is { BillableMinutes: > 0, Dollars: null };

    private static decimal? Dollars(IReadOnlyCollection<JobExecution> jobs) =>
        jobs.Any(Unpriced) && !jobs.Any(job => job.Saved is { BillableMinutes: > 0, Dollars: not null }) ? null : jobs.Sum(job => job.Saved?.Dollars ?? 0);

    private static TimeSpan Total(IEnumerable<JobExecution> jobs) => TimeSpan.FromTicks(jobs.Where(job => job.CompletedAt is not null)
        .Sum(job => job.ElapsedAt(job.CompletedAt!.Value).Ticks));

    private static TimeSpan Average(IEnumerable<JobExecution> jobs)
    {
        TimeSpan[] durations = jobs.Where(job => job.CompletedAt is not null).Select(job => job.ElapsedAt(job.CompletedAt!.Value)).ToArray();
        return durations.Length == 0 ? TimeSpan.Zero : TimeSpan.FromTicks((long)durations.Average(duration => duration.Ticks));
    }
}
