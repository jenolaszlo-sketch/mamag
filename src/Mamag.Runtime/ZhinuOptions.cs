namespace Mamag.Runtime;

/// <summary>Controls embedded workflow execution and polling behavior.</summary>
public sealed class ZhinuOptions
{
    /// <summary>
    /// Bounds top-level runs admitted into hosted execution at once. This
    /// limits concurrently owned hosted executions, not inline child runs or
    /// direct <c>ExecuteAsync</c> calls, which observe their own leases and
    /// budgets.
    /// </summary>
    public int MaxConcurrentWorkflows { get; set; } = 4;

    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromSeconds(30);

    public TimeSpan LeaseRenewalInterval { get; set; } = TimeSpan.FromSeconds(10);

    public TimeSpan PollInterval { get; set; } = TimeSpan.FromMilliseconds(250);

    /// <summary>Maximum time disposal waits for local executions to observe cancellation.</summary>
    public TimeSpan ShutdownTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Minimum interval between expired-lease recovery sweeps. Recovery is also
    /// always performed once on initialization, so this only throttles the
    /// repeated sweeps issued by background scan loops.
    /// </summary>
    public TimeSpan LeaseRecoveryInterval { get; set; } = TimeSpan.FromSeconds(30);

    public int ScanBatchSize { get; set; } = 100;

    /// <summary>
    /// Maximum depth of child workflows executed inline by a parent. Deeper
    /// children are left for the poll loop / background host to drive.
    /// </summary>
    public int MaxNestingDepth { get; set; } = 16;

    /// <summary>Maximum lexical depth of durable state loops, including the root loop.</summary>
    public int MaxLoopNestingDepth { get; set; } = 16;

    /// <summary>Explicit authority configuration for protected activity execution.</summary>
    public WorkflowExecutionAuthorizationOptions? ExecutionAuthorization { get; set; }

    private readonly List<IWorkflowArtifactValidator> artifactValidators = [];

    /// <summary>
    /// Application policies evaluated before any artifact reference is
    /// persisted. Validators run in registration order. The collection is
    /// read-only after construction; add validators with
    /// <see cref="AddArtifactValidator"/>.
    /// </summary>
    public IReadOnlyList<IWorkflowArtifactValidator> ArtifactValidators =>
        artifactValidators;

    /// <summary>Registers an artifact policy validator.</summary>
    public ZhinuOptions AddArtifactValidator(IWorkflowArtifactValidator validator)
    {
        ArgumentNullException.ThrowIfNull(validator);
        artifactValidators.Add(validator);
        return this;
    }

    internal ZhinuOptions Clone()
    {
        var clone = new ZhinuOptions
        {
            MaxConcurrentWorkflows = MaxConcurrentWorkflows,
            LeaseDuration = LeaseDuration,
            LeaseRenewalInterval = LeaseRenewalInterval,
            PollInterval = PollInterval,
            ShutdownTimeout = ShutdownTimeout,
            LeaseRecoveryInterval = LeaseRecoveryInterval,
            ScanBatchSize = ScanBatchSize,
            MaxNestingDepth = MaxNestingDepth,
            MaxLoopNestingDepth = MaxLoopNestingDepth,
            ExecutionAuthorization = ExecutionAuthorization
        };
        foreach (var v in artifactValidators) clone.artifactValidators.Add(v);
        return clone;
    }

    public void Validate()
    {
        if (MaxConcurrentWorkflows < 1)
            throw new ArgumentOutOfRangeException(nameof(MaxConcurrentWorkflows));
        if (LeaseDuration <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(LeaseDuration));
        if (LeaseRenewalInterval <= TimeSpan.Zero ||
            LeaseRenewalInterval >= LeaseDuration)
        {
            throw new ArgumentOutOfRangeException(nameof(LeaseRenewalInterval));
        }
        if (PollInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(PollInterval));
        if (ShutdownTimeout < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(ShutdownTimeout));
        if (LeaseRecoveryInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(LeaseRecoveryInterval));
        if (ScanBatchSize < 1)
            throw new ArgumentOutOfRangeException(nameof(ScanBatchSize));
        if (MaxNestingDepth < 1)
            throw new ArgumentOutOfRangeException(nameof(MaxNestingDepth));
        if (MaxLoopNestingDepth < 1)
            throw new ArgumentOutOfRangeException(nameof(MaxLoopNestingDepth));
        if (artifactValidators.Any(validator => validator is null))
            throw new ArgumentException("Artifact validators must not contain null.", nameof(ArtifactValidators));
    }
}
