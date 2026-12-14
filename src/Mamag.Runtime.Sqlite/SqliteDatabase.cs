using Microsoft.Data.Sqlite;
using System.Diagnostics;
using Mamag.Runtime.Sqlite.Persistence;
using Mamag.Runtime.Sqlite.Recovery;

namespace Mamag.Runtime.Sqlite;

/// <summary>
/// Owns the SQLite connection string, the idempotent schema initialization,
/// and connection opening (foreign keys and busy timeout PRAGMAs). Shared by
/// every repository and by other components persisting to the same database
/// path (such as the Agent checkpoint store) so initialization state and
/// pragmas stay consistent.
/// </summary>
public sealed class SqliteDatabase : IZhinuSqliteDatabase, IZhinuSqliteDatabaseRecovery
{
    private readonly string connectionString;
    private readonly string freshConnectionString;
    private readonly SemaphoreSlim initializationLock = new(1, 1);
    private volatile bool initialized;

    public SqliteDatabase(ZhinuSqliteOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        Options = options;
        TimeProvider = options.TimeProvider ?? TimeProvider.System;
        var path = Path.GetFullPath(options.DatabasePath);
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
            Directory.CreateDirectory(directory);
        connectionString = BuildConnectionString(path, options.Pooling);
        freshConnectionString = BuildConnectionString(path, pooling: false);
    }

    public ZhinuSqliteOptions Options { get; }

    public TimeProvider TimeProvider { get; }

    private static string BuildConnectionString(string path, bool pooling) =>
        new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = pooling
        }.ToString();

    public async ValueTask InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (initialized)
            return;
        await initializationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (initialized)
                return;
            using var activity = Options.EnableDetailedDiagnostics
                ? ZhinuSqliteDiagnostics.ActivitySource.StartActivity(
                    ZhinuSqliteDiagnostics.InitializeActivity)
                : null;
            var (connection, databaseVersion) = await SqliteTransientRecovery.ExecuteSchemaVerifyAsync(
                this,
                static (candidate, token) => VerifySchemaCompatibilityAsync(candidate, token),
                cancellationToken).ConfigureAwait(false);
            await using (connection)
            {
                if (Options.EnableWal)
                {
                    await SqliteStoreSupport.ExecuteAsync(
                        connection,
                        null,
                        "PRAGMA journal_mode = WAL;",
                        cancellationToken).ConfigureAwait(false);
                }
                using var schemaTransaction = connection.BeginTransaction(deferred: false);
                try
                {
                    // Schema creation and additive migrations are one durable step.
                    await SqliteStoreSupport.ExecuteAsync(connection, schemaTransaction, Schema, cancellationToken)
                        .ConfigureAwait(false);
                    if (databaseVersion == 5)
                        await MigrateAuthorizationColumnsAsync(connection, schemaTransaction, cancellationToken)
                            .ConfigureAwait(false);
                    if (databaseVersion is 5 or 6)
                        await MigrateAuthorityBindingColumnAsync(connection, schemaTransaction, cancellationToken)
                            .ConfigureAwait(false);
                    if (databaseVersion is 5 or 6 or 7)
                        await MigrateActivityGroupsAsync(connection, schemaTransaction, cancellationToken)
                            .ConfigureAwait(false);
                    if (databaseVersion is 5 or 6 or 7 or 8)
                        await MigrateGroupFanOutAsync(connection, schemaTransaction, cancellationToken)
                            .ConfigureAwait(false);
                    await EnsureGroupFanOutMarkerTriggerAsync(connection, schemaTransaction, cancellationToken)
                        .ConfigureAwait(false);
                    await SqliteStoreSupport.ExecuteAsync(connection, schemaTransaction,
                        "UPDATE zhinu_schema SET version = 10 WHERE id = 1;", cancellationToken).ConfigureAwait(false);
                    await SqliteStoreSupport.ExecuteAsync(connection, schemaTransaction,
                        "CREATE INDEX IF NOT EXISTS ix_workflow_runs_parent ON workflow_runs(parent_run_id);",
                        cancellationToken).ConfigureAwait(false);
                    await SqliteStoreSupport.ExecuteAsync(connection, schemaTransaction,
                        "CREATE INDEX IF NOT EXISTS ix_workflow_runs_name_version ON workflow_runs(workflow_name, workflow_version);",
                        cancellationToken).ConfigureAwait(false);
                    await schemaTransaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    await schemaTransaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                    throw;
                }
                initialized = true;
            }
        }
        finally
        {
            initializationLock.Release();
        }
    }

    public async ValueTask EnsureInitializedAsync(CancellationToken cancellationToken = default)
    {
        if (!initialized)
            await InitializeAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask CheckpointAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await SqliteStoreSupport.ExecuteAsync(
            connection, null, "PRAGMA wal_checkpoint(TRUNCATE);", cancellationToken)
            .ConfigureAwait(false);
    }

    public async ValueTask VacuumAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await SqliteStoreSupport.ExecuteAsync(
            connection, null, "VACUUM;", cancellationToken).ConfigureAwait(false);
    }

    public ValueTask<SqliteConnection> OpenAsync(CancellationToken cancellationToken) =>
        OpenCoreAsync(connectionString, cancellationToken);

    ValueTask<SqliteConnection> IZhinuSqliteDatabaseRecovery.OpenFreshAsync(
        CancellationToken cancellationToken) =>
        OpenCoreAsync(freshConnectionString, cancellationToken);

    private ValueTask<SqliteConnection> OpenCoreAsync(string connectionStringToUse, CancellationToken cancellationToken) =>
        OpenCoreAsync(new SqliteConnection(connectionStringToUse), cancellationToken);

    internal async ValueTask<SqliteConnection> OpenCoreAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        using var activity = Options.EnableDetailedDiagnostics
            ? ZhinuSqliteDiagnostics.ActivitySource.StartActivity(
                ZhinuSqliteDiagnostics.ConnectionOpenActivity,
                ActivityKind.Client)
            : null;
        var started = Stopwatch.GetTimestamp();
        var handedOff = false;
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await SqliteStoreSupport.ExecuteAsync(
                connection, null, "PRAGMA foreign_keys = ON;", cancellationToken)
                .ConfigureAwait(false);
            await SqliteStoreSupport.ExecuteAsync(
                connection, null,
                $"PRAGMA busy_timeout = {(long)Options.BusyTimeout.TotalMilliseconds};",
                cancellationToken).ConfigureAwait(false);
            activity?.SetStatus(ActivityStatusCode.Ok);
            handedOff = true;
            return connection;
        }
        catch (SqliteException exception)
        {
            ZhinuSqliteDiagnostics.ConnectionFailures.Add(1);
            if (exception.SqliteErrorCode is 5 or 6)
                ZhinuSqliteDiagnostics.ConnectionBusy.Add(1);
            activity?.SetStatus(ActivityStatusCode.Error);
            throw;
        }
        finally
        {
            if (!handedOff)
                await connection.DisposeAsync().ConfigureAwait(false);
            ZhinuSqliteDiagnostics.OpenDuration.Record(
                Stopwatch.GetElapsedTime(started).TotalSeconds);
        }
    }

    private static async ValueTask<int> VerifySchemaCompatibilityAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await using var countCommand = SqliteStoreSupport.CreateCommand(connection, null, """
            SELECT COUNT(*) FROM sqlite_master
            WHERE type = 'table' AND name NOT LIKE 'sqlite_%';
            """);
        var tableCount = Convert.ToInt32(
            await countCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
        if (tableCount == 0)
            return ZhinuSqliteSchema.CurrentVersion;

        await using var metadataCommand = SqliteStoreSupport.CreateCommand(connection, null, """
            SELECT COUNT(*) FROM sqlite_master
            WHERE type = 'table' AND name = 'zhinu_schema';
            """);
        var hasMetadata = Convert.ToInt32(
            await metadataCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) == 1;
        if (!hasMetadata)
        {
            throw new ZhinuSchemaCompatibilityException(
                ZhinuSqliteSchema.CurrentVersion,
                databaseVersion: null);
        }

        await using var versionCommand = SqliteStoreSupport.CreateCommand(
            connection, null, "SELECT version FROM zhinu_schema WHERE id = 1;");
        var value = await versionCommand.ExecuteScalarAsync(cancellationToken)
            .ConfigureAwait(false);
        var version = value is null or DBNull ? (int?)null : Convert.ToInt32(value);
        if (version is not (5 or 6 or 7 or 8 or 9 or ZhinuSqliteSchema.CurrentVersion))
        {
            throw new ZhinuSchemaCompatibilityException(
                ZhinuSqliteSchema.CurrentVersion,
                version);
        }
        return version.Value;
    }

    private static async ValueTask MigrateAuthorizationColumnsAsync(
        SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken)
    {
        foreach (var (table, column, definition) in new[]
        {
            ("workflow_runs", "authorization_provider_id", "TEXT NULL"),
            ("workflow_runs", "authorization_binding_id", "TEXT NULL"),
            ("workflow_steps", "authorization_declaration_hash", "TEXT NULL"),
            ("workflow_step_compensations", "authorization_declaration_json", "TEXT NULL")
        })
        {
            await using var inspect = SqliteStoreSupport.CreateCommand(connection, transaction,
                "SELECT COUNT(*) FROM pragma_table_info($table) WHERE name=$column;");
            inspect.Parameters.AddWithValue("$table", table);
            inspect.Parameters.AddWithValue("$column", column);
            var found = Convert.ToInt32(await inspect.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) > 0;
            if (!found)
                await SqliteStoreSupport.ExecuteAsync(connection, transaction,
                    $"ALTER TABLE {table} ADD COLUMN {column} {definition};", cancellationToken).ConfigureAwait(false);
        }
        // Each migration step stamps its own version so a crash between steps
        // resumes at the correct step and failure-injection tests keep working.
        await SqliteStoreSupport.ExecuteAsync(connection, transaction,
            "UPDATE zhinu_schema SET version = 6 WHERE id = 1;", cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Additive v6-&gt;v7 change: the opaque durable authority-subject binding
    /// on runs. Idempotent: existing v7 databases keep their column.
    /// </summary>
    private static async ValueTask MigrateAuthorityBindingColumnAsync(
        SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken)
    {
        await using var inspect = SqliteStoreSupport.CreateCommand(connection, transaction,
            "SELECT COUNT(*) FROM pragma_table_info($table) WHERE name=$column;");
        inspect.Parameters.AddWithValue("$table", "workflow_runs");
        inspect.Parameters.AddWithValue("$column", "authority_subject_binding");
        var found = Convert.ToInt32(await inspect.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) > 0;
        if (!found)
            await SqliteStoreSupport.ExecuteAsync(connection, transaction,
                "ALTER TABLE workflow_runs ADD COLUMN authority_subject_binding TEXT NULL;", cancellationToken)
                .ConfigureAwait(false);
        await SqliteStoreSupport.ExecuteAsync(connection, transaction,
            "UPDATE zhinu_schema SET version = 7 WHERE id = 1;", cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Additive v7-&gt;v8 group manifest, occurrence, and revision membership storage.</summary>
    private static async ValueTask MigrateActivityGroupsAsync(
        SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken)
    {
        await using var inspect = SqliteStoreSupport.CreateCommand(connection, transaction,
            "SELECT COUNT(*) FROM pragma_table_info($table) WHERE name=$column;");
        inspect.Parameters.AddWithValue("$table", "workflow_runs");
        inspect.Parameters.AddWithValue("$column", "group_manifest_digest");
        var found = Convert.ToInt32(await inspect.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) > 0;
        if (!found)
            await SqliteStoreSupport.ExecuteAsync(connection, transaction,
                "ALTER TABLE workflow_runs ADD COLUMN group_manifest_digest TEXT NULL;", cancellationToken)
                .ConfigureAwait(false);
        await SqliteStoreSupport.ExecuteAsync(connection, transaction,
            "UPDATE zhinu_schema SET version = 8 WHERE id = 1;", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Additive v8-&gt;v9 durable grouped fan-out enumeration and closure evidence.</summary>
    private static async ValueTask MigrateGroupFanOutAsync(
        SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken)
    {
        await using var inspect = SqliteStoreSupport.CreateCommand(connection, transaction,
            "SELECT COUNT(*) FROM pragma_table_info($table) WHERE name=$column;");
        inspect.Parameters.AddWithValue("$table", "workflow_runs");
        inspect.Parameters.AddWithValue("$column", "group_fanout_used");
        var found = Convert.ToInt32(await inspect.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) > 0;
        if (!found)
            await SqliteStoreSupport.ExecuteAsync(connection, transaction,
                "ALTER TABLE workflow_runs ADD COLUMN group_fanout_used INTEGER NOT NULL DEFAULT 0 CHECK (group_fanout_used IN (0,1));",
                cancellationToken).ConfigureAwait(false);
        await SqliteStoreSupport.ExecuteAsync(connection, transaction, """
            CREATE TRIGGER IF NOT EXISTS trg_workflow_run_group_fanout_marker_immutable
            BEFORE UPDATE OF group_fanout_used ON workflow_runs
            WHEN OLD.group_fanout_used = 1 AND NEW.group_fanout_used <> 1
            BEGIN SELECT RAISE(ABORT, 'workflow grouped fan-out marker is immutable'); END;
            """, cancellationToken).ConfigureAwait(false);
        await SqliteStoreSupport.ExecuteAsync(connection, transaction,
            "UPDATE zhinu_schema SET version = 9 WHERE id = 1;", cancellationToken).ConfigureAwait(false);
    }

    private static ValueTask EnsureGroupFanOutMarkerTriggerAsync(
        SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken) =>
        SqliteStoreSupport.ExecuteAsync(connection, transaction, """
            CREATE TRIGGER IF NOT EXISTS trg_workflow_run_group_fanout_marker_immutable
            BEFORE UPDATE OF group_fanout_used ON workflow_runs
            WHEN OLD.group_fanout_used = 1 AND NEW.group_fanout_used <> 1
            BEGIN SELECT RAISE(ABORT, 'workflow grouped fan-out marker is immutable'); END;
            """, cancellationToken);

    private static readonly string Schema = $"""
        CREATE TABLE IF NOT EXISTS zhinu_schema
        (
            id INTEGER PRIMARY KEY CHECK (id = 1),
            version INTEGER NOT NULL
        );
        INSERT OR IGNORE INTO zhinu_schema (id, version) VALUES (1, {ZhinuSqliteSchema.CurrentVersion});

        CREATE TABLE IF NOT EXISTS workflow_runs
        (
            id TEXT PRIMARY KEY,
            workflow_name TEXT NOT NULL,
            workflow_version TEXT NOT NULL,
            status INTEGER NOT NULL,
            input_json TEXT NULL,
            input_type TEXT NULL,
            output_json TEXT NULL,
            output_type TEXT NULL,
            error_json TEXT NULL,
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL,
            completed_at TEXT NULL,
            deadline TEXT NULL,
            metadata_json TEXT NULL,
            parent_run_id TEXT NULL,
            source_run_id TEXT NULL,
            trace_id TEXT NULL,
            lease_owner TEXT NULL,
            lease_expires_at TEXT NULL,
            lease_generation INTEGER NOT NULL DEFAULT 1,
            definition_fingerprint TEXT NULL,
            authorization_provider_id TEXT NULL,
            authorization_binding_id TEXT NULL,
            authority_subject_binding TEXT NULL,
            group_manifest_digest TEXT NULL,
            group_fanout_used INTEGER NOT NULL DEFAULT 0 CHECK (group_fanout_used IN (0,1)),
            CHECK (status BETWEEN 0 AND 6),
            CHECK (lease_generation >= 1)
        );
        CREATE INDEX IF NOT EXISTS ix_workflow_runs_runnable
            ON workflow_runs(status, lease_expires_at, created_at);
        CREATE INDEX IF NOT EXISTS ix_workflow_runs_created
            ON workflow_runs(created_at, id);
        CREATE INDEX IF NOT EXISTS ix_workflow_runs_source
            ON workflow_runs(source_run_id);
        CREATE TRIGGER IF NOT EXISTS trg_workflow_run_group_pin_immutable
        BEFORE UPDATE OF group_manifest_digest ON workflow_runs
        WHEN OLD.group_manifest_digest IS NOT NEW.group_manifest_digest
        BEGIN SELECT RAISE(ABORT, 'workflow group manifest pin is immutable'); END;

        CREATE TABLE IF NOT EXISTS workflow_steps
        (
            id TEXT PRIMARY KEY,
            workflow_run_id TEXT NOT NULL,
            step_key TEXT NOT NULL,
            status INTEGER NOT NULL,
            attempt INTEGER NOT NULL,
            input_json TEXT NULL,
            input_type TEXT NULL,
            input_hash TEXT NULL,
            output_json TEXT NULL,
            output_type TEXT NULL,
            error_json TEXT NULL,
            signal_name TEXT NULL,
            created_at TEXT NOT NULL,
            started_at TEXT NULL,
            completed_at TEXT NULL,
            available_at TEXT NULL,
            lease_owner TEXT NULL,
            lease_expires_at TEXT NULL,
            revision INTEGER NOT NULL DEFAULT 1,
            lease_generation INTEGER NOT NULL DEFAULT 1,
            implementation_key TEXT NULL,
            authorization_declaration_hash TEXT NULL,
            UNIQUE(workflow_run_id, step_key, revision),
            CHECK (status BETWEEN 0 AND 5),
            CHECK (attempt >= 0),
            CHECK (revision >= 1),
            CHECK (lease_generation >= 1),
            FOREIGN KEY(workflow_run_id) REFERENCES workflow_runs(id) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS ix_workflow_steps_run
            ON workflow_steps(workflow_run_id, created_at);
        CREATE INDEX IF NOT EXISTS ix_workflow_steps_runnable
            ON workflow_steps(status, available_at, lease_expires_at);
        CREATE INDEX IF NOT EXISTS ix_workflow_steps_current
            ON workflow_steps(workflow_run_id, step_key, revision);
        CREATE UNIQUE INDEX IF NOT EXISTS ux_workflow_steps_group_membership_fk
            ON workflow_steps(workflow_run_id, id, step_key, revision);

        CREATE TABLE IF NOT EXISTS workflow_group_manifests
        (
            workflow_run_id TEXT PRIMARY KEY,
            contract_version INTEGER NOT NULL,
            manifest_digest TEXT NOT NULL,
            canonical_json TEXT NOT NULL,
            CHECK (contract_version >= 1),
            FOREIGN KEY(workflow_run_id) REFERENCES workflow_runs(id) ON DELETE CASCADE
        );
        CREATE TRIGGER IF NOT EXISTS trg_workflow_group_manifest_immutable
        BEFORE UPDATE ON workflow_group_manifests
        BEGIN SELECT RAISE(ABORT, 'workflow group manifests are immutable'); END;

        CREATE TABLE IF NOT EXISTS workflow_group_occurrences
        (
            workflow_run_id TEXT NOT NULL,
            group_occurrence_id TEXT NOT NULL,
            group_key TEXT NOT NULL,
            parent_group_occurrence_id TEXT NULL,
            execution_coordinate TEXT NOT NULL,
            manifest_digest TEXT NOT NULL,
            PRIMARY KEY(workflow_run_id, group_occurrence_id),
            CHECK (length(group_occurrence_id) = 64),
            FOREIGN KEY(workflow_run_id) REFERENCES workflow_runs(id) ON DELETE CASCADE,
            FOREIGN KEY(workflow_run_id, parent_group_occurrence_id)
                REFERENCES workflow_group_occurrences(workflow_run_id, group_occurrence_id) ON DELETE CASCADE
        );
        CREATE TRIGGER IF NOT EXISTS trg_workflow_group_occurrence_immutable
        BEFORE UPDATE ON workflow_group_occurrences
        BEGIN SELECT RAISE(ABORT, 'workflow group occurrences are immutable'); END;
        CREATE INDEX IF NOT EXISTS ix_workflow_group_occurrences_key
            ON workflow_group_occurrences(workflow_run_id, group_key);

        CREATE TABLE IF NOT EXISTS workflow_step_group_memberships
        (
            workflow_run_id TEXT NOT NULL,
            step_id TEXT NOT NULL PRIMARY KEY,
            step_key TEXT NOT NULL,
            step_revision INTEGER NOT NULL,
            group_occurrence_id TEXT NOT NULL,
            role INTEGER NOT NULL,
            CHECK (step_revision >= 1),
            CHECK (role BETWEEN 0 AND 1),
            FOREIGN KEY(workflow_run_id, step_id, step_key, step_revision)
                REFERENCES workflow_steps(workflow_run_id, id, step_key, revision) ON DELETE CASCADE,
            FOREIGN KEY(workflow_run_id, group_occurrence_id)
                REFERENCES workflow_group_occurrences(workflow_run_id, group_occurrence_id) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS ix_workflow_step_group_memberships_run
            ON workflow_step_group_memberships(workflow_run_id, step_key, step_revision);

        CREATE TABLE IF NOT EXISTS workflow_group_fanout_expansions
        (
            workflow_run_id TEXT NOT NULL,
            expansion_id TEXT NOT NULL,
            fan_out_key TEXT NOT NULL,
            boundary_step_id TEXT NOT NULL,
            boundary_step_key TEXT NOT NULL,
            boundary_revision INTEGER NOT NULL,
            plan_digest TEXT NOT NULL,
            canonical_json TEXT NOT NULL,
            item_count INTEGER NOT NULL,
            admitted_generation INTEGER NOT NULL,
            PRIMARY KEY(workflow_run_id, expansion_id),
            UNIQUE(workflow_run_id, fan_out_key, boundary_step_id, boundary_revision),
            CHECK (length(expansion_id) = 64),
            CHECK (length(plan_digest) = 64),
            CHECK (boundary_revision >= 1),
            CHECK (item_count BETWEEN 0 AND 4096),
            CHECK (admitted_generation >= 1),
            FOREIGN KEY(workflow_run_id) REFERENCES workflow_runs(id) ON DELETE CASCADE,
            FOREIGN KEY(workflow_run_id, boundary_step_id, boundary_step_key, boundary_revision)
                REFERENCES workflow_steps(workflow_run_id, id, step_key, revision) ON DELETE CASCADE
        );
        CREATE TRIGGER IF NOT EXISTS trg_workflow_group_fanout_expansion_immutable
        BEFORE UPDATE ON workflow_group_fanout_expansions
        BEGIN SELECT RAISE(ABORT, 'workflow grouped fan-out expansions are immutable'); END;
        CREATE INDEX IF NOT EXISTS ix_workflow_group_fanout_latest
            ON workflow_group_fanout_expansions(workflow_run_id, fan_out_key, boundary_revision DESC);

        CREATE TABLE IF NOT EXISTS workflow_group_fanout_items
        (
            workflow_run_id TEXT NOT NULL,
            expansion_id TEXT NOT NULL,
            item_key TEXT NOT NULL,
            step_key TEXT NOT NULL,
            input_hash TEXT NOT NULL,
            group_occurrence_id TEXT NOT NULL,
            role INTEGER NOT NULL,
            PRIMARY KEY(workflow_run_id, expansion_id, item_key),
            UNIQUE(workflow_run_id, expansion_id, step_key),
            FOREIGN KEY(workflow_run_id, expansion_id)
                REFERENCES workflow_group_fanout_expansions(workflow_run_id, expansion_id) ON DELETE CASCADE,
            FOREIGN KEY(workflow_run_id, group_occurrence_id)
                REFERENCES workflow_group_occurrences(workflow_run_id, group_occurrence_id) ON DELETE CASCADE
        );
        CREATE TRIGGER IF NOT EXISTS trg_workflow_group_fanout_item_immutable
        BEFORE UPDATE ON workflow_group_fanout_items
        BEGIN SELECT RAISE(ABORT, 'workflow grouped fan-out items are immutable'); END;
        CREATE INDEX IF NOT EXISTS ix_workflow_group_fanout_item_occurrence
            ON workflow_group_fanout_items(workflow_run_id, group_occurrence_id, expansion_id);

        CREATE TABLE IF NOT EXISTS workflow_group_fanout_closures
        (
            workflow_run_id TEXT NOT NULL,
            expansion_id TEXT NOT NULL,
            current_steps_json TEXT NOT NULL,
            closure_digest TEXT NOT NULL,
            closure_generation INTEGER NOT NULL,
            completed_at TEXT NOT NULL,
            PRIMARY KEY(workflow_run_id, expansion_id, closure_digest),
            CHECK (length(closure_digest) = 64),
            CHECK (closure_generation >= 1),
            FOREIGN KEY(workflow_run_id, expansion_id)
                REFERENCES workflow_group_fanout_expansions(workflow_run_id, expansion_id) ON DELETE CASCADE
        );
        CREATE TRIGGER IF NOT EXISTS trg_workflow_group_fanout_closure_immutable
        BEFORE UPDATE ON workflow_group_fanout_closures
        BEGIN SELECT RAISE(ABORT, 'workflow grouped fan-out closure proofs are immutable'); END;

        CREATE TABLE IF NOT EXISTS workflow_group_fanout_retirements
        (
            workflow_run_id TEXT NOT NULL,
            expansion_id TEXT NOT NULL,
            replacement_expansion_id TEXT NOT NULL,
            lease_generation INTEGER NOT NULL CHECK (lease_generation >= 1),
            retired_at TEXT NOT NULL,
            PRIMARY KEY(workflow_run_id, expansion_id),
            UNIQUE(workflow_run_id, replacement_expansion_id),
            CHECK (expansion_id <> replacement_expansion_id),
            FOREIGN KEY(workflow_run_id, expansion_id)
                REFERENCES workflow_group_fanout_expansions(workflow_run_id, expansion_id) ON DELETE CASCADE,
            FOREIGN KEY(workflow_run_id, replacement_expansion_id)
                REFERENCES workflow_group_fanout_expansions(workflow_run_id, expansion_id) ON DELETE CASCADE
        );
        CREATE TRIGGER IF NOT EXISTS trg_workflow_group_fanout_retirement_immutable
        BEFORE UPDATE ON workflow_group_fanout_retirements
        BEGIN SELECT RAISE(ABORT, 'workflow grouped fan-out retirements are immutable'); END;

        CREATE TABLE IF NOT EXISTS workflow_step_dependencies
        (
            run_id TEXT NOT NULL,
            step_key TEXT NOT NULL,
            depends_on_step_key TEXT NOT NULL,
            created_at TEXT NOT NULL,
            PRIMARY KEY (run_id, step_key, depends_on_step_key),
            CHECK (step_key <> depends_on_step_key),
            FOREIGN KEY(run_id) REFERENCES workflow_runs(id) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS ix_workflow_step_dependencies_key
            ON workflow_step_dependencies(run_id, step_key);
        CREATE INDEX IF NOT EXISTS ix_workflow_step_dependencies_depends_on
            ON workflow_step_dependencies(run_id, depends_on_step_key);

        CREATE TABLE IF NOT EXISTS workflow_artifacts
        (
            id TEXT PRIMARY KEY,
            workflow_run_id TEXT NOT NULL,
            name TEXT NOT NULL,
            revision INTEGER NOT NULL,
            artifact_type TEXT NOT NULL,
            artifact_version TEXT NULL,
            location TEXT NOT NULL,
            content_hash TEXT NULL,
            metadata_json TEXT NULL,
            producer_step_key TEXT NULL,
            producer_step_revision INTEGER NULL,
            effective_inputs_hash TEXT NULL,
            producer_semantics TEXT NULL,
            created_at TEXT NOT NULL,
            UNIQUE(workflow_run_id, name, revision),
            CHECK (revision >= 1),
            FOREIGN KEY(workflow_run_id) REFERENCES workflow_runs(id) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS ix_workflow_artifacts_run
            ON workflow_artifacts(workflow_run_id, name, revision);
        CREATE INDEX IF NOT EXISTS ix_workflow_artifacts_created
            ON workflow_artifacts(workflow_run_id, created_at, name, revision);
        CREATE INDEX IF NOT EXISTS ix_workflow_artifacts_producer
            ON workflow_artifacts(workflow_run_id, producer_step_key,
                producer_step_revision);

        CREATE TABLE IF NOT EXISTS workflow_artifact_invalidations
        (
            invalidation_id TEXT PRIMARY KEY,
            artifact_id TEXT NOT NULL,
            kind INTEGER NOT NULL,
            reason TEXT NULL,
            actor TEXT NULL,
            created_at TEXT NOT NULL,
            CHECK (kind BETWEEN 0 AND 1),
            FOREIGN KEY(artifact_id) REFERENCES workflow_artifacts(id) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS ix_workflow_artifact_invalidations_artifact
            ON workflow_artifact_invalidations(artifact_id, created_at);

        CREATE TABLE IF NOT EXISTS workflow_waits
        (
            wait_id TEXT PRIMARY KEY,
            workflow_run_id TEXT NOT NULL,
            step_key TEXT NOT NULL,
            step_revision INTEGER NOT NULL,
            step_id TEXT NOT NULL,
            kind INTEGER NOT NULL,
            signal_name TEXT NULL,
            child_run_id TEXT NULL,
            deadline_at TEXT NULL,
            available_at TEXT NULL,
            status INTEGER NOT NULL,
            lease_generation INTEGER NOT NULL,
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL,
            CHECK (kind BETWEEN 0 AND 3),
            CHECK (status BETWEEN 0 AND 3),
            CHECK (step_revision >= 1),
            CHECK (lease_generation >= 1),
            FOREIGN KEY(workflow_run_id) REFERENCES workflow_runs(id) ON DELETE CASCADE
        );
        CREATE UNIQUE INDEX IF NOT EXISTS ux_workflow_waits_key
            ON workflow_waits(workflow_run_id, step_key);
        CREATE INDEX IF NOT EXISTS ix_workflow_waits_status
            ON workflow_waits(status, available_at, workflow_run_id);
        CREATE INDEX IF NOT EXISTS ix_workflow_waits_signal
            ON workflow_waits(workflow_run_id, signal_name, status);
        CREATE INDEX IF NOT EXISTS ix_workflow_waits_child
            ON workflow_waits(child_run_id, status);

        CREATE TABLE IF NOT EXISTS workflow_event_consumers
        (
            consumer_id TEXT NOT NULL,
            workflow_run_id TEXT NOT NULL,
            last_sequence INTEGER NOT NULL,
            updated_at TEXT NOT NULL,
            PRIMARY KEY (consumer_id, workflow_run_id),
            CHECK (last_sequence >= 0),
            FOREIGN KEY(workflow_run_id) REFERENCES workflow_runs(id) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS ix_workflow_event_consumers_run
            ON workflow_event_consumers(workflow_run_id, last_sequence);

        CREATE TABLE IF NOT EXISTS workflow_events
        (
            sequence INTEGER PRIMARY KEY AUTOINCREMENT,
            workflow_run_id TEXT NOT NULL,
            step_key TEXT NULL,
            event_type TEXT NOT NULL,
            timestamp TEXT NOT NULL,
            attempt INTEGER NULL,
            data_json TEXT NULL,
            FOREIGN KEY(workflow_run_id) REFERENCES workflow_runs(id) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS ix_workflow_events_run_sequence
            ON workflow_events(workflow_run_id, sequence);

        CREATE TABLE IF NOT EXISTS workflow_signals
        (
            id TEXT PRIMARY KEY,
            workflow_run_id TEXT NOT NULL,
            signal_name TEXT NOT NULL,
            data_json TEXT NULL,
            delivered_step_id TEXT NULL,
            created_at TEXT NOT NULL,
            FOREIGN KEY(workflow_run_id) REFERENCES workflow_runs(id) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS ix_workflow_signals_run_name
            ON workflow_signals(workflow_run_id, signal_name, delivered_step_id, created_at);

        CREATE TABLE IF NOT EXISTS workflow_step_compensations
        (
            id TEXT PRIMARY KEY,
            workflow_run_id TEXT NOT NULL,
            step_key TEXT NOT NULL,
            revision INTEGER NOT NULL,
            compensation_name TEXT NOT NULL,
            status INTEGER NOT NULL,
            attempt INTEGER NOT NULL,
            input_json TEXT NULL,
            input_type TEXT NULL,
            output_json TEXT NULL,
            error_json TEXT NULL,
            retry_policy_json TEXT NULL,
            timeout_ticks INTEGER NULL,
            available_at TEXT NULL,
            timeout_at TEXT NULL,
            lease_owner TEXT NULL,
            lease_expires_at TEXT NULL,
            lease_generation INTEGER NOT NULL DEFAULT 1,
            started_at TEXT NULL,
            completed_at TEXT NULL,
            created_at TEXT NOT NULL,
            actor TEXT NULL,
            reason TEXT NULL,
            idempotency_key TEXT NULL,
            authorization_declaration_json TEXT NULL,
            UNIQUE(workflow_run_id, step_key, revision),
            CHECK (status BETWEEN 0 AND 4),
            CHECK (attempt >= 0),
            FOREIGN KEY(workflow_run_id) REFERENCES workflow_runs(id) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS ix_workflow_step_compensations_run
            ON workflow_step_compensations(workflow_run_id, step_key);

        CREATE TABLE IF NOT EXISTS workflow_run_operations
        (
            operation_id TEXT PRIMARY KEY,
            workflow_run_id TEXT NOT NULL,
            operation_type TEXT NOT NULL,
            status INTEGER NOT NULL,
            payload_json TEXT NULL,
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL,
            completed_at TEXT NULL,
            CHECK (status BETWEEN 0 AND 5),
            FOREIGN KEY(workflow_run_id) REFERENCES workflow_runs(id) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS ix_workflow_run_operations_run
            ON workflow_run_operations(workflow_run_id, status, created_at);

        CREATE TABLE IF NOT EXISTS workflow_external_operations
        (
            operation_id TEXT PRIMARY KEY,
            workflow_run_id TEXT NOT NULL,
            step_id TEXT NULL,
            step_key TEXT NULL,
            step_revision INTEGER NULL,
            attempt INTEGER NULL,
            idempotency_key TEXT NULL,
            provider TEXT NOT NULL,
            external_id TEXT NULL,
            owner TEXT NULL,
            lease_generation INTEGER NOT NULL,
            status INTEGER NOT NULL,
            recovery_intent TEXT NOT NULL,
            payload_json TEXT NULL,
            error TEXT NULL,
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL,
            completed_at TEXT NULL,
            CHECK (status BETWEEN 0 AND 4),
            CHECK (lease_generation >= 1),
            FOREIGN KEY(workflow_run_id) REFERENCES workflow_runs(id) ON DELETE CASCADE
        );
        CREATE UNIQUE INDEX IF NOT EXISTS ux_workflow_external_operations_idempotency
            ON workflow_external_operations(workflow_run_id, idempotency_key)
            WHERE idempotency_key IS NOT NULL;
        CREATE INDEX IF NOT EXISTS ix_workflow_external_operations_run
            ON workflow_external_operations(workflow_run_id, status, created_at);

        CREATE TABLE IF NOT EXISTS workflow_instances
        (
            instance_id TEXT PRIMARY KEY,
            created_at TEXT NOT NULL,
            metadata_json TEXT NULL
        );

        CREATE TABLE IF NOT EXISTS workflow_generations
        (
            generation_id TEXT PRIMARY KEY,
            instance_id TEXT NOT NULL,
            ordinal INTEGER NOT NULL,
            workflow_run_id TEXT NOT NULL,
            plan_revision TEXT NULL,
            execution_fingerprint TEXT NULL,
            status INTEGER NOT NULL,
            predecessor_generation_id TEXT NULL,
            created_at TEXT NOT NULL,
            activated_at TEXT NULL,
            superseded_at TEXT NULL,
            activation_preview_json TEXT NULL,
            CHECK (status BETWEEN 0 AND 5),
            CHECK (ordinal >= 1),
            FOREIGN KEY(instance_id) REFERENCES workflow_instances(instance_id) ON DELETE CASCADE,
            FOREIGN KEY(workflow_run_id) REFERENCES workflow_runs(id) ON DELETE CASCADE
        );
        CREATE UNIQUE INDEX IF NOT EXISTS ux_workflow_generations_ordinal
            ON workflow_generations(instance_id, ordinal);
        CREATE UNIQUE INDEX IF NOT EXISTS ux_workflow_generations_active
            ON workflow_generations(instance_id)
            WHERE status IN (2, 5);
        CREATE INDEX IF NOT EXISTS ix_workflow_generations_run
            ON workflow_generations(workflow_run_id, ordinal);

        CREATE TABLE IF NOT EXISTS workflow_generation_dispositions
        (
            disposition_id TEXT PRIMARY KEY,
            generation_id TEXT NOT NULL,
            disposition INTEGER NOT NULL,
            reason TEXT NULL,
            actor TEXT NULL,
            created_at TEXT NOT NULL,
            CHECK (disposition BETWEEN 0 AND 2),
            FOREIGN KEY(generation_id) REFERENCES workflow_generations(generation_id) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS ix_workflow_generation_dispositions_generation
            ON workflow_generation_dispositions(generation_id, created_at);

        CREATE TABLE IF NOT EXISTS workflow_authorization_checkpoints
        (
            workflow_run_id TEXT NOT NULL,
            claim_id TEXT NOT NULL,
            is_compensation INTEGER NOT NULL,
            step_key TEXT NOT NULL,
            revision INTEGER NOT NULL,
            lease_generation INTEGER NOT NULL,
            provider_id TEXT NOT NULL,
            binding_id TEXT NOT NULL,
            declaration_hash TEXT NOT NULL,
            context_hash TEXT NOT NULL,
            authorization_request_id TEXT NOT NULL,
            approval_request_id TEXT NULL,
            decision INTEGER NOT NULL,
            ready INTEGER NOT NULL DEFAULT 0,
            context_json TEXT NOT NULL,
            result_json TEXT NOT NULL,
            created_at TEXT NOT NULL,
            PRIMARY KEY(workflow_run_id, claim_id, is_compensation),
            CHECK (is_compensation IN (0,1)),
            CHECK (decision BETWEEN 0 AND 4),
            CHECK (ready IN (0,1)),
            FOREIGN KEY(workflow_run_id) REFERENCES workflow_runs(id) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS ix_workflow_authorization_parked
            ON workflow_authorization_checkpoints(workflow_run_id, ready, decision);

        CREATE TABLE IF NOT EXISTS workflow_authorization_evidence
        (
            sequence INTEGER PRIMARY KEY AUTOINCREMENT,
            workflow_run_id TEXT NOT NULL,
            claim_id TEXT NOT NULL,
            is_compensation INTEGER NOT NULL,
            step_key TEXT NOT NULL,
            revision INTEGER NOT NULL,
            lease_generation INTEGER NOT NULL,
            attempt INTEGER NOT NULL,
            provider_id TEXT NOT NULL,
            binding_id TEXT NOT NULL,
            declaration_hash TEXT NOT NULL,
            context_hash TEXT NOT NULL,
            authorization_request_id TEXT NOT NULL,
            decision INTEGER NOT NULL,
            context_json TEXT NOT NULL,
            result_json TEXT NOT NULL,
            committed_at TEXT NOT NULL,
            FOREIGN KEY(workflow_run_id) REFERENCES workflow_runs(id) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS ix_workflow_authorization_evidence_claim
            ON workflow_authorization_evidence(workflow_run_id, claim_id, is_compensation, sequence);
        CREATE UNIQUE INDEX IF NOT EXISTS ux_workflow_authorization_request
            ON workflow_authorization_evidence(workflow_run_id, authorization_request_id);

        CREATE TABLE IF NOT EXISTS workflow_authorization_wake_receipts
        (
            workflow_run_id TEXT NOT NULL,
            authorization_request_id TEXT NOT NULL,
            approval_request_id TEXT NOT NULL,
            provider_id TEXT NOT NULL,
            binding_id TEXT NOT NULL,
            context_hash TEXT NOT NULL,
            accepted INTEGER NOT NULL,
            created_at TEXT NOT NULL,
            PRIMARY KEY(workflow_run_id, authorization_request_id, approval_request_id),
            FOREIGN KEY(workflow_run_id) REFERENCES workflow_runs(id) ON DELETE CASCADE
        );

        CREATE TABLE IF NOT EXISTS workflow_authorization_dispatches
        (
            workflow_run_id TEXT NOT NULL,
            claim_id TEXT NOT NULL,
            is_compensation INTEGER NOT NULL,
            last_started_attempt INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY(workflow_run_id, claim_id, is_compensation),
            CHECK (last_started_attempt >= 0),
            FOREIGN KEY(workflow_run_id) REFERENCES workflow_runs(id) ON DELETE CASCADE
        );
        """;
}
