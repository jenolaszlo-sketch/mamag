using Microsoft.Data.Sqlite;
using System.Text.Json;
using Mamag.Runtime.Sqlite.Persistence.Workflows;

namespace Mamag.Runtime.Sqlite.Persistence.Steps;

/// <summary>
/// Applies a durable step completion or delay transition (shared by step
/// completion and timer scheduling): verifies the owned running lease, records
/// the committed result into the compensation row, and emits the event.
/// </summary>
internal sealed class SqliteStepFinisher
{
    private readonly IZhinuSqliteDatabase factory;
    private readonly GetStepByIdQuery getStepById = new();
    private readonly FinishStepCommand finishStep = new();
    private readonly RecordCompensationInputCommand recordCompensationInput = new();
    private readonly InsertEventCommand insertEvent = new();

    public SqliteStepFinisher(IZhinuSqliteDatabase factory) => this.factory = factory;

    public async ValueTask<IReadOnlyList<WorkflowEvent>> FinishStepAsync(
        Guid stepId,
        string ownerId,
        StepStatus status,
        string? outputJson,
        WorkflowError? error,
        DateTimeOffset? availableAt,
        string eventType,
        DateTimeOffset now,
        CancellationToken cancellationToken,
        IReadOnlyList<PendingWorkflowEvent>? extraEvents = null)
    {
        await factory.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await factory.OpenAsync(cancellationToken)
            .ConfigureAwait(false);
        using var transaction = connection.BeginTransaction(deferred: false);
        var step = await getStepById.ExecuteAsync(
            connection,
            transaction,
            stepId,
            cancellationToken).ConfigureAwait(false) ??
            throw new WorkflowNotFoundException($"Step '{stepId:D}' does not exist.");
        StepStateMachine.AssertCanTransition(step.Status, status, stepId);
        if (await finishStep.ExecuteAsync(
            connection,
            transaction,
            stepId,
            ownerId,
            status,
            outputJson,
            error,
            availableAt,
            now,
            cancellationToken).ConfigureAwait(false) != 1)
        {
            if (status == StepStatus.Completed)
                await insertEvent.ExecuteAsync(
                    connection,
                    transaction,
                    step.WorkflowRunId,
                    step.StepKey,
                    WorkflowEventTypes.StepCompletionRefused,
                    now,
                    step.Attempt,
                    JsonSerializer.Serialize(
                        new LateCompletionEvidence(
                            outputJson, ownerId, step.Attempt, step.Revision),
                        SqliteStoreSupport.SerializerOptions),
                    cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            throw new WorkflowStateException("Step transition requires an owned running lease.");
        }
        if (status == StepStatus.Completed)
        {
            await recordCompensationInput.ExecuteAsync(
                connection,
                transaction,
                step.WorkflowRunId,
                step.StepKey,
                step.Revision,
                outputJson,
                step.OutputType,
                cancellationToken).ConfigureAwait(false);
        }
        var committed = new List<WorkflowEvent>();
        committed.Add(await insertEvent.ExecuteAsync(
            connection,
            transaction,
            step.WorkflowRunId,
            step.StepKey,
            eventType,
            now,
            step.Attempt,
            error is null
                ? null
                : JsonSerializer.Serialize(error, SqliteStoreSupport.SerializerOptions),
            cancellationToken).ConfigureAwait(false));
        if (extraEvents is not null)
        {
            foreach (var pending in extraEvents)
            {
                committed.Add(await insertEvent.ExecuteAsync(
                    connection,
                    transaction,
                    step.WorkflowRunId,
                    step.StepKey,
                    pending.EventType,
                    now,
                    step.Attempt,
                    pending.DataJson,
                    cancellationToken).ConfigureAwait(false));
            }
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return committed;
    }

    /// <summary>
    /// Durable evidence of a refused late completion: the output that would
    /// otherwise vanish, plus the provenance identifying who produced it.
    /// </summary>
    private sealed record LateCompletionEvidence(
        string? OutputJson,
        string OwnerId,
        int Attempt,
        int StepRevision);
}
