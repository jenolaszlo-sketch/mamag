using System.Text.Json;
using System.Collections.ObjectModel;
using Microsoft.Data.Sqlite;
using Mamag.Runtime.Sqlite.Persistence.Workflows;

namespace Mamag.Runtime.Sqlite.Persistence.Artifacts;

internal sealed class SqliteArtifactRepository(IZhinuSqliteDatabase factory) :
    IWorkflowArtifactRepository
{
    private readonly InsertEventCommand insertEvent = new();
    private const string Columns = """
        id, workflow_run_id, name, revision, artifact_type, artifact_version,
        location, content_hash, metadata_json, producer_step_key,
        producer_step_revision, effective_inputs_hash, producer_semantics,
        created_at
        """;

    public async ValueTask<ArtifactPublicationResult> PublishArtifactAsync(
        ArtifactPublicationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        Validate(request);
        await factory.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await factory.OpenAsync(cancellationToken)
            .ConfigureAwait(false);
        using var transaction = connection.BeginTransaction(deferred: false);

        string? effectiveInputsHash = null;
        string? producerSemantics = null;
        if (request.StepExecutionId is { } stepId)
            (effectiveInputsHash, producerSemantics) = await VerifyProducerAsync(
                connection, transaction, request, stepId, cancellationToken)
                .ConfigureAwait(false);

        var metadataJson = SerializeMetadata(request.Artifact.Metadata);
        var existing = await GetInPublicationScopeAsync(
            connection, transaction, request, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            if (Equivalent(existing, request.Artifact, metadataJson))
                return new ArtifactPublicationResult
                {
                    Artifact = existing,
                    Created = false
                };
            throw new WorkflowStateException(
                $"Artifact '{request.Artifact.Name}' was already published with different " +
                "data in this execution scope.");
        }

        var revision = await GetNextRevisionAsync(
            connection, transaction, request.WorkflowRunId, request.Artifact.Name,
            cancellationToken).ConfigureAwait(false);
        var result = new WorkflowArtifactReference
        {
            Id = Guid.NewGuid(),
            WorkflowRunId = request.WorkflowRunId,
            Name = request.Artifact.Name,
            Revision = revision,
            ArtifactType = request.Artifact.ArtifactType,
            ArtifactVersion = request.Artifact.ArtifactVersion,
            Location = request.Artifact.Location,
            ContentHash = request.Artifact.ContentHash,
            Metadata = SnapshotMetadata(request.Artifact.Metadata),
            ProducerStepKey = request.ProducerStepKey,
            ProducerStepRevision = request.ProducerStepRevision,
            EffectiveInputsHash = effectiveInputsHash,
            ProducerSemantics = producerSemantics,
            CreatedAt = request.Now
        };
        await InsertAsync(connection, transaction, result, metadataJson, cancellationToken)
            .ConfigureAwait(false);
        var @event = await insertEvent.ExecuteAsync(
            connection,
            transaction,
            request.WorkflowRunId,
            request.ProducerStepKey,
            WorkflowEventTypes.ArtifactPublished,
            request.Now,
            null,
            JsonSerializer.Serialize(result, SqliteStoreSupport.SerializerOptions),
            cancellationToken).ConfigureAwait(false);
        transaction.Commit();
        return new ArtifactPublicationResult
        {
            Artifact = result,
            Event = @event,
            Created = true
        };
    }

    public async ValueTask<WorkflowArtifactReference?> GetArtifactAsync(
        Guid artifactId,
        CancellationToken cancellationToken = default)
    {
        await factory.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await factory.OpenAsync(cancellationToken)
            .ConfigureAwait(false);
        await using var command = SqliteStoreSupport.CreateCommand(
            connection, null, $"SELECT {Columns} FROM workflow_artifacts WHERE id = $id;");
        command.Parameters.AddWithValue("$id", SqliteStoreSupport.Format(artifactId));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken)
            .ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? Read(reader)
            : null;
    }

    public async ValueTask<IReadOnlyList<WorkflowArtifactReference>> GetArtifactsAsync(
        Guid workflowRunId,
        CancellationToken cancellationToken = default)
    {
        await factory.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await factory.OpenAsync(cancellationToken)
            .ConfigureAwait(false);
        return await GetArtifactsAsync(connection, null, workflowRunId, cancellationToken)
            .ConfigureAwait(false);
    }

    internal async ValueTask<IReadOnlyList<WorkflowArtifactReference>> GetArtifactsAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        Guid workflowRunId,
        CancellationToken cancellationToken)
    {
        await using var command = SqliteStoreSupport.CreateCommand(
            connection, transaction,
            $"SELECT {Columns} FROM workflow_artifacts " +
            "WHERE workflow_run_id = $run ORDER BY created_at, name, revision;");
        command.Parameters.AddWithValue("$run", SqliteStoreSupport.Format(workflowRunId));
        var results = new List<WorkflowArtifactReference>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken)
            .ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            results.Add(Read(reader));
        return results;
    }

    public async ValueTask<IReadOnlyList<WorkflowArtifactReference>> QueryArtifactsAsync(
        Guid workflowRunId,
        ArtifactQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        query.Validate();
        await factory.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await factory.OpenAsync(cancellationToken)
            .ConfigureAwait(false);
        var conditions = new List<string> { "workflow_run_id = $run" };
        if (query.Name is not null)
            conditions.Add("name = $name");
        if (query.ArtifactType is not null)
            conditions.Add("artifact_type = $type");
        if (query.ProducerStepKey is not null)
            conditions.Add("producer_step_key = $stepKey");
        if (query.AfterId is not null)
        {
            var cursorCreated = await GetCreatedAtAsync(connection, query.AfterId.Value, cancellationToken)
                .ConfigureAwait(false);
            if (cursorCreated is null)
                throw new WorkflowNotFoundException($"Artifact '{query.AfterId:D}' does not exist.");
            conditions.Add("((created_at > $cursorCreated) OR (created_at = $cursorCreated AND id > $cursorId))");
            var where = string.Join(" AND ", conditions);
            var sqlCursor = $"""
                SELECT {Columns} FROM workflow_artifacts
                WHERE {where}
                ORDER BY created_at, id
                LIMIT $limit;
                """;
            await using var cmdCursor = SqliteStoreSupport.CreateCommand(connection, null, sqlCursor);
            cmdCursor.Parameters.AddWithValue("$run", SqliteStoreSupport.Format(workflowRunId));
            if (query.Name is not null) cmdCursor.Parameters.AddWithValue("$name", query.Name);
            if (query.ArtifactType is not null) cmdCursor.Parameters.AddWithValue("$type", query.ArtifactType);
            if (query.ProducerStepKey is not null) cmdCursor.Parameters.AddWithValue("$stepKey", query.ProducerStepKey);
            cmdCursor.Parameters.AddWithValue("$cursorCreated", SqliteStoreSupport.FormatTimestamp(cursorCreated.Value));
            cmdCursor.Parameters.AddWithValue("$cursorId", SqliteStoreSupport.Format(query.AfterId.Value));
            cmdCursor.Parameters.AddWithValue("$limit", query.Limit);
            var resultsCursor = new List<WorkflowArtifactReference>();
            await using var readerCursor = await cmdCursor.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await readerCursor.ReadAsync(cancellationToken).ConfigureAwait(false))
                resultsCursor.Add(Read(readerCursor));
            return resultsCursor;
        }
        var whereClause = string.Join(" AND ", conditions);
        var sql = $"""
            SELECT {Columns} FROM workflow_artifacts
            WHERE {whereClause}
            ORDER BY created_at, name, revision
            LIMIT $limit OFFSET $offset;
            """;
        await using var command = SqliteStoreSupport.CreateCommand(connection, null, sql);
        command.Parameters.AddWithValue("$run", SqliteStoreSupport.Format(workflowRunId));
        if (query.Name is not null)
            command.Parameters.AddWithValue("$name", query.Name);
        if (query.ArtifactType is not null)
            command.Parameters.AddWithValue("$type", query.ArtifactType);
        if (query.ProducerStepKey is not null)
            command.Parameters.AddWithValue("$stepKey", query.ProducerStepKey);
        command.Parameters.AddWithValue("$limit", query.Limit);
        command.Parameters.AddWithValue("$offset", query.Offset);
        var results = new List<WorkflowArtifactReference>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken)
            .ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            results.Add(Read(reader));
        return results;
    }

    private static async ValueTask<DateTimeOffset?> GetCreatedAtAsync(
        SqliteConnection connection, Guid id, CancellationToken ct)
    {
        await using var cmd = SqliteStoreSupport.CreateCommand(connection, null,
            "SELECT created_at FROM workflow_artifacts WHERE id = $id;");
        cmd.Parameters.AddWithValue("$id", SqliteStoreSupport.Format(id));
        var val = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return val is null or DBNull ? null : SqliteStoreSupport.ParseTimestamp((string)val);
    }

    public async ValueTask<WorkflowArtifactReference?> GetLatestArtifactAsync(
        Guid workflowRunId,
        string name,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        await factory.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await factory.OpenAsync(cancellationToken)
            .ConfigureAwait(false);
        await using var command = SqliteStoreSupport.CreateCommand(connection, null, $"""
            SELECT {Columns} FROM workflow_artifacts
            WHERE workflow_run_id = $run AND name = $name
                AND NOT EXISTS (
                    SELECT 1 FROM workflow_artifact_invalidations
                    WHERE artifact_id = workflow_artifacts.id
                        AND kind = $tombstone)
            ORDER BY revision DESC
            LIMIT 1;
            """);
        command.Parameters.AddWithValue("$run", SqliteStoreSupport.Format(workflowRunId));
        command.Parameters.AddWithValue("$name", name);
        command.Parameters.AddWithValue("$tombstone", (int)ArtifactInvalidationKind.Artifact);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken)
            .ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? Read(reader)
            : null;
    }

    public async ValueTask<ArtifactInvalidation> InvalidateArtifactAsync(
        Guid artifactId,
        ArtifactInvalidationKind kind,
        string? reason,
        string? actor,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(kind))
            throw new ArgumentOutOfRangeException(nameof(kind));
        await factory.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await factory.OpenAsync(cancellationToken)
            .ConfigureAwait(false);
        using var transaction = connection.BeginTransaction(deferred: false);
        var artifact = await ReadInTransactionAsync(
                connection, transaction, artifactId, cancellationToken)
            .ConfigureAwait(false) ?? throw new WorkflowNotFoundException(
                $"Artifact '{artifactId:D}' does not exist.");
        var invalidation = new ArtifactInvalidation
        {
            InvalidationId = Guid.NewGuid(),
            ArtifactId = artifactId,
            Kind = kind,
            Reason = reason,
            Actor = actor,
            CreatedAt = now
        };
        await using var command = SqliteStoreSupport.CreateCommand(connection, transaction, """
            INSERT INTO workflow_artifact_invalidations
                (invalidation_id, artifact_id, kind, reason, actor, created_at)
            VALUES
                ($id, $artifact, $kind, $reason, $actor, $created);
            """);
        command.Parameters.AddWithValue("$id", SqliteStoreSupport.Format(invalidation.InvalidationId));
        command.Parameters.AddWithValue("$artifact", SqliteStoreSupport.Format(artifactId));
        command.Parameters.AddWithValue("$kind", (int)kind);
        command.Parameters.AddWithValue("$reason", SqliteStoreSupport.DbValue(reason));
        command.Parameters.AddWithValue("$actor", SqliteStoreSupport.DbValue(actor));
        command.Parameters.AddWithValue("$created", SqliteStoreSupport.FormatTimestamp(now));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        _ = await insertEvent.ExecuteAsync(
            connection,
            transaction,
            artifact.WorkflowRunId,
            artifact.ProducerStepKey,
            WorkflowEventTypes.ArtifactInvalidated,
            now,
            null,
            JsonSerializer.Serialize(invalidation, SqliteStoreSupport.SerializerOptions),
            cancellationToken).ConfigureAwait(false);
        transaction.Commit();
        return invalidation;
    }

    public async ValueTask<IReadOnlyList<ArtifactInvalidation>> GetInvalidationsAsync(
        Guid artifactId,
        CancellationToken cancellationToken = default)
    {
        await factory.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await factory.OpenAsync(cancellationToken)
            .ConfigureAwait(false);
        await using var command = SqliteStoreSupport.CreateCommand(connection, null, """
            SELECT invalidation_id, artifact_id, kind, reason, actor, created_at
            FROM workflow_artifact_invalidations
            WHERE artifact_id = $artifact
            ORDER BY rowid;
            """);
        command.Parameters.AddWithValue("$artifact", SqliteStoreSupport.Format(artifactId));
        var results = new List<ArtifactInvalidation>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken)
            .ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            results.Add(ReadInvalidation(reader));
        return results;
    }

    private async ValueTask<WorkflowArtifactReference?> ReadInTransactionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid artifactId,
        CancellationToken cancellationToken)
    {
        await using var command = SqliteStoreSupport.CreateCommand(
            connection, transaction,
            $"SELECT {Columns} FROM workflow_artifacts WHERE id = $id;");
        command.Parameters.AddWithValue("$id", SqliteStoreSupport.Format(artifactId));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken)
            .ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? Read(reader)
            : null;
    }

    private static ArtifactInvalidation ReadInvalidation(SqliteDataReader reader) => new()
    {
        InvalidationId = Guid.Parse(reader.GetString(0)),
        ArtifactId = Guid.Parse(reader.GetString(1)),
        Kind = ReadInvalidationKind(reader.GetInt32(2)),
        Reason = SqliteStoreSupport.GetNullableString(reader, 3),
        Actor = SqliteStoreSupport.GetNullableString(reader, 4),
        CreatedAt = SqliteStoreSupport.ParseTimestamp(reader.GetString(5))
    };

    private static ArtifactInvalidationKind ReadInvalidationKind(int value) =>
        Enum.IsDefined((ArtifactInvalidationKind)value)
            ? (ArtifactInvalidationKind)value
            : throw new WorkflowStateException(
                $"Stored artifact invalidation kind '{value}' is not supported.");

    private static async ValueTask<(string? EffectiveInputsHash, string? ProducerSemantics)>
        VerifyProducerAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ArtifactPublicationRequest request,
        Guid stepId,
        CancellationToken cancellationToken)
    {
        await using var producerCommand = SqliteStoreSupport.CreateCommand(connection, transaction, """
            SELECT revision, lease_owner, lease_generation, input_hash, implementation_key
            FROM workflow_steps
            WHERE id = $id AND workflow_run_id = $run AND step_key = $key
                AND revision = $revision;
            """);
        producerCommand.Parameters.AddWithValue("$id", SqliteStoreSupport.Format(stepId));
        producerCommand.Parameters.AddWithValue("$run", SqliteStoreSupport.Format(request.WorkflowRunId));
        producerCommand.Parameters.AddWithValue("$key", request.ProducerStepKey!);
        producerCommand.Parameters.AddWithValue("$revision", request.ProducerStepRevision!.Value);
        int revision;
        string? leaseOwner;
        long leaseGeneration;
        string? effectiveInputsHash;
        string? producerSemantics;
        await using (var producerReader = await producerCommand.ExecuteReaderAsync(cancellationToken)
            .ConfigureAwait(false))
        {
            if (!await producerReader.ReadAsync(cancellationToken).ConfigureAwait(false))
                throw new WorkflowStateException("The artifact producer step revision does not exist.");
            revision = producerReader.GetInt32(0);
            leaseOwner = producerReader.IsDBNull(1) ? null : producerReader.GetString(1);
            leaseGeneration = producerReader.GetInt64(2);
            effectiveInputsHash = producerReader.IsDBNull(3) ? null : producerReader.GetString(3);
            producerSemantics = producerReader.IsDBNull(4) ? null : producerReader.GetString(4);
        }

        await using var currentCommand = SqliteStoreSupport.CreateCommand(connection, transaction, """
            SELECT COALESCE(MAX(revision), 0) FROM workflow_steps
            WHERE workflow_run_id = $run AND step_key = $key;
            """);
        currentCommand.Parameters.AddWithValue("$run", SqliteStoreSupport.Format(request.WorkflowRunId));
        currentCommand.Parameters.AddWithValue("$key", request.ProducerStepKey!);
        var currentRevision = Convert.ToInt32(
            await currentCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            System.Globalization.CultureInfo.InvariantCulture);
        if (currentRevision != revision)
        {
            ZhinuDiagnostics.FencingRejectionsCounter.Add(1);
            throw new LeaseLostException(
                $"Artifact producer step '{request.ProducerStepKey}' revision {revision} is " +
                $"superseded by revision {currentRevision}; publication refused.");
        }

        await using var generationCommand = SqliteStoreSupport.CreateCommand(connection, transaction, """
            SELECT lease_generation FROM workflow_runs WHERE id = $run;
            """);
        generationCommand.Parameters.AddWithValue("$run", SqliteStoreSupport.Format(request.WorkflowRunId));
        var runGeneration = Convert.ToInt64(
            await generationCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            System.Globalization.CultureInfo.InvariantCulture);
        if (runGeneration != leaseGeneration)
        {
            ZhinuDiagnostics.FencingRejectionsCounter.Add(1);
            throw new LeaseLostException(
                $"Artifact producer step '{request.ProducerStepKey}' generation {leaseGeneration} " +
                $"no longer matches run generation {runGeneration}; publication refused.");
        }

        if (request.ProducerLeaseOwner is null ||
            !string.Equals(leaseOwner, request.ProducerLeaseOwner, StringComparison.Ordinal))
        {
            ZhinuDiagnostics.FencingRejectionsCounter.Add(1);
            throw new LeaseLostException(
                $"Artifact producer step '{request.ProducerStepKey}' is not leased to this worker; " +
                "publication refused.");
        }

        return (effectiveInputsHash, producerSemantics);
    }

    private static async ValueTask<WorkflowArtifactReference?> GetInPublicationScopeAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ArtifactPublicationRequest request,
        CancellationToken cancellationToken)
    {
        var scope = request.StepExecutionId is null
            ? "producer_step_key IS NULL"
            : "producer_step_key = $key AND producer_step_revision = $stepRevision";
        await using var command = SqliteStoreSupport.CreateCommand(
            connection, transaction,
            $"SELECT {Columns} FROM workflow_artifacts WHERE workflow_run_id = $run " +
            $"AND name = $name AND {scope} ORDER BY revision DESC LIMIT 1;");
        command.Parameters.AddWithValue("$run", SqliteStoreSupport.Format(request.WorkflowRunId));
        command.Parameters.AddWithValue("$name", request.Artifact.Name);
        if (request.StepExecutionId is not null)
        {
            command.Parameters.AddWithValue("$key", request.ProducerStepKey!);
            command.Parameters.AddWithValue("$stepRevision", request.ProducerStepRevision!.Value);
        }
        await using var reader = await command.ExecuteReaderAsync(cancellationToken)
            .ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? Read(reader)
            : null;
    }

    private static async ValueTask<int> GetNextRevisionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid runId,
        string name,
        CancellationToken cancellationToken)
    {
        await using var command = SqliteStoreSupport.CreateCommand(connection, transaction, """
            SELECT COALESCE(MAX(revision), 0) + 1 FROM workflow_artifacts
            WHERE workflow_run_id = $run AND name = $name;
            """);
        command.Parameters.AddWithValue("$run", SqliteStoreSupport.Format(runId));
        command.Parameters.AddWithValue("$name", name);
        return Convert.ToInt32(
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
    }

    private static async ValueTask InsertAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        WorkflowArtifactReference artifact,
        string? metadataJson,
        CancellationToken cancellationToken)
    {
        await using var command = SqliteStoreSupport.CreateCommand(connection, transaction, """
            INSERT INTO workflow_artifacts
                (id, workflow_run_id, name, revision, artifact_type, artifact_version,
                 location, content_hash, metadata_json, producer_step_key,
                 producer_step_revision, effective_inputs_hash, producer_semantics,
                 created_at)
            VALUES
                ($id, $run, $name, $revision, $type, $version, $location, $hash,
                 $metadata, $stepKey, $stepRevision, $inputsHash, $semantics,
                 $createdAt);
            """);
        command.Parameters.AddWithValue("$id", SqliteStoreSupport.Format(artifact.Id));
        command.Parameters.AddWithValue("$run", SqliteStoreSupport.Format(artifact.WorkflowRunId));
        command.Parameters.AddWithValue("$name", artifact.Name);
        command.Parameters.AddWithValue("$revision", artifact.Revision);
        command.Parameters.AddWithValue("$type", artifact.ArtifactType);
        command.Parameters.AddWithValue("$version", SqliteStoreSupport.DbValue(artifact.ArtifactVersion));
        command.Parameters.AddWithValue("$location", artifact.Location);
        command.Parameters.AddWithValue("$hash", SqliteStoreSupport.DbValue(artifact.ContentHash));
        command.Parameters.AddWithValue("$metadata", SqliteStoreSupport.DbValue(metadataJson));
        command.Parameters.AddWithValue("$stepKey", SqliteStoreSupport.DbValue(artifact.ProducerStepKey));
        command.Parameters.AddWithValue("$stepRevision", artifact.ProducerStepRevision ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$inputsHash", SqliteStoreSupport.DbValue(artifact.EffectiveInputsHash));
        command.Parameters.AddWithValue("$semantics", SqliteStoreSupport.DbValue(artifact.ProducerSemantics));
        command.Parameters.AddWithValue("$createdAt", SqliteStoreSupport.FormatTimestamp(artifact.CreatedAt));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static WorkflowArtifactReference Read(SqliteDataReader reader) => new()
    {
        Id = Guid.Parse(reader.GetString(0)),
        WorkflowRunId = Guid.Parse(reader.GetString(1)),
        Name = reader.GetString(2),
        Revision = reader.GetInt32(3),
        ArtifactType = reader.GetString(4),
        ArtifactVersion = SqliteStoreSupport.GetNullableString(reader, 5),
        Location = reader.GetString(6),
        ContentHash = SqliteStoreSupport.GetNullableString(reader, 7),
        Metadata = DeserializeMetadata(SqliteStoreSupport.GetNullableString(reader, 8)),
        ProducerStepKey = SqliteStoreSupport.GetNullableString(reader, 9),
        ProducerStepRevision = reader.IsDBNull(10) ? null : reader.GetInt32(10),
        EffectiveInputsHash = SqliteStoreSupport.GetNullableString(reader, 11),
        ProducerSemantics = SqliteStoreSupport.GetNullableString(reader, 12),
        CreatedAt = SqliteStoreSupport.ParseTimestamp(reader.GetString(13))
    };

    private static bool Equivalent(
        WorkflowArtifactReference existing,
        WorkflowArtifactDescriptor artifact,
        string? metadataJson) =>
        existing.ArtifactType == artifact.ArtifactType &&
        existing.ArtifactVersion == artifact.ArtifactVersion &&
        existing.Location == artifact.Location &&
        existing.ContentHash == artifact.ContentHash &&
        SerializeMetadata(existing.Metadata) == metadataJson;

    private static string? SerializeMetadata(IReadOnlyDictionary<string, string>? metadata) =>
        metadata is null
            ? null
            : JsonSerializer.Serialize(
                new SortedDictionary<string, string>(
                    metadata.ToDictionary(pair => pair.Key, pair => pair.Value),
                    StringComparer.Ordinal),
                SqliteStoreSupport.SerializerOptions);

    private static IReadOnlyDictionary<string, string>? DeserializeMetadata(string? json) =>
        json is null
            ? null
            : SnapshotMetadata(
                JsonSerializer.Deserialize<Dictionary<string, string>>(
                    json, SqliteStoreSupport.SerializerOptions));

    private static IReadOnlyDictionary<string, string>? SnapshotMetadata(
        IReadOnlyDictionary<string, string>? metadata) =>
        metadata is null
            ? null
            : new ReadOnlyDictionary<string, string>(
                metadata.ToDictionary(pair => pair.Key, pair => pair.Value));

    private static void Validate(ArtifactPublicationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request.Artifact);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Artifact.Name);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Artifact.ArtifactType);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Artifact.Location);
        var hasStepId = request.StepExecutionId is not null;
        var hasStepKey = request.ProducerStepKey is not null;
        var hasStepRevision = request.ProducerStepRevision is not null;
        if (hasStepId != hasStepKey || hasStepId != hasStepRevision)
        {
            throw new ArgumentException(
                "Step execution id, key, and revision must be provided together.",
                nameof(request));
        }
        if (hasStepId && string.IsNullOrWhiteSpace(request.ProducerLeaseOwner))
        {
            throw new ArgumentException(
                "Producer lease owner is required for step-scoped publication.",
                nameof(request));
        }
    }
}
