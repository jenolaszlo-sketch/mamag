namespace Mamag.Runtime;

/// <summary>Represents the current durable state of one logical workflow step.</summary>
public sealed record WorkflowStepRun
{
    public required Guid Id { get; init; }

    public required Guid WorkflowRunId { get; init; }

    public required string StepKey { get; init; }

    /// <summary>
    /// The class-based implementation selected for this invocation. Null for
    /// functional steps and other built-in durable operations.
    /// </summary>
    public string? ImplementationKey { get; init; }

    public required StepStatus Status { get; init; }

    public required int Attempt { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset? StartedAt { get; init; }

    public DateTimeOffset? CompletedAt { get; init; }

    public DateTimeOffset? AvailableAt { get; init; }

    public string? InputJson { get; init; }

    public string? InputType { get; init; }

    public string? InputHash { get; init; }

    public string? OutputJson { get; init; }

    public string? OutputType { get; init; }

    public WorkflowError? Error { get; init; }

    /// <summary>
    /// For a step waiting on an external signal, the signal name it waits for.
    /// Null for ordinary and delay steps.
    /// </summary>
    public string? SignalName { get; init; }

    public string? LeaseOwner { get; init; }

    public DateTimeOffset? LeaseExpiresAt { get; init; }

    /// <summary>
    /// Execution revision of this step. Restarting a step keeps its previous
    /// revisions untouched and inserts a fresh revision as the new current
    /// state, so history is never deleted.
    /// </summary>
    public int Revision { get; init; } = 1;

    /// <summary>
    /// The run's <see cref="WorkflowRun.LeaseGeneration"/> at the time this
    /// revision row was created or last claimed. A row is writable only while
    /// this matches the run's current generation.
    /// </summary>
    public long LeaseGeneration { get; init; } = 1;

    /// <summary>Immutable digest of the declaration bound to this step revision.</summary>
    public string? AuthorizationDeclarationHash { get; init; }
}
