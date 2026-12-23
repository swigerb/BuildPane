using System.Globalization;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using Microsoft.Data.Sqlite;

namespace BuildPane.Core.History;

public sealed class SqliteRunHistoryStore(IAppPaths paths) : IRunHistoryStore, IDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private bool initialized;

    public void Dispose() => gate.Dispose();

    public async Task SaveAsync(JobExecution job, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO runs (id, runner, name, started, completed, result, repository, workflow, jobkey, runid, runnumber, branch, sha, actor, visibility, billable, equivalent)
            VALUES ($id,$runner,$name,$started,$completed,$result,$repository,$workflow,$jobkey,$runid,$runnumber,$branch,$sha,$actor,$visibility,$billable,$equivalent)
            ON CONFLICT(id) DO UPDATE SET runner=excluded.runner,name=excluded.name,started=excluded.started,completed=excluded.completed,result=excluded.result,
            repository=excluded.repository,workflow=excluded.workflow,jobkey=excluded.jobkey,runid=excluded.runid,runnumber=excluded.runnumber,
            branch=excluded.branch,sha=excluded.sha,actor=excluded.actor,visibility=excluded.visibility,billable=excluded.billable,equivalent=excluded.equivalent;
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
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<JobExecution>> QueryAsync(RunHistoryQuery query, CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        string where = Filter(query, command);
        command.CommandText = "SELECT * FROM runs" + where + " ORDER BY started DESC, id DESC LIMIT $limit";
        command.Parameters.AddWithValue("$limit", Math.Max(0, query.Limit));
        List<JobExecution> jobs = [];
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) jobs.Add(Read(reader));
        return jobs;
    }

    public async Task<RunHistorySummary> SummarizeAsync(RunHistoryQuery query, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<JobExecution> jobs = await QueryAsync(query with { Limit = int.MaxValue }, cancellationToken);
        return new()
        {
            TotalRuns = jobs.Count,
            Succeeded = jobs.Count(job => job.Result is JobResult.Succeeded or JobResult.SucceededWithIssues),
            Failed = jobs.Count(job => job.Result == JobResult.Failed),
            Other = jobs.Count(job => job.Result is not (JobResult.Succeeded or JobResult.SucceededWithIssues or JobResult.Failed)),
            AverageDuration = Average(jobs),
            BillableMinutesSaved = jobs.Sum(job => job.Saved?.BillableMinutes ?? 0),
            LinuxEquivalentMinutesSaved = jobs.Sum(job => job.Saved?.LinuxEquivalentMinutes ?? 0),
            Repositories = jobs.GroupBy(job => job.Repository, StringComparer.OrdinalIgnoreCase).Select(group =>
            {
                JobExecution[] runs = group.ToArray();
                return new RepositorySummary(group.Key, runs.Length, runs.Count(job => job.Result is JobResult.Succeeded or JobResult.SucceededWithIssues),
                    runs.Count(job => job.Result == JobResult.Failed), Average(runs), runs.Sum(job => job.Saved?.LinuxEquivalentMinutes ?? 0));
            }).ToArray(),
        };
    }

    public async Task<int> PruneAsync(DateTimeOffset olderThan, CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "DELETE FROM runs WHERE started < $older";
        command.Parameters.AddWithValue("$older", olderThan.UtcTicks);
        return await command.ExecuteNonQueryAsync(cancellationToken);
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
                        await using SqliteCommand command = connection.CreateCommand();
                        command.CommandText = "PRAGMA journal_mode=WAL";
                        await command.ExecuteNonQueryAsync(cancellationToken);
                        command.CommandText = "PRAGMA user_version";
                        long version = (long)(await command.ExecuteScalarAsync(cancellationToken))!;
                        if (version > 1) throw new InvalidOperationException($"Run history schema version {version} is newer than this application supports.");
                        command.CommandText = """
                            CREATE TABLE IF NOT EXISTS runs (id TEXT PRIMARY KEY, runner TEXT NOT NULL, name TEXT NOT NULL, started INTEGER NOT NULL,
                            completed INTEGER, result INTEGER NOT NULL, repository TEXT, workflow TEXT, jobkey TEXT, runid INTEGER, runnumber INTEGER,
                            branch TEXT, sha TEXT, actor TEXT, visibility INTEGER NOT NULL, billable INTEGER, equivalent TEXT);
                            CREATE INDEX IF NOT EXISTS runs_started ON runs(started);
                            CREATE INDEX IF NOT EXISTS runs_repository_nocase ON runs(repository COLLATE NOCASE);
                            PRAGMA user_version=1;
                            """;
                        await command.ExecuteNonQueryAsync(cancellationToken);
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

    private static string Filter(RunHistoryQuery query, SqliteCommand command)
    {
        ArgumentNullException.ThrowIfNull(query);
        List<string> clauses = [];
        if (query.Since is not null) { clauses.Add("started >= $since"); command.Parameters.AddWithValue("$since", query.Since.Value.UtcTicks); }
        if (query.Repository is not null) { clauses.Add("repository = $repository COLLATE NOCASE"); command.Parameters.AddWithValue("$repository", query.Repository); }
        if (query.RunnerId is not null) { clauses.Add("runner = $runner"); command.Parameters.AddWithValue("$runner", query.RunnerId); }
        if (query.Result is not null) { clauses.Add("result = $result"); command.Parameters.AddWithValue("$result", (int)query.Result.Value); }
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
            Saved = Number("billable") is long billable ? new((int)billable, decimal.Parse(Text("equivalent")!, CultureInfo.InvariantCulture)) : null,
        };
    }

    private static TimeSpan Average(IEnumerable<JobExecution> jobs)
    {
        TimeSpan[] durations = jobs.Where(job => job.CompletedAt is not null).Select(job => job.ElapsedAt(job.CompletedAt!.Value)).ToArray();
        return durations.Length == 0 ? TimeSpan.Zero : TimeSpan.FromTicks((long)durations.Average(duration => duration.Ticks));
    }
}
