using System.Globalization;
using System.Text;
using System.Text.Json;
using LPS.UI.Core.Web.Models;
using Microsoft.Data.Sqlite;

namespace LPS.UI.Core.Web.Services;

public sealed class WorkspaceMetadataStore : IWorkspaceMetadataStore, IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string _directory;
    private readonly string _connectionString;
    private readonly SemaphoreSlim _initialization = new(1, 1);
    private bool _initialized;

    public WorkspaceMetadataStore(WorkspaceOptions options)
    {
        _directory = Path.GetFullPath(options.DataDirectory);
        Directory.CreateDirectory(_directory);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_directory, "workspace.db"),
            ForeignKeys = true,
            Pooling = false
        }.ToString();
    }

    public async Task<WorkspacePage<WorkspaceCollection>> ListCollectionsAsync(int limit, string? cursor, string? search,
        CancellationToken token)
    {
        ValidateLimit(limit);
        long? after = null;
        if (cursor != null)
        {
            if (!long.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value <= 0)
                throw new ArgumentException("The collection cursor is invalid.", nameof(cursor));
            after = value;
        }
        await using var connection = await OpenAsync(token);
        const string filter = """
            (@search IS NULL OR c.name_key LIKE @search ESCAPE '\' OR EXISTS (
                SELECT 1 FROM collection_memberships m WHERE m.collection_id = c.id
                AND EXISTS (SELECT 1 FROM plans p WHERE p.id = m.plan_id AND p.name_key LIKE @search ESCAPE '\')))
            """;
        using var count = Command(connection, $"SELECT COUNT(*) FROM collections c WHERE {filter}",
            ("@search", SearchPattern(search)));
        var total = Convert.ToInt32(await count.ExecuteScalarAsync(token), CultureInfo.InvariantCulture);
        using var query = Command(connection, $"""
            SELECT c.sequence, c.id, c.name FROM collections c
            WHERE {filter} AND (@after IS NULL OR c.sequence > @after)
            ORDER BY c.sequence LIMIT @limit
            """, ("@search", SearchPattern(search)),
            ("@after", after), ("@limit", limit + 1));
        var rows = new List<(long Sequence, Guid Id, string Name)>();
        await using (var reader = await query.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token))
                rows.Add((reader.GetInt64(0), Guid.Parse(reader.GetString(1)), reader.GetString(2)));
        var more = rows.Count > limit;
        if (more) rows.RemoveAt(limit);
        var memberships = rows.ToDictionary(row => row.Id, _ => new List<Guid>());
        using var members = Command(connection, """
            SELECT collection_id, plan_id FROM collection_memberships
            WHERE collection_id IN (SELECT value FROM json_each(@ids)) ORDER BY rowid
            """, ("@ids", JsonSerializer.Serialize(rows.Select(row => row.Id))));
        await using (var reader = await members.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token))
                memberships[Guid.Parse(reader.GetString(0))].Add(Guid.Parse(reader.GetString(1)));
        return new(rows.Select(row => new WorkspaceCollection(row.Id, row.Name, memberships[row.Id])).ToArray(),
            total, more ? rows[^1].Sequence.ToString(CultureInfo.InvariantCulture) : null);
    }

    public async Task<WorkspaceCollection> GetCollectionAsync(Guid id, CancellationToken token)
    {
        await using var connection = await OpenAsync(token);
        using var query = Command(connection, "SELECT name FROM collections WHERE id = @id", ("@id", id.ToString()));
        var name = await query.ExecuteScalarAsync(token) as string
            ?? throw new KeyNotFoundException("Collection not found.");
        using var members = Command(connection,
            "SELECT plan_id FROM collection_memberships WHERE collection_id = @id ORDER BY rowid", ("@id", id.ToString()));
        var ids = new List<Guid>();
        await using var reader = await members.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) ids.Add(Guid.Parse(reader.GetString(0)));
        return new(id, name, ids);
    }

    public async Task<WorkspacePage<WorkspacePlanSummary>> ListPlansAsync(int limit, string? cursor, string? search,
        Guid? collectionId, bool unfiled, CancellationToken token)
    {
        ValidateLimit(limit);
        if (collectionId.HasValue && unfiled)
            throw new ArgumentException("Choose a collection or Unfiled, not both.");
        var after = ReadCursor(cursor, "plan");
        await using var connection = await OpenAsync(token);
        if (collectionId.HasValue)
        {
            using var exists = Command(connection, "SELECT COUNT(*) FROM collections WHERE id = @id", ("@id", collectionId.ToString()));
            if (Convert.ToInt32(await exists.ExecuteScalarAsync(token), CultureInfo.InvariantCulture) == 0)
                throw new KeyNotFoundException("Collection not found.");
        }
        const string filter = """
            (@collection IS NULL OR m.collection_id = @collection)
            AND (@unfiled = 0 OR m.collection_id IS NULL)
            AND (@search IS NULL OR p.name_key LIKE @search ESCAPE '\' OR p.id LIKE @search ESCAPE '\')
            """;
        using var count = Command(connection, $"SELECT COUNT(*) FROM plans p LEFT JOIN collection_memberships m ON m.plan_id = p.id WHERE {filter}",
            ("@collection", collectionId?.ToString()), ("@unfiled", unfiled), ("@search", SearchPattern(search)));
        var total = Convert.ToInt32(await count.ExecuteScalarAsync(token), CultureInfo.InvariantCulture);
        using var query = Command(connection, $"""
            SELECT p.id, p.updated_at, p.name, m.collection_id, p.sort_ticks FROM plans p
            LEFT JOIN collection_memberships m ON m.plan_id = p.id WHERE {filter}
            AND (@ticks IS NULL OR p.sort_ticks < @ticks OR (p.sort_ticks = @ticks AND p.id < @id))
            ORDER BY p.sort_ticks DESC, p.id DESC LIMIT @limit
            """, ("@collection", collectionId?.ToString()), ("@unfiled", unfiled), ("@search", SearchPattern(search)),
            ("@ticks", after.Ticks), ("@id", after.Id), ("@limit", limit + 1));
        var rows = new List<(WorkspacePlanSummary Plan, long SortTicks)>();
        await using var reader = await query.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            rows.Add((new(Guid.Parse(reader.GetString(0)), DateTimeOffset.Parse(reader.GetString(1), CultureInfo.InvariantCulture),
                reader.GetString(2), reader.IsDBNull(3) ? null : Guid.Parse(reader.GetString(3))), reader.GetInt64(4)));
        var more = rows.Count > limit;
        if (more) rows.RemoveAt(limit);
        return new(rows.Select(row => row.Plan).ToArray(), total,
            more ? WriteCursor(rows[^1].SortTicks, rows[^1].Plan.Id) : null);
    }

    public async Task<WorkspacePlanPreviews> PreviewPlansAsync(IReadOnlyList<Guid> collectionIds, string? search, CancellationToken token)
    {
        await using var connection = await OpenAsync(token);
        var groups = new List<WorkspacePlanPreview>();
        foreach (var id in collectionIds.Distinct().Select(id => (Guid?)id).Prepend(null))
        {
            var planSearch = search;
            if (id.HasValue && !string.IsNullOrWhiteSpace(search))
            {
                using var name = Command(connection, "SELECT name FROM collections WHERE id = @id", ("@id", id.ToString()));
                if (await name.ExecuteScalarAsync(token) is string collectionName &&
                    collectionName.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase))
                    planSearch = null;
            }
            var page = await ListPlansAsync(20, null, planSearch, id, !id.HasValue, token);
            groups.Add(new(id, page.Items, page.TotalCount));
        }
        using var count = Command(connection, "SELECT COUNT(*) FROM plans");
        return new(groups, Convert.ToInt32(await count.ExecuteScalarAsync(token), CultureInfo.InvariantCulture));
    }

    public async Task SavePlanAsync(WorkspacePlan plan, CancellationToken token)
    {
        await using var connection = await OpenAsync(token);
        await SavePlanAsync(connection, null, plan, token);
    }

    private static async Task SavePlanAsync(SqliteConnection connection, SqliteTransaction? transaction, WorkspacePlan plan,
        CancellationToken token)
    {
        using var command = Command(connection, """
            INSERT INTO plans (id, name, name_key, updated_at, updated_ticks, sort_ticks)
            VALUES (@id, @name, @key, @updated, @ticks, @ticks)
            ON CONFLICT(id) DO UPDATE SET name = excluded.name, name_key = excluded.name_key,
                updated_at = excluded.updated_at, updated_ticks = excluded.updated_ticks
            """, ("@id", plan.Id.ToString()), ("@name", plan.Plan.Name), ("@key", plan.Plan.Name.ToUpperInvariant()),
            ("@updated", plan.UpdatedAt.ToString("O")), ("@ticks", plan.UpdatedAt.UtcTicks));
        command.Transaction = transaction;
        await command.ExecuteNonQueryAsync(token);
    }

    public async Task DeletePlanAsync(Guid id, CancellationToken token)
    {
        await using var connection = await OpenAsync(token);
        using var transaction = connection.BeginTransaction();
        using var command = Command(connection, """
            DELETE FROM collection_memberships WHERE plan_id = @id;
            DELETE FROM plans WHERE id = @id;
            """, ("@id", id.ToString()));
        command.Transaction = transaction;
        await command.ExecuteNonQueryAsync(token);
        await transaction.CommitAsync(token);
    }

    public async Task<WorkspaceCollection> SaveCollectionAsync(Guid? id, string name, CancellationToken token)
    {
        await using var connection = await OpenAsync(token);
        var savedId = id ?? Guid.NewGuid();
        using var command = Command(connection, id.HasValue
            ? "UPDATE collections SET name = @name, name_key = @key WHERE id = @id"
            : "INSERT INTO collections (id, name, name_key) VALUES (@id, @name, @key)",
            ("@id", savedId.ToString()), ("@name", name), ("@key", name.ToUpperInvariant()));
        try
        {
            if (await command.ExecuteNonQueryAsync(token) == 0)
                throw new KeyNotFoundException("Collection not found.");
        }
        catch (SqliteException exception) when (exception.SqliteExtendedErrorCode == 2067)
        {
            throw new InvalidOperationException("A collection with this name already exists.", exception);
        }
        return await GetCollectionAsync(savedId, token);
    }

    public async Task DeleteCollectionAsync(Guid id, CancellationToken token)
    {
        await using var connection = await OpenAsync(token);
        using var command = Command(connection, "DELETE FROM collections WHERE id = @id", ("@id", id.ToString()));
        if (await command.ExecuteNonQueryAsync(token) == 0)
            throw new KeyNotFoundException("Collection not found.");
    }

    public async Task SetPlanCollectionAsync(Guid planId, Guid? collectionId, CancellationToken token)
    {
        await using var connection = await OpenAsync(token);
        using var transaction = connection.BeginTransaction();
        using var exists = Command(connection, "SELECT COUNT(*) FROM plans WHERE id = @id", ("@id", planId.ToString()));
        exists.Transaction = transaction;
        if (Convert.ToInt32(await exists.ExecuteScalarAsync(token), CultureInfo.InvariantCulture) == 0)
            throw new KeyNotFoundException("Plan not found.");
        using var command = Command(connection, collectionId.HasValue ? """
            INSERT INTO collection_memberships (plan_id, collection_id) VALUES (@plan, @collection)
            ON CONFLICT(plan_id) DO UPDATE SET collection_id = excluded.collection_id
            """ : "DELETE FROM collection_memberships WHERE plan_id = @plan",
            ("@plan", planId.ToString()), ("@collection", collectionId?.ToString()));
        command.Transaction = transaction;
        try { await command.ExecuteNonQueryAsync(token); }
        catch (SqliteException exception) when (exception.SqliteExtendedErrorCode == 787)
        {
            throw new KeyNotFoundException("Collection not found.", exception);
        }
        await transaction.CommitAsync(token);
    }

    public async Task<IReadOnlyDictionary<Guid, Guid>> GetMembershipsAsync(CancellationToken token)
    {
        await using var connection = await OpenAsync(token);
        using var command = Command(connection, "SELECT plan_id, collection_id FROM collection_memberships");
        var result = new Dictionary<Guid, Guid>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            result.Add(Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)));
        return result;
    }

    public async Task<Guid?> GetPlanCollectionAsync(Guid planId, CancellationToken token)
    {
        await using var connection = await OpenAsync(token);
        using var command = Command(connection, "SELECT collection_id FROM collection_memberships WHERE plan_id = @id",
            ("@id", planId.ToString()));
        return await command.ExecuteScalarAsync(token) is string id ? Guid.Parse(id) : null;
    }

    public async Task<WorkspacePage<WorkspaceRunSummary>> ListRunsAsync(int limit, string? cursor, string? search,
        string? status, CancellationToken token)
    {
        ValidateLimit(limit);
        var after = ReadCursor(cursor, "run");
        await using var connection = await OpenAsync(token);
        const string filter = """
            (@search IS NULL OR name_key LIKE @search ESCAPE '\' OR id LIKE @search ESCAPE '\')
            AND (@status IS NULL OR state = @status)
            """;
        using var count = Command(connection, $"SELECT COUNT(*) FROM runs WHERE {filter}",
            ("@search", SearchPattern(search)), ("@status", string.IsNullOrEmpty(status) ? null : status));
        var total = Convert.ToInt32(await count.ExecuteScalarAsync(token), CultureInfo.InvariantCulture);
        using var query = Command(connection, $"""
            SELECT id, plan_id, name, state, started_at, finished_at, exit_code, dashboard_port, round_names, environment_name
            FROM runs WHERE {filter}
            AND (@ticks IS NULL OR started_ticks < @ticks OR (started_ticks = @ticks AND id < @id))
            ORDER BY started_ticks DESC, id DESC LIMIT @limit
            """, ("@search", SearchPattern(search)), ("@status", string.IsNullOrEmpty(status) ? null : status),
            ("@ticks", after.Ticks), ("@id", after.Id), ("@limit", limit + 1));
        var rows = new List<WorkspaceRunSummary>();
        await using var reader = await query.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) rows.Add(ReadRun(reader));
        var more = rows.Count > limit;
        if (more) rows.RemoveAt(limit);
        return new(rows, total, more ? WriteCursor(rows[^1].StartedAt.UtcTicks, rows[^1].Id) : null);
    }

    public async Task<WorkspaceRunSummary> GetRunAsync(Guid id, CancellationToken token)
    {
        await using var connection = await OpenAsync(token);
        using var command = Command(connection, """
            SELECT id, plan_id, name, state, started_at, finished_at, exit_code, dashboard_port, round_names, environment_name
            FROM runs WHERE id = @id
            """, ("@id", id.ToString()));
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token) ? ReadRun(reader) : throw new KeyNotFoundException("Run not found.");
    }

    public async Task SaveRunAsync(WorkspaceRun run, CancellationToken token)
    {
        await using var connection = await OpenAsync(token);
        await SaveRunAsync(connection, null, run, token);
    }

    public async Task InterruptRunsAsync(CancellationToken token)
    {
        await using var connection = await OpenAsync(token);
        using var command = Command(connection,
            "UPDATE runs SET state = 'Interrupted' WHERE state IN ('Preparing', 'Running', 'Stopping', 'Finalizing')");
        await command.ExecuteNonQueryAsync(token);
    }

    private static WorkspaceRunSummary ReadRun(SqliteDataReader reader) => new(
        Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)), reader.GetString(2), reader.GetString(3),
        DateTimeOffset.Parse(reader.GetString(4), CultureInfo.InvariantCulture),
        reader.IsDBNull(5) ? null : DateTimeOffset.Parse(reader.GetString(5), CultureInfo.InvariantCulture),
        reader.IsDBNull(6) ? null : reader.GetInt32(6), reader.GetInt32(7),
        reader.IsDBNull(8) ? null : JsonSerializer.Deserialize<string[]>(reader.GetString(8), JsonOptions)
            ?? throw new InvalidDataException("The saved run's round selection is empty."),
        reader.IsDBNull(9) ? null : reader.GetString(9));

    private static async Task SaveRunAsync(SqliteConnection connection, SqliteTransaction? transaction,
        WorkspaceRun run, CancellationToken token)
    {
        using var command = Command(connection, """
            INSERT INTO runs (id, plan_id, name, name_key, state, started_at, started_ticks, finished_at,
                exit_code, dashboard_port, round_names, environment_name)
            VALUES (@id, @plan, @name, @key, @state, @started, @ticks, @finished, @exit, @port, @rounds, @environment)
            ON CONFLICT(id) DO UPDATE SET name = excluded.name, name_key = excluded.name_key, state = excluded.state,
                finished_at = excluded.finished_at, exit_code = excluded.exit_code
            """, ("@id", run.Id.ToString()), ("@plan", run.PlanId.ToString()), ("@name", run.Name),
            ("@key", run.Name.ToUpperInvariant()), ("@state", run.State), ("@started", run.StartedAt.ToString("O")),
            ("@ticks", run.StartedAt.UtcTicks), ("@finished", run.FinishedAt?.ToString("O")), ("@exit", run.ExitCode),
            ("@port", run.DashboardPort), ("@rounds", run.RoundNames == null ? null : JsonSerializer.Serialize(run.RoundNames)),
            ("@environment", run.EnvironmentName));
        command.Transaction = transaction;
        await command.ExecuteNonQueryAsync(token);
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken token)
    {
        await InitializeAsync(token);
        var connection = new SqliteConnection(_connectionString);
        try
        {
            await connection.OpenAsync(token);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private async Task InitializeAsync(CancellationToken token)
    {
        if (_initialized) return;
        await _initialization.WaitAsync(token);
        try
        {
            if (_initialized) return;
            await using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync(token);
            using (var schema = Command(connection, """
                PRAGMA journal_mode = WAL;
                CREATE TABLE IF NOT EXISTS metadata_migrations (name TEXT PRIMARY KEY);
                CREATE TABLE IF NOT EXISTS collections (
                    sequence INTEGER PRIMARY KEY AUTOINCREMENT, id TEXT NOT NULL UNIQUE,
                    name TEXT NOT NULL, name_key TEXT NOT NULL UNIQUE);
                CREATE TABLE IF NOT EXISTS collection_memberships (
                    plan_id TEXT PRIMARY KEY, collection_id TEXT NOT NULL REFERENCES collections(id) ON DELETE CASCADE);
                CREATE INDEX IF NOT EXISTS memberships_collection ON collection_memberships(collection_id);
                CREATE TABLE IF NOT EXISTS runs (
                    id TEXT PRIMARY KEY, plan_id TEXT NOT NULL, name TEXT NOT NULL, name_key TEXT NOT NULL,
                    state TEXT NOT NULL, started_at TEXT NOT NULL, started_ticks INTEGER NOT NULL,
                    finished_at TEXT, exit_code INTEGER, dashboard_port INTEGER NOT NULL,
                    round_names TEXT, environment_name TEXT);
                CREATE INDEX IF NOT EXISTS runs_started ON runs(started_ticks DESC, id DESC);
                CREATE INDEX IF NOT EXISTS runs_state_started ON runs(state, started_ticks DESC, id DESC);
                CREATE TABLE IF NOT EXISTS plans (
                    id TEXT PRIMARY KEY, name TEXT NOT NULL, name_key TEXT NOT NULL,
                    updated_at TEXT NOT NULL, updated_ticks INTEGER NOT NULL);
                CREATE INDEX IF NOT EXISTS plans_updated ON plans(updated_ticks DESC, id DESC);
                """))
                await schema.ExecuteNonQueryAsync(token);
            using var transaction = connection.BeginTransaction();
            using var ordered = Command(connection, "SELECT COUNT(*) FROM metadata_migrations WHERE name = 'plan-order-v1'");
            ordered.Transaction = transaction;
            if (Convert.ToInt32(await ordered.ExecuteScalarAsync(token), CultureInfo.InvariantCulture) == 0)
            {
                using var migration = Command(connection, """
                    ALTER TABLE plans ADD COLUMN sort_ticks INTEGER NOT NULL DEFAULT 0;
                    UPDATE plans SET sort_ticks = updated_ticks;
                    CREATE INDEX plans_order ON plans(sort_ticks DESC, id DESC);
                    INSERT INTO metadata_migrations (name) VALUES ('plan-order-v1');
                    """);
                migration.Transaction = transaction;
                await migration.ExecuteNonQueryAsync(token);
            }
            using var imported = Command(connection, "SELECT COUNT(*) FROM metadata_migrations WHERE name = 'legacy-json-v1'");
            imported.Transaction = transaction;
            if (Convert.ToInt32(await imported.ExecuteScalarAsync(token), CultureInfo.InvariantCulture) == 0)
            {
                await ImportLegacyAsync(connection, transaction, token);
                using var marker = Command(connection, "INSERT INTO metadata_migrations (name) VALUES ('legacy-json-v1')");
                marker.Transaction = transaction;
                await marker.ExecuteNonQueryAsync(token);
            }
            using var plansImported = Command(connection, "SELECT COUNT(*) FROM metadata_migrations WHERE name = 'plan-metadata-v1'");
            plansImported.Transaction = transaction;
            if (Convert.ToInt32(await plansImported.ExecuteScalarAsync(token), CultureInfo.InvariantCulture) == 0)
            {
                var plans = Path.Combine(_directory, "plans");
                if (Directory.Exists(plans))
                    foreach (var path in Directory.EnumerateFiles(plans, "*.json"))
                    {
                        token.ThrowIfCancellationRequested();
                        if (!Guid.TryParse(Path.GetFileNameWithoutExtension(path), out var id)) continue;
                        var plan = JsonSerializer.Deserialize<WorkspacePlan>(await File.ReadAllTextAsync(path, token), JsonOptions)
                            ?? throw new InvalidDataException("The saved plan is empty.");
                        if (plan.Id != id) throw new InvalidDataException("The saved plan ID does not match its file.");
                        await SavePlanAsync(connection, transaction, plan, token);
                    }
                using var marker = Command(connection, "INSERT INTO metadata_migrations (name) VALUES ('plan-metadata-v1')");
                marker.Transaction = transaction;
                await marker.ExecuteNonQueryAsync(token);
            }
            await transaction.CommitAsync(token);
            _initialized = true;
        }
        finally { _initialization.Release(); }
    }

    private async Task ImportLegacyAsync(SqliteConnection connection, SqliteTransaction transaction, CancellationToken token)
    {
        var path = Path.Combine(_directory, "collections.json");
        if (File.Exists(path))
        {
            var collections = JsonSerializer.Deserialize<List<WorkspaceCollection>>(await File.ReadAllTextAsync(path, token), JsonOptions)
                ?? throw new InvalidDataException("The saved collections are empty.");
            foreach (var collection in collections)
            {
                using var command = Command(connection, "INSERT INTO collections (id, name, name_key) VALUES (@id, @name, @key)",
                    ("@id", collection.Id.ToString()), ("@name", collection.Name), ("@key", collection.Name.ToUpperInvariant()));
                command.Transaction = transaction;
                await command.ExecuteNonQueryAsync(token);
                foreach (var plan in collection.PlanIds)
                {
                    using var member = Command(connection,
                        "INSERT INTO collection_memberships (plan_id, collection_id) VALUES (@plan, @collection)",
                        ("@plan", plan.ToString()), ("@collection", collection.Id.ToString()));
                    member.Transaction = transaction;
                    await member.ExecuteNonQueryAsync(token);
                }
            }
        }
        var runs = Path.Combine(_directory, "runs");
        if (!Directory.Exists(runs)) return;
        foreach (var directory in Directory.EnumerateDirectories(runs))
        {
            token.ThrowIfCancellationRequested();
            if (!Guid.TryParse(Path.GetFileName(directory), out var id)) continue;
            var metadata = Path.Combine(directory, "run.json");
            if (!File.Exists(metadata)) continue;
            var run = JsonSerializer.Deserialize<WorkspaceRun>(await File.ReadAllTextAsync(metadata, token), JsonOptions)
                ?? throw new InvalidDataException("The saved run is empty.");
            if (run.Id != id) throw new InvalidDataException("The saved run ID does not match its directory.");
            await SaveRunAsync(connection, transaction, run, token);
            var snapshot = Path.Combine(directory, "plan.json");
            if (!File.Exists(snapshot))
                await WorkspaceJsonFile.WriteAsync(snapshot, run.Plan, JsonOptions, token);
        }
    }

    private static SqliteCommand Command(SqliteConnection connection, string sql, params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private static string? SearchPattern(string? search) => string.IsNullOrWhiteSpace(search) ? null
        : $"%{search.Trim().ToUpperInvariant().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_")}%";

    private static (long? Ticks, string? Id) ReadCursor(string? cursor, string resource)
    {
        if (cursor == null) return (null, null);
        string[] parts;
        try { parts = Encoding.UTF8.GetString(Convert.FromBase64String(cursor)).Split(':'); }
        catch (FormatException exception) { throw new ArgumentException($"The {resource} cursor is invalid.", nameof(cursor), exception); }
        if (parts.Length != 2 || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            || ticks < 0 || ticks > DateTimeOffset.MaxValue.UtcTicks || !Guid.TryParseExact(parts[1], "D", out var id))
            throw new ArgumentException($"The {resource} cursor is invalid.", nameof(cursor));
        return (ticks, id.ToString());
    }

    private static string WriteCursor(long ticks, Guid id) => Convert.ToBase64String(Encoding.UTF8.GetBytes(
        $"{ticks.ToString(CultureInfo.InvariantCulture)}:{id:D}"));

    private static void ValidateLimit(int limit)
    {
        if (limit is < 1 or > 50) throw new ArgumentOutOfRangeException(nameof(limit), "Page size must be between 1 and 50.");
    }

    public void Dispose() => _initialization.Dispose();
}
