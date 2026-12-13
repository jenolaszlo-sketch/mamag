using Microsoft.Data.Sqlite;
using Mamag.Runtime.Sqlite.Persistence.Workflows;
using Mamag.Runtime.Sqlite.Recovery;

namespace Mamag.Runtime.Sqlite.Persistence.Leases;

/// <summary>Coordinates run and step lease claims, renewals, and recovery.</summary>
internal sealed class SqliteLeaseRepository : IWorkflowLeaseRepository
{
    private readonly IZhinuSqliteDatabase factory;
    private readonly GetRunnableRunIdsQuery getRunnableRunIds = new();
    private readonly GetRunStatusQuery getRunStatus = new();
    private readonly ClaimRunCommand claimRun = new();
    private readonly RenewRunLeaseCommand renewRunLease = new();
    private readonly ReleaseRunLeaseCommand releaseRunLease = new();
    private readonly GetExpiredStepsQuery getExpiredSteps = new();
    private readonly RecoverExpiredStepsCommand recoverExpiredSteps = new();
    private readonly RecoverExpiredRunsCommand recoverExpiredRuns = new();
    private readonly RecoverExpiredCompensationsCommand recoverExpiredCompensations = new();
    private readonly InsertEventCommand insertEvent = new();

    public SqliteLeaseRepository(IZhinuSqliteDatabase factory) => this.factory = factory;

    public async ValueTask<IReadOnlyList<Guid>> GetRunnableRunIdsAsync(
        DateTimeOffset now,
        int limit,
        CancellationToken cancellationToken = default)
    {
        await factory.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await factory.OpenAsync(cancellationToken)
            .ConfigureAwait(false);
        return await getRunnableRunIds.ExecuteAsync(
            connection,
            now,
            limit,
            cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<long?> TryClaimRunAsync(
        Guid workflowRunId,
        string ownerId,
        DateTimeOffset now,
        DateTimeOffset leaseExpiresAt,
        CancellationToken cancellationToken = default)
    {
        await factory.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await factory.OpenAsync(cancellationToken)
            .ConfigureAwait(false);
        using var transaction = connection.BeginTransaction(deferred: false);
        var status = await getRunStatus.ExecuteAsync(
            connection,
            transaction,
            workflowRunId,
            cancellationToken).ConfigureAwait(false);
        if (status is not (WorkflowStatus.Pending or WorkflowStatus.Running or WorkflowStatus.RollingBack))
            return null;
        var generation = await claimRun.ExecuteAsync(
            connection,
            transaction,
            workflowRunId,
            ownerId,
            now,
            leaseExpiresAt,
            cancellationToken).ConfigureAwait(false);
        if (generation is null)
            return null;
        if (status is WorkflowStatus.Running or WorkflowStatus.RollingBack)
        {
            await insertEvent.ExecuteAsync(
                connection,
                transaction,
                workflowRunId,
                null,
                WorkflowEventTypes.WorkflowResumed,
                now,
                null,
                null,
                cancellationToken).ConfigureAwait(false);
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return generation;
    }

    public async ValueTask<bool> RenewRunLeaseAsync(
        Guid workflowRunId,
        string ownerId,
        DateTimeOffset leaseExpiresAt,
        CancellationToken cancellationToken = default)
    {
        await factory.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await factory.OpenAsync(cancellationToken)
            .ConfigureAwait(false);
        return await renewRunLease.ExecuteAsync(
            connection,
            workflowRunId,
            ownerId,
            leaseExpiresAt,
            cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask ReleaseRunLeaseAsync(
        Guid workflowRunId,
        string ownerId,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        await factory.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await factory.OpenAsync(cancellationToken)
            .ConfigureAwait(false);
        await releaseRunLease.ExecuteAsync(
            connection,
            workflowRunId,
            ownerId,
            now,
            cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<int> RecoverExpiredLeasesAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        await factory.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var (connection, transaction) = await SqliteTransientRecovery.ExecuteLeaseBeginAsync(
            factory,
            cancellationToken).ConfigureAwait(false);
        await using (connection)
        using (transaction)
        {
            var afterBegin = SqliteLeaseRepositoryTestHooks.AfterBegin.Value?.Invoke();
            if (afterBegin is not null)
                throw afterBegin;
            var expired = await getExpiredSteps.ExecuteAsync(
                connection,
                transaction,
                now,
                cancellationToken).ConfigureAwait(false);
            await recoverExpiredSteps.ExecuteAsync(
                connection,
                transaction,
                now,
                cancellationToken).ConfigureAwait(false);
            await recoverExpiredRuns.ExecuteAsync(
                connection,
                transaction,
                now,
                cancellationToken).ConfigureAwait(false);
            await recoverExpiredCompensations.ExecuteAsync(
                connection,
                transaction,
                now,
                cancellationToken).ConfigureAwait(false);
            foreach (var step in expired)
            {
                ZhinuDiagnostics.LeasesExpiredCounter.Add(1);
                await insertEvent.ExecuteAsync(
                    connection,
                    transaction,
                    step.WorkflowRunId,
                    step.StepKey,
                    WorkflowEventTypes.LeaseRecovered,
                    now,
                    step.Attempt,
                    null,
                    cancellationToken).ConfigureAwait(false);
            }
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return expired.Count;
        }
    }
}
