using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Mamag.Runtime.Context;

namespace Mamag.Runtime;

/// <summary>
/// Executes explicit durable steps for one workflow run. After a restart the
/// workflow method is invoked again; committed steps return stored results
/// without invoking their delegates.
/// </summary>
public sealed partial class WorkflowContext
{
    private static readonly string DelayOutputType =
        SerializationIdentity.TypeId(typeof(DurableDelayMarker));
    private readonly IWorkflowStore store;
    private readonly string ownerId;
    private readonly WorkflowAuthorizationGate authorizationGate;
    private readonly ZhinuOptions options;
    private readonly JsonSerializerOptions serializerOptions;
    private readonly TimeProvider timeProvider;
    private readonly long leaseGeneration;
    private readonly CancellationToken workflowCancellationToken;
    private readonly IWorkflowEventPublisher? eventPublisher;
    private readonly Func<Guid, CancellationToken, Task>? executeChildRun;
    private readonly Action<Guid>? onEventAppended;
    private readonly IWorkflowStepResolver workflowStepResolver;
    private readonly bool allowStepSupersede;
    private readonly ActivityGroupManifest? groupManifest;
    private readonly StepLockManager stepLocks = new();
    private readonly DependencyTracker dependencies = new();
    private readonly ChildRunCoordinator childRuns;
    private readonly IReadOnlyDictionary<string, WorkflowStepRun>? replaySteps;
    private readonly IReadOnlyDictionary<string, WorkflowStepCompensation>?
        rollbackCompensations;
    private readonly List<CompensationInvocation> rollbackInvocations = [];
    private int authorizationBlocked;

    internal void ThrowIfAuthorizationBlocked()
    {
        if (Volatile.Read(ref authorizationBlocked) != 0)
            throw new WorkflowAuthorizationException("A terminal authorization failure cannot be bypassed by the workflow.");
    }

    private static readonly AsyncLocal<List<PendingWorkflowEvent>?> PendingStepEmits = new();

    internal WorkflowContext(
        Guid workflowRunId,
        IWorkflowStore store,
        string ownerId,
        ZhinuOptions options,
        JsonSerializerOptions serializerOptions,
        TimeProvider timeProvider,
        long leaseGeneration,
        CancellationToken workflowCancellationToken,
        IWorkflowEventPublisher? eventPublisher = null,
        Func<Guid, CancellationToken, Task>? executeChildRun = null,
        IWorkflowRegistry? registry = null,
        IReadOnlyDictionary<string, WorkflowStepRun>? replaySteps = null,
        IReadOnlyDictionary<string, WorkflowStepCompensation>? rollbackCompensations = null,
        Action<Guid>? onEventAppended = null,
        IWorkflowStepResolver? workflowStepResolver = null,
        bool allowStepSupersede = false,
        ActivityGroupManifest? groupManifest = null)
    {
        WorkflowRunId = workflowRunId;
        this.groupManifest = groupManifest;
        this.allowStepSupersede = allowStepSupersede;
        this.store = store;
        this.ownerId = ownerId;
        authorizationGate = new WorkflowAuthorizationGate(store, options, timeProvider, ownerId);
        this.options = options;
        this.serializerOptions = serializerOptions;
        this.timeProvider = timeProvider;
        this.leaseGeneration = leaseGeneration;
        this.workflowCancellationToken = workflowCancellationToken;
        this.eventPublisher = eventPublisher;
        this.executeChildRun = executeChildRun;
        this.replaySteps = replaySteps;
        this.rollbackCompensations = rollbackCompensations;
        this.onEventAppended = onEventAppended;
        this.workflowStepResolver = workflowStepResolver ??
            UnavailableWorkflowStepResolver.Instance;
        childRuns = new ChildRunCoordinator(
            WorkflowRunId,
            store,
            this.options,
            this.serializerOptions,
            this.timeProvider,
            this.ownerId,
            this.leaseGeneration,
            executeChildRun,
            registry);
    }

    public Guid WorkflowRunId { get; }

    /// <summary>Creates an explicit occurrence in the run's root execution scope.</summary>
    public ActivityGroupOccurrence GetActivityGroup(string groupKey, ActivityGroupOccurrence? parent = null) =>
        GetActivityGroup(groupKey, parent, null);

    internal ActivityGroupOccurrence GetActivityGroup(string groupKey, ActivityGroupOccurrence? parent,
        DurableLoopIterationIdentity? iteration) => ActivityGroupOccurrence.Create(
            WorkflowRunId, groupManifest ?? throw new WorkflowConfigurationException(
                "This workflow has no admitted group manifest."), groupKey, parent,
            ActivityGroupOccurrence.Coordinate(iteration));

    /// <summary>
    /// Publishes a run-level artifact that is not owned by a particular step.
    /// Prefer <see cref="WorkflowStepContext.PublishArtifactAsync"/> for
    /// artifacts created inside durable steps so exact provenance is retained.
    /// </summary>
    public Task<WorkflowArtifactReference> PublishArtifactAsync(
        WorkflowArtifactDescriptor artifact,
        CancellationToken cancellationToken = default)
    {
        ValidateArtifact(artifact);
        return PublishArtifactCoreAsync(artifact, null, cancellationToken);
    }

    /// <summary>
    /// Declares durable dependencies for every step created until the returned
    /// scope is disposed. Nested scopes combine their dependencies. The scope
    /// is a runtime helper only: it adds no storage writes of its own, and the
    /// recorded edges are committed transactionally with each step claim.
    /// </summary>
    public IDisposable DependsOn(params string[] stepKeys)
    {
        foreach (var stepKey in stepKeys)
            ValidateStepKey(stepKey);
        return dependencies.Declare(stepKeys);
    }

    private IReadOnlyCollection<string>? ResolveDependencies(StepOptions? options) =>
        dependencies.Resolve(options?.DependsOn);

    /// <summary>Executes or reuses a durable step without an explicit input value.</summary>
    public Task<TOutput> StepAsync<TOutput>(
        string stepKey,
        Func<CancellationToken, Task<TOutput>> operation,
        RetryPolicy? retry = null,
        CancellationToken cancellationToken = default,
        Func<TOutput, WorkflowStepContext, CancellationToken, Task>? compensation = null) =>
        StepAsync(
            stepKey,
            Unit.Value,
            (_, ct) => operation(ct),
            new StepOptions { Retry = retry ?? new RetryPolicy() },
            cancellationToken,
            compensation);

    /// <summary>Executes or reuses a durable step with retry and timeout options.</summary>
    public Task<TOutput> StepAsync<TOutput>(
        string stepKey,
        Func<WorkflowStepContext, CancellationToken, Task<TOutput>> operation,
        StepOptions? options = null,
        CancellationToken cancellationToken = default,
        Func<TOutput, WorkflowStepContext, CancellationToken, Task>? compensation = null) =>
        StepAsync(
            stepKey,
            Unit.Value,
            (_, step, ct) => operation(step, ct),
            options,
            cancellationToken,
            compensation);

    /// <summary>
    /// Executes or reuses a durable step and verifies that repeated use of the
    /// key has the same serialized input and result type.
    /// </summary>
    public Task<TOutput> StepAsync<TInput, TOutput>(
        string stepKey,
        TInput input,
        Func<TInput, CancellationToken, Task<TOutput>> operation,
        StepOptions? options = null,
        CancellationToken cancellationToken = default,
        Func<TOutput, WorkflowStepContext, CancellationToken, Task>? compensation = null) =>
        StepAsync(
            stepKey,
            input,
            (value, _, ct) => operation(value, ct),
            options,
            cancellationToken,
            compensation);

    /// <summary>
    /// Executes or reuses a keyed class-based step. The durable
    /// <paramref name="stepKey"/> remains independent from the implementation
    /// selected by <paramref name="implementationKey"/>.
    /// </summary>
    public Task<TOutput> StepAsync<TInput, TOutput>(
        string stepKey,
        StepImplementationKey implementationKey,
        TInput input,
        StepOptions? stepOptions = null,
        CancellationToken cancellationToken = default,
        StepCompensationMode compensation = StepCompensationMode.None)
    {
        implementationKey.Validate(nameof(implementationKey));
        if (!Enum.IsDefined(compensation))
            throw new ArgumentOutOfRangeException(nameof(compensation));

        Func<TOutput, WorkflowStepContext, CancellationToken, Task>?
            compensationOperation = compensation == StepCompensationMode.Enabled
                ? (output, context, token) => CompensateClassStepAsync<TInput, TOutput>(
                    stepKey,
                    implementationKey,
                    context,
                    output,
                    token)
                : null;

        return StepCoreAsync(
            stepKey,
            input,
            async (value, context, token) =>
            {
                await using var lease = await workflowStepResolver
                    .ResolveAsync<IWorkflowStep<TInput, TOutput>>(
                        implementationKey,
                        token)
                    .ConfigureAwait(false);
                if (compensation == StepCompensationMode.Enabled &&
                    lease.Step is not ICompensatingWorkflowStep<TInput, TOutput>)
                {
                    throw new WorkflowConfigurationException(
                        $"Workflow step '{implementationKey}' enabled compensation but its implementation " +
                        $"does not implement '{typeof(ICompensatingWorkflowStep<TInput, TOutput>).FullName}'.");
                }
                Activity.Current?.SetTag(
                    ZhinuDiagnostics.Attributes.StepImplementationKey,
                    implementationKey.Value);
                Activity.Current?.SetTag(
                    ZhinuDiagnostics.Attributes.StepImplementationType,
                    lease.Step.GetType().FullName);
                return await lease.Step.ExecuteAsync(context, value, token)
                    .ConfigureAwait(false);
            },
            stepOptions,
            cancellationToken,
            compensationOperation,
            implementationKey.Value);
    }

    /// <summary>
    /// Executes or reuses a class-based step through a shared typed reference.
    /// Generic input and output types are inferred from the reference.
    /// </summary>
    public Task<TOutput> StepAsync<TInput, TOutput>(
        string stepKey,
        WorkflowStepReference<TInput, TOutput> step,
        TInput input,
        StepOptions? stepOptions = null,
        CancellationToken cancellationToken = default,
        StepCompensationMode compensation = StepCompensationMode.None)
    {
        ArgumentNullException.ThrowIfNull(step);
        return StepAsync<TInput, TOutput>(
            stepKey,
            step.ImplementationKey,
            input,
            stepOptions,
            cancellationToken,
            compensation);
    }

    /// <summary>
    /// Executes or reuses a typed durable step while exposing a stable
    /// downstream idempotency key for the current attempt.
    /// </summary>
    public Task<TOutput> StepAsync<TInput, TOutput>(
        string stepKey,
        TInput input,
        Func<TInput, WorkflowStepContext, CancellationToken, Task<TOutput>> operation,
        StepOptions? stepOptions = null,
        CancellationToken cancellationToken = default,
        Func<TOutput, WorkflowStepContext, CancellationToken, Task>? compensation = null) =>
        StepCoreAsync(
            stepKey,
            input,
            operation,
            stepOptions,
            cancellationToken,
            compensation,
            implementationKey: null);

    private async Task<TOutput> StepCoreAsync<TInput, TOutput>(
        string stepKey,
        TInput input,
        Func<TInput, WorkflowStepContext, CancellationToken, Task<TOutput>> operation,
        StepOptions? stepOptions,
        CancellationToken cancellationToken,
        Func<TOutput, WorkflowStepContext, CancellationToken, Task>? compensation,
        string? implementationKey)
    {
        ValidateStepKey(stepKey);
        ArgumentNullException.ThrowIfNull(operation);
        var configured = stepOptions ?? new StepOptions();
        if (configured.FanOutGroup is not null)
            throw new WorkflowConfigurationException("A per-item fan-out group declaration can only be consumed by native FanOutAsync.");
        configured.Validate();
        ActivityGroupRuntime.ValidateBinding(WorkflowRunId, groupManifest, configured.Group, configured.GroupExecutionScope,
            configured.GroupFanOutExecutionScope);
        var dependencies = ResolveDependencies(configured);
        if (dependencies is not null && dependencies.Contains(stepKey))
            throw new WorkflowStateException($"Step '{stepKey}' cannot depend on itself.");
        var compensationMetadata = compensation is null
            ? null
            : new CompensationMetadata(
                stepKey,
                JsonSerializer.Serialize(configured.Retry, serializerOptions),
                configured.ExecutionTimeout)
            {
                AuthorizationDeclarationJson = options.ExecutionAuthorization is null ? null :
                    WorkflowAuthorizationCodec.SerializeDeclaration(configured.CompensationAuthorization)
            };
        var inputJson = JsonSerializer.Serialize(input, serializerOptions);
        var inputType = SerializationIdentity.TypeId(typeof(TInput));
        var outputType = SerializationIdentity.TypeId(typeof(TOutput));
        using var linkedCancellation = CancellationTokenSource
            .CreateLinkedTokenSource(
                workflowCancellationToken,
                cancellationToken);
        var stepLock = await stepLocks.AcquireAsync(stepKey, linkedCancellation.Token).ConfigureAwait(false);
        try
        {
            if (IsRollback)
            {
                return ResolveRollbackStep<TOutput>(
                    stepKey,
                    outputType,
                    compensation,
                    implementationKey,
                    configured);
            }
            if (dependencies is not null)
            {
                var existing = await store.GetStepDependenciesAsync(WorkflowRunId, linkedCancellation.Token)
                    .ConfigureAwait(false);
                var existingForStep = existing.Where(e => e.StepKey == stepKey).Select(e => e.DependsOnStepKey).ToHashSet(StringComparer.Ordinal);
                var newEdges = dependencies.Where(d => !existingForStep.Contains(d)).ToList();
                if (newEdges.Count > 0)
                {
                    var combined = new List<StepDependency>(existing);
                    foreach (var dep in newEdges) combined.Add(new StepDependency(stepKey, dep));
                    if (WorkflowDependencyValidator.HasCycle(combined))
                        throw new WorkflowStateException($"Adding dependencies for step '{stepKey}' would create a cycle.");
                    var steps = await store.GetStepsAsync(WorkflowRunId, linkedCancellation.Token).ConfigureAwait(false);
                    if (!allowStepSupersede &&
                        steps.Any(s => s.StepKey == stepKey && s.Status == StepStatus.Completed))
                    {
                        throw new WorkflowStateException($"Cannot add dependencies for step '{stepKey}' after it has completed.");
                    }
                }
            }
            while (true)
            {
                var claim = await ClaimAcquisition.AcquireAsync(
                    cancellationToken => ClaimAsync(
                        stepKey,
                        inputJson,
                        inputType,
                        SerializationIdentity.Hash(inputJson),
                        outputType,
                        dependencies,
                        compensationMetadata,
                        implementationKey,
                        cancellationToken,
                        options.ExecutionAuthorization is null ? null :
                            WorkflowAuthorizationCodec.Declaration(configured.Authorization, configured.CompensationAuthorization),
                        configured.Group, configured.FanOutClaim),
                    (waiting, waitCancellation) => WaitUntilAsync(
                        waiting.Step.AvailableAt,
                        waitCancellation),
                    terminal => terminal.Disposition switch
                    {
                        StepClaimDisposition.Failed => new WorkflowStepFailedException(
                            stepKey,
                            terminal.Step.Error ?? UnknownFailure(stepKey)),
                        StepClaimDisposition.Cancelled => new OperationCanceledException(
                            $"Workflow step '{stepKey}' was cancelled.",
                            linkedCancellation.Token),
                        StepClaimDisposition.Superseded => new WorkflowStateException(
                            $"Cannot schedule step '{stepKey}': its execution generation " +
                            "no longer owns forward progression."),
                        _ => new WorkflowStateException(
                            $"Unknown claim result for step '{stepKey}'.")
                    },
                    timeProvider,
                    options.PollInterval,
                    linkedCancellation.Token).ConfigureAwait(false);
                switch (claim.Disposition)
                {
                    case StepClaimDisposition.Reused:
                        ZhinuDiagnostics.StepsReusedCounter.Add(1);
                        return Deserialize<TOutput>(claim.Step.OutputJson, outputType);
                    case StepClaimDisposition.Acquired:
                        ZhinuDiagnostics.StepsClaimedCounter.Add(1);
                        return await ExecuteClaimedAsync(
                            claim.Step,
                            input,
                            operation,
                            configured,
                            outputType,
                            dependencies,
                            compensationMetadata,
                            linkedCancellation.Token).ConfigureAwait(false);
                    default:
                        throw new WorkflowStateException(
                            $"Unknown claim result for step '{stepKey}'.");
                }
            }
        }
        finally
        {
            stepLock.Dispose();
        }
    }

    /// <summary>
    /// Persists a durable delay. Restarting the process does not reset its due time.
    /// </summary>
    public async Task DelayAsync(
        string stepKey,
        TimeSpan delay,
        CancellationToken cancellationToken = default)
    {
        ValidateStepKey(stepKey);
        using var activity = ZhinuDiagnostics.StartActivity(ZhinuDiagnostics.Activities.DelayWait);
        activity?.SetTag(ZhinuDiagnostics.Attributes.WorkflowRunId, WorkflowRunId);
        activity?.SetTag(ZhinuDiagnostics.Attributes.StepKey, stepKey);
        if (delay < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(delay));
        var inputJson = JsonSerializer.Serialize(delay.Ticks, serializerOptions);
        using var linkedCancellation = CancellationTokenSource
            .CreateLinkedTokenSource(
                workflowCancellationToken,
                cancellationToken);
        var stepLock = await stepLocks.AcquireAsync(stepKey, linkedCancellation.Token).ConfigureAwait(false);
        try
        {
            if (IsRollback)
            {
                if (replaySteps!.TryGetValue(stepKey, out var stored))
                    return;
                throw new WorkflowStateException(
                    $"Step '{stepKey}' has no committed delay to replay during rollback.");
            }
            var waits = store as IWorkflowWaitRepository;
            while (true)
            {
                var claim = await ClaimAsync(
                    stepKey,
                    inputJson,
                    SerializationIdentity.TypeId(typeof(long)),
                    SerializationIdentity.Hash(inputJson),
                    DelayOutputType,
                    ResolveDependencies(null),
                    null,
                    null,
                    linkedCancellation.Token).ConfigureAwait(false);
                if (claim.Disposition == StepClaimDisposition.Reused)
                {
                    await ConsumeDelayWaitAsync(waits, stepKey, linkedCancellation.Token)
                        .ConfigureAwait(false);
                    return;
                }
                if (claim.Disposition == StepClaimDisposition.Busy)
                {
                    await Task.Delay(
                        options.PollInterval,
                        timeProvider,
                        linkedCancellation.Token).ConfigureAwait(false);
                    continue;
                }
                if (claim.Disposition == StepClaimDisposition.Waiting)
                {
                    // A parked delay releases worker capacity until its due
                    // time; a store without wait support keeps in-worker polling.
                    var parked = await FindDelayWaitAsync(
                        waits, stepKey, linkedCancellation.Token).ConfigureAwait(false);
                    if (parked is not null)
                        throw new ParkedExecutionException(parked.WaitId);
                    await WaitUntilAsync(
                        claim.Step.AvailableAt,
                        linkedCancellation.Token).ConfigureAwait(false);
                    await store.CompleteDelayAsync(
                        claim.Step.Id,
                        timeProvider.GetUtcNow(),
                        linkedCancellation.Token).ConfigureAwait(false);
                    return;
                }
                if (claim.Disposition == StepClaimDisposition.Cancelled)
                    throw new OperationCanceledException(linkedCancellation.Token);
                if (claim.Disposition == StepClaimDisposition.Failed)
                {
                    throw new WorkflowStepFailedException(
                        stepKey,
                        claim.Step.Error ?? UnknownFailure(stepKey));
                }
                if (claim.Disposition == StepClaimDisposition.Deferred)
                {
                    await Task.Delay(
                        options.PollInterval,
                        timeProvider,
                        linkedCancellation.Token).ConfigureAwait(false);
                    continue;
                }
                if (claim.Disposition == StepClaimDisposition.Superseded)
                    throw new WorkflowStateException(
                        $"Cannot schedule delay '{stepKey}': its execution generation " +
                        "no longer owns forward progression.");

                var now = timeProvider.GetUtcNow();
                var alreadyParked = await FindDelayWaitAsync(
                    waits, stepKey, linkedCancellation.Token).ConfigureAwait(false);
                if (alreadyParked is not null)
                {
                    // The delay is due: the waiting step was just re-claimed
                    // into this execution generation, so finish it rather than
                    // schedule a fresh delay. Consuming the wait first keeps a
                    // crash between the two writes self-healing.
                    await waits!.CompleteWaitAsync(
                        alreadyParked.WaitId,
                        linkedCancellation.Token).ConfigureAwait(false);
                    await store.CompleteStepAsync(
                        claim.Step.Id,
                        ownerId,
                        outputJson: null,
                        now,
                        linkedCancellation.Token).ConfigureAwait(false);
                    return;
                }
                var availableAt = now + delay;
                await store.ScheduleDelayAsync(
                    claim.Step.Id,
                    ownerId,
                    availableAt,
                    now,
                    linkedCancellation.Token).ConfigureAwait(false);
                if (waits is not null)
                {
                    var wait = await waits.ParkWaitAsync(
                        new ParkWaitRequest
                        {
                            WorkflowRunId = WorkflowRunId,
                            StepKey = stepKey,
                            StepRevision = claim.Step.Revision,
                            StepId = claim.Step.Id,
                            Kind = WaitKind.Delay,
                            AvailableAt = availableAt,
                            LeaseGeneration = leaseGeneration,
                            Now = now
                        },
                        linkedCancellation.Token).ConfigureAwait(false);
                    throw new ParkedExecutionException(wait.WaitId);
                }
                await WaitUntilAsync(
                    availableAt,
                    linkedCancellation.Token).ConfigureAwait(false);
                await store.CompleteDelayAsync(
                    claim.Step.Id,
                    timeProvider.GetUtcNow(),
                    linkedCancellation.Token).ConfigureAwait(false);
                return;
            }
        }
        finally
        {
            stepLock.Dispose();
        }
    }

    private async ValueTask<WorkflowWait?> FindDelayWaitAsync(
        IWorkflowWaitRepository? waits,
        string stepKey,
        CancellationToken cancellationToken)
    {
        if (waits is null)
            return null;
        var wait = await waits.GetWaitAsync(WorkflowRunId, stepKey, cancellationToken)
            .ConfigureAwait(false);
        return wait is { Kind: WaitKind.Delay } ? wait : null;
    }

    private async ValueTask ConsumeDelayWaitAsync(
        IWorkflowWaitRepository? waits,
        string stepKey,
        CancellationToken cancellationToken)
    {
        var wait = await FindDelayWaitAsync(waits, stepKey, cancellationToken)
            .ConfigureAwait(false);
        if (wait is not null)
            await waits!.CompleteWaitAsync(wait.WaitId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Durably waits for an external signal delivered by
    /// <see cref="WorkflowEngine.SendSignalAsync"/>. Signals are buffered in the
    /// store: one delivered before this wait begins (or arriving while it
    /// waits) is consumed exactly once by the first matching wait. The wait
    /// survives process restarts; when it times out, the step stays recorded as
    /// waiting so a later re-execution can still consume a late signal.
    /// </summary>
    public Task<T> WaitForSignalAsync<T>(
        string stepKey,
        SignalDefinition<T> signal,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(signal);
        return WaitForSignalAsync<T>(stepKey, signal.Name, timeout, cancellationToken);
    }

    public Task<T> WaitForSignalAsync<T>(
        string stepKey,
        string signalName,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        WaitForSignalCoreAsync<T>(stepKey, signalName, timeout, null, cancellationToken);

    /// <summary>Durably waits for a signal and records the wait step's explicit group membership.</summary>
    public Task<T> WaitForGroupedSignalAsync<T>(
        string stepKey,
        string signalName,
        ActivityGroupStepBinding group,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(group);
        ActivityGroupRuntime.ValidateBinding(WorkflowRunId, groupManifest, group);
        return WaitForSignalCoreAsync<T>(stepKey, signalName, timeout, group, cancellationToken);
    }

    private async Task<T> WaitForSignalCoreAsync<T>(
        string stepKey,
        string signalName,
        TimeSpan? timeout,
        ActivityGroupStepBinding? group,
        CancellationToken cancellationToken,
        IReadOnlyCollection<string>? dependenciesOverride = null,
        bool serializeSignalInput = false)
    {
        if (IsInGroupedFanOutBody)
            throw new WorkflowConfigurationException("Signal waits are not supported inside a grouped fan-out body.");
        ValidateStepKey(stepKey);
        using var activity = ZhinuDiagnostics.StartActivity(ZhinuDiagnostics.Activities.SignalWait);
        activity?.SetTag(ZhinuDiagnostics.Attributes.WorkflowRunId, WorkflowRunId);
        activity?.SetTag(ZhinuDiagnostics.Attributes.StepKey, stepKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(signalName);
        if (timeout is { } waitTimeout && waitTimeout < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout));
        var outputType = SerializationIdentity.TypeId(typeof(T));
        var inputJson = serializeSignalInput
            ? JsonSerializer.Serialize(signalName, serializerOptions)
            : signalName;
        var inputHash = SerializationIdentity.Hash(inputJson);
        using var linkedCancellation = CancellationTokenSource
            .CreateLinkedTokenSource(
                workflowCancellationToken,
                cancellationToken);
        var stepLock = await stepLocks.AcquireAsync(stepKey, linkedCancellation.Token).ConfigureAwait(false);
        try
        {
            if (IsRollback)
            {
                if (replaySteps!.TryGetValue(stepKey, out var stored))
                    return Deserialize<T>(stored.OutputJson, outputType);
                throw new WorkflowStateException(
                    $"Step '{stepKey}' has no committed signal result to replay during rollback.");
            }
            var deadline = timeout is null
                ? (DateTimeOffset?)null
                : timeProvider.GetUtcNow() + timeout.Value;
            while (true)
            {
                var claim = await ClaimAsync(
                    stepKey,
                    inputJson,
                    SerializationIdentity.TypeId(typeof(string)),
                    inputHash,
                    outputType,
                    dependenciesOverride ?? ResolveDependencies(null),
                    null,
                    null,
                    linkedCancellation.Token,
                    group: group).ConfigureAwait(false);
                switch (claim.Disposition)
                {
                    case StepClaimDisposition.Reused:
                        return Deserialize<T>(claim.Step.OutputJson, outputType);
                    case StepClaimDisposition.Busy:
                    case StepClaimDisposition.Deferred:
                        await Task.Delay(
                            options.PollInterval,
                            timeProvider,
                            linkedCancellation.Token).ConfigureAwait(false);
                        continue;
                    case StepClaimDisposition.Superseded:
                        throw new WorkflowStateException(
                            $"Cannot wait for signal '{signalName}': its execution generation " +
                            "no longer owns forward progression.");
                    case StepClaimDisposition.Cancelled:
                        throw new OperationCanceledException(
                            $"Workflow step '{stepKey}' was cancelled.",
                            linkedCancellation.Token);
                    case StepClaimDisposition.Failed:
                        throw new WorkflowStepFailedException(
                            stepKey,
                            claim.Step.Error ?? UnknownFailure(stepKey));
                    case StepClaimDisposition.Waiting:
                    case StepClaimDisposition.Acquired:
                        {
                            var delivery = await store.TryDeliverSignalAsync(
                                claim.Step.Id,
                                ownerId,
                                leaseGeneration,
                                signalName,
                                timeProvider.GetUtcNow(),
                                linkedCancellation.Token).ConfigureAwait(false);
                            if (delivery is { } delivered)
                            {
                                ZhinuDiagnostics.SignalsDeliveredCounter.Add(1);
                                activity?.SetStatus(ActivityStatusCode.Ok);
                                return Deserialize<T>(delivered.DataJson, outputType);
                            }
                            var parked = await ParkSignalWaitAsync(
                                claim.Step.Id,
                                stepKey,
                                claim.Step.Revision,
                                signalName,
                                timeout,
                                deadline,
                                linkedCancellation.Token).ConfigureAwait(false);
                            if (!parked.Supported)
                            {
                                // Stores without wait support keep in-worker polling.
                                if (deadline is { } waitDeadline &&
                                    timeProvider.GetUtcNow() > waitDeadline)
                                {
                                    throw new WorkflowTimeoutException(
                                        $"Signal '{signalName}' was not delivered before the wait deadline.");
                                }
                                await Task.Delay(
                                    options.PollInterval,
                                    timeProvider,
                                    linkedCancellation.Token).ConfigureAwait(false);
                                continue;
                            }
                            if (parked.Redrive)
                                continue;
                            if (parked.Expired)
                                throw new WorkflowTimeoutException(
                                    $"Signal '{signalName}' was not delivered before the wait deadline.");
                            throw new ParkedExecutionException(parked.WaitId);
                        }
                    default:
                        throw new WorkflowStateException(
                            $"Unknown claim result for step '{stepKey}'.");
                }
            }
        }
        finally
        {
            stepLock.Dispose();
        }
    }

    internal Task<T> WaitForLoopSignalAsync<T>(
        string stepKey,
        string signalName,
        ActivityGroupStepBinding? group,
        DurableLoopIterationIdentity iteration,
        string conditionStepKey,
        TimeSpan? timeout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(conditionStepKey);
        if (group is not null)
            ActivityGroupRuntime.ValidateBinding(WorkflowRunId, groupManifest, group, iteration);

        var dependenciesForWait = new HashSet<string>(StringComparer.Ordinal)
        {
            conditionStepKey
        };
        var ambientDependencies = ResolveDependencies(null);
        if (ambientDependencies is not null)
            dependenciesForWait.UnionWith(ambientDependencies);

        return WaitForSignalCoreAsync<T>(
            stepKey,
            signalName,
            timeout,
            group,
            cancellationToken,
            dependenciesForWait,
            serializeSignalInput: true);
    }

    /// <summary>
    /// Parks a signal wait durably and reports how the caller should proceed.
    /// Ready means a signal arrived after the last delivery attempt: drive
    /// delivery again. Expired means the persisted (or computed) deadline
    /// passed: fail with a timeout. Otherwise the wait is parked for a worker
    /// to resume later. Unsupported stores keep legacy in-worker polling.
    /// </summary>
    private async ValueTask<(bool Supported, bool Redrive, bool Expired, Guid WaitId)>
        ParkSignalWaitAsync(
        Guid stepId,
        string stepKey,
        int stepRevision,
        string signalName,
        TimeSpan? timeout,
        DateTimeOffset? engineDeadline,
        CancellationToken cancellationToken)
    {
        if (store is not IWorkflowWaitRepository waits)
            return (false, false, false, Guid.Empty);
        var existing = await waits.GetWaitAsync(WorkflowRunId, stepKey, cancellationToken)
            .ConfigureAwait(false);
        if (existing?.Status == WaitStatus.Ready)
            return (true, true, false, Guid.Empty);
        if (existing?.Status == WaitStatus.Cancelled)
            return (true, false, true, Guid.Empty);
        if (existing is null &&
            engineDeadline is { } deadline &&
            timeProvider.GetUtcNow() > deadline)
            return (true, false, true, Guid.Empty);
        var wait = await waits.ParkWaitAsync(
            new ParkWaitRequest
            {
                WorkflowRunId = WorkflowRunId,
                StepKey = stepKey,
                StepRevision = stepRevision,
                StepId = stepId,
                Kind = WaitKind.Signal,
                SignalName = signalName,
                Timeout = timeout,
                LeaseGeneration = leaseGeneration,
                Now = timeProvider.GetUtcNow()
            },
            cancellationToken).ConfigureAwait(false);
        return (true, false, false, wait.WaitId);
    }

    /// <summary>
    /// Parks a failed step's retry backoff durably instead of waiting
    /// in-worker. Returns null when the store has no wait support or no
    /// backoff is scheduled, in which case the caller waits in-worker.
    /// </summary>
    private async ValueTask<WorkflowWait?> TryParkRetryWaitAsync(
        WorkflowStepRun failedStep,
        CancellationToken cancellationToken)
    {
        if (store is not IWorkflowWaitRepository waits)
            return null;
        if (failedStep.AvailableAt is null)
            return null;
        return await waits.ParkWaitAsync(
            new ParkWaitRequest
            {
                WorkflowRunId = WorkflowRunId,
                StepKey = failedStep.StepKey,
                StepRevision = failedStep.Revision,
                StepId = failedStep.Id,
                Kind = WaitKind.Retry,
                AvailableAt = failedStep.AvailableAt,
                LeaseGeneration = leaseGeneration,
                Now = timeProvider.GetUtcNow()
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Consumes a parked retry wait when its backoff is due so completion is
    /// never blocked by a stale park. Other wait kinds are owned by their own
    /// delivery paths.
    /// </summary>
    private async ValueTask ConsumeRetryWaitAsync(
        WorkflowStepRun step,
        CancellationToken cancellationToken)
    {
        if (store is not IWorkflowWaitRepository waits)
            return;
        var wait = await waits.GetWaitAsync(WorkflowRunId, step.StepKey, cancellationToken)
            .ConfigureAwait(false);
        if (wait?.Kind != WaitKind.Retry ||
            wait.Status is not (WaitStatus.Parked or WaitStatus.Ready))
            return;
        if (step.AvailableAt is not null && step.AvailableAt > timeProvider.GetUtcNow())
            return;
        await waits.CompleteWaitAsync(wait.WaitId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Persists a caller-visible, replay-safe event with optional serialized data.
    /// Emitted events are committed atomically with state transitions and survive
    /// process restarts; subscribers can read them via <c>SubscribeAsync</c> or
    /// <c>GetEventsAsync</c>. Emitting the same key twice does not deduplicate.
    /// If an <see cref="IWorkflowEventPublisher"/> is registered, the committed
    /// event is also forwarded after the store write (best-effort; the store
    /// remains the authoritative source of events).
    /// </summary>
    public Task EmitAsync<TData>(
        string eventType,
        TData? data = default,
        CancellationToken cancellationToken = default) =>
        EmitCoreAsync(
            eventType,
            data,
            typeof(TData),
            cancellationToken);

    private async Task EmitCoreAsync(
        string eventType,
        object? data,
        Type dataType,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventType);
        ArgumentNullException.ThrowIfNull(dataType);
        if (IsRollback)
            return;
        var dataJson = data is null
            ? null
            : JsonSerializer.Serialize(data, dataType, serializerOptions);
        // While a step delegate is executing, buffer the emit so it commits
        // atomically with the step (see ExecuteClaimedAsync). Outside a step the
        // event is appended immediately in its own transaction.
        if (PendingStepEmits.Value is { } buffer)
        {
            buffer.Add(new PendingWorkflowEvent(eventType, dataJson));
            return;
        }
        var @event = await store.AppendEventAsync(
            WorkflowRunId,
            eventType,
            dataJson,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        onEventAppended?.Invoke(WorkflowRunId);
        if (eventPublisher is not null)
        {
            try
            {
                await eventPublisher.PublishAsync(
                    @event,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                throw new WorkflowEventPublisherException(
                    "A registered event publisher failed to forward a committed event.",
                    exception);
            }
        }
    }

    /// <summary>
    /// Executes one durable step per input, all in parallel, using step keys
    /// derived from <paramref name="stepKeyPrefix"/> and the item index
    /// (<c>"{prefix}.{index}"</c>). Each item is independently durable: after a
    /// restart, completed items are reused and only unfinished items re-run.
    /// Results are returned in the order of <paramref name="inputs"/>.
    /// </summary>
    public Task<IReadOnlyList<TOutput>> FanOutAsync<TInput, TOutput>(
        string stepKeyPrefix,
        IReadOnlyList<TInput> inputs,
        Func<TInput, WorkflowStepContext, CancellationToken, Task<TOutput>> operation,
        StepOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        RejectGroupedFanOut(options);
        ValidateStepKey(stepKeyPrefix);
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(operation);
        if (options?.FanOutGroup is not null)
            return RunGroupedFanOutAsync(stepKeyPrefix, inputs, null,
                (key, input, itemOptions, ct) => StepAsync(key, input, operation, itemOptions, ct),
                options, null, null, StepCompensationMode.None, cancellationToken);
        if (inputs.Count == 0)
            return Task.FromResult<IReadOnlyList<TOutput>>(
                Array.Empty<TOutput>());
        return FanOutCoreAsync(
            stepKeyPrefix,
            inputs,
            operation,
            options,
            cancellationToken);
    }

    /// <summary>
    /// Executes one durable step per input in parallel with stable caller
    /// supplied keys (<c>"{prefix}.{key}"</c>) and bounded concurrency.
    /// Unlike index keys, stable keys survive input reordering: completed
    /// items are reused by key, and an existing key with an incompatible
    /// input fails loudly instead of reusing the wrong result. Results are
    /// returned in the order of <paramref name="inputs"/>. Items execute in
    /// chunks of <see cref="FanOutOptions.MaxDegreeOfParallelism"/>: a chunk
    /// failure stops later chunks while in-flight items settle.
    /// </summary>
    public Task<IReadOnlyList<TOutput>> FanOutAsync<TInput, TOutput>(
        string stepKeyPrefix,
        IReadOnlyList<TInput> inputs,
        Func<TInput, string> keySelector,
        Func<TInput, WorkflowStepContext, CancellationToken, Task<TOutput>> operation,
        FanOutOptions options,
        StepOptions? stepOptions = null,
        CancellationToken cancellationToken = default)
    {
        RejectGroupedFanOut(stepOptions);
        ValidateStepKey(stepKeyPrefix);
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(keySelector);
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        if (stepOptions?.FanOutGroup is not null)
            return RunGroupedFanOutAsync(stepKeyPrefix, inputs, keySelector,
                (key, input, itemOptions, ct) => StepAsync(key, input, operation, itemOptions, ct),
                stepOptions, options.MaxDegreeOfParallelism, null, StepCompensationMode.None, cancellationToken);
        if (inputs.Count == 0)
            return Task.FromResult<IReadOnlyList<TOutput>>(Array.Empty<TOutput>());
        var keys = ValidateItemKeys(stepKeyPrefix, inputs, keySelector);
        return FanOutChunkedAsync(
            keys,
            inputs,
            (key, input, ct) => StepAsync(
                $"{stepKeyPrefix}.{key}",
                input,
                (value, step, stepCancellation) => operation(value, step, stepCancellation),
                stepOptions,
                ct),
            options.MaxDegreeOfParallelism,
            cancellationToken);
    }

    /// <summary>
    /// Executes one class-based durable step per input in parallel with stable
    /// keys and bounded concurrency. See the functional overload for key and
    /// chunking semantics.
    /// </summary>
    public Task<IReadOnlyList<TOutput>> FanOutAsync<TInput, TOutput>(
        string stepKeyPrefix,
        WorkflowStepReference<TInput, TOutput> step,
        IReadOnlyList<TInput> inputs,
        Func<TInput, string> keySelector,
        FanOutOptions options,
        StepOptions? stepOptions = null,
        CancellationToken cancellationToken = default,
        StepCompensationMode compensation = StepCompensationMode.None)
    {
        RejectGroupedFanOut(stepOptions);
        ValidateStepKey(stepKeyPrefix);
        ArgumentNullException.ThrowIfNull(step);
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(keySelector);
        ArgumentNullException.ThrowIfNull(options);
        if (!Enum.IsDefined(compensation))
            throw new ArgumentOutOfRangeException(nameof(compensation));
        options.Validate();
        if (stepOptions?.FanOutGroup is not null)
        {
            step.ImplementationKey.Validate(nameof(step));
            return RunGroupedFanOutAsync(stepKeyPrefix, inputs, keySelector,
                (key, input, itemOptions, ct) => StepAsync(key, step, input, itemOptions, ct, compensation),
                stepOptions, options.MaxDegreeOfParallelism, step.ImplementationKey.Value, compensation, cancellationToken);
        }
        if (inputs.Count == 0)
        {
            return Task.FromResult<IReadOnlyList<TOutput>>(
                Array.Empty<TOutput>());
        }
        var keys = ValidateItemKeys(stepKeyPrefix, inputs, keySelector);
        return FanOutChunkedAsync(
            keys,
            inputs,
            (key, input, ct) => StepAsync(
                $"{stepKeyPrefix}.{key}",
                step,
                input,
                stepOptions,
                ct,
                compensation),
            options.MaxDegreeOfParallelism,
            cancellationToken);
    }

    /// <summary>
    /// Executes one class-based durable step per input in parallel. The same
    /// typed implementation reference is used for every item; durable keys are
    /// <c>"{prefix}.{index}"</c> and results preserve input order.
    /// </summary>
    public Task<IReadOnlyList<TOutput>> FanOutAsync<TInput, TOutput>(
        string stepKeyPrefix,
        WorkflowStepReference<TInput, TOutput> step,
        IReadOnlyList<TInput> inputs,
        StepOptions? options = null,
        CancellationToken cancellationToken = default,
        StepCompensationMode compensation = StepCompensationMode.None)
    {
        RejectGroupedFanOut(options);
        ValidateStepKey(stepKeyPrefix);
        ArgumentNullException.ThrowIfNull(step);
        ArgumentNullException.ThrowIfNull(inputs);
        if (!Enum.IsDefined(compensation))
            throw new ArgumentOutOfRangeException(nameof(compensation));
        if (options?.FanOutGroup is not null)
        {
            step.ImplementationKey.Validate(nameof(step));
            return RunGroupedFanOutAsync(stepKeyPrefix, inputs, null,
                (key, input, itemOptions, ct) => StepAsync(key, step, input, itemOptions, ct, compensation),
                options, null, step.ImplementationKey.Value, compensation, cancellationToken);
        }
        if (inputs.Count == 0)
        {
            return Task.FromResult<IReadOnlyList<TOutput>>(
                Array.Empty<TOutput>());
        }

        return FanOutClassStepsCoreAsync(
            stepKeyPrefix,
            step,
            inputs,
            options,
            cancellationToken,
            compensation);
    }

    private void RejectGroupedFanOut(StepOptions? stepOptions)
    {
        if (stepOptions?.FanOutGroup?.ReplacesFanOutKey is not null && store is not IWorkflowGroupFanOutReplacementRepository)
            throw new WorkflowConfigurationException("Selection replacement requires a durable replacement repository capability.");
        if (IsInGroupedFanOutBody)
            throw new WorkflowConfigurationException("Nested dynamic fan-out is not supported inside a grouped fan-out body.");
        if (stepOptions?.Group is not null)
            throw new WorkflowConfigurationException("Direct Group cannot select a native fan-out item scope; use FanOutGroup.");
        if (stepOptions?.FanOutGroup is not null)
        {
            if (groupManifest is null || store is not IWorkflowGroupFanOutRepository)
                throw new WorkflowConfigurationException("Grouped fan-out requires an admitted manifest and durable fan-out repository capability.");
            if (stepOptions.GroupExecutionScope is not null)
                throw new WorkflowConfigurationException("This grouped fan-out profile supports root execution scope only.");
            stepOptions.Validate();
        }
    }

    private static IReadOnlyList<string> ValidateItemKeys<TInput>(
        string stepKeyPrefix,
        IReadOnlyList<TInput> inputs,
        Func<TInput, string> keySelector)
    {
        var keys = new string[inputs.Count];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < inputs.Count; i++)
        {
            var key = keySelector(inputs[i]);
            if (string.IsNullOrWhiteSpace(key))
                throw new ArgumentException(
                    $"Fan-out item {i} produced a blank stable key.",
                    nameof(keySelector));
            if (!seen.Add(key))
                throw new ArgumentException(
                    $"Fan-out item {i} duplicates stable key '{key}'.",
                    nameof(keySelector));
            ValidateStepKey($"{stepKeyPrefix}.{key}");
            keys[i] = key;
        }
        return keys;
    }

    private async Task<IReadOnlyList<TOutput>> FanOutChunkedAsync<TInput, TOutput>(
        IReadOnlyList<string> keys,
        IReadOnlyList<TInput> inputs,
        Func<string, TInput, CancellationToken, Task<TOutput>> runItem,
        int maxDegree,
        CancellationToken cancellationToken)
    {
        var results = new TOutput[keys.Count];
        for (var offset = 0; offset < keys.Count; offset += maxDegree)
        {
            var count = Math.Min(maxDegree, keys.Count - offset);
            var tasks = new Task<TOutput>[count];
            for (var j = 0; j < count; j++)
                tasks[j] = runItem(keys[offset + j], inputs[offset + j], cancellationToken);
            var completed = await Task.WhenAll(tasks).ConfigureAwait(false);
            completed.CopyTo(results, offset);
        }
        return results;
    }

    private async Task<IReadOnlyList<TOutput>> FanOutCoreAsync<TInput, TOutput>(
        string stepKeyPrefix,
        IReadOnlyList<TInput> inputs,
        Func<TInput, WorkflowStepContext, CancellationToken, Task<TOutput>> operation,
        StepOptions? options,
        CancellationToken cancellationToken)
    {
        var results = new TOutput[inputs.Count];
        var tasks = new Task<TOutput>[inputs.Count];
        for (var i = 0; i < inputs.Count; i++)
        {
            var index = i;
            var input = inputs[index];
            tasks[index] = StepAsync(
                $"{stepKeyPrefix}.{index}",
                input,
                (value, step, ct) => operation(value, step, ct),
                options,
                cancellationToken);
        }
        var completed = await Task.WhenAll(tasks).ConfigureAwait(false);
        completed.CopyTo(results, 0);
        return results;
    }

    private async Task<IReadOnlyList<TOutput>>
        FanOutClassStepsCoreAsync<TInput, TOutput>(
            string stepKeyPrefix,
            WorkflowStepReference<TInput, TOutput> step,
            IReadOnlyList<TInput> inputs,
            StepOptions? options,
            CancellationToken cancellationToken,
            StepCompensationMode compensation)
    {
        var tasks = new Task<TOutput>[inputs.Count];
        for (var index = 0; index < inputs.Count; index++)
        {
            tasks[index] = StepAsync(
                $"{stepKeyPrefix}.{index}",
                step,
                inputs[index],
                options,
                cancellationToken,
                compensation);
        }

        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    /// <summary>
    /// Starts a child workflow and durably waits for its result. The child is a
    /// regular run linked via <see cref="WorkflowRun.ParentRunId"/>; its id is
    /// derived deterministically from the parent run, step key, and the
    /// <c>child:start</c> step revision, so replays reuse the child while
    /// restarting the step creates a fresh child. Child failure or cancellation
    /// propagates to this step.
    /// </summary>
    public Task<TOutput> StartChildAsync<TInput, TOutput>(
        string stepKey,
        string workflowName,
        string workflowVersion,
        TInput input,
        CancellationToken cancellationToken = default) =>
        StartChildCoreAsync<TInput, TOutput>(
            stepKey,
            workflowName,
            workflowVersion,
            input,
            options: null,
            cancellationToken);

    /// <summary>
    /// Starts a child workflow with explicit deadline and metadata semantics.
    /// The effective child deadline is the earlier of the parent's deadline and
    /// <see cref="ChildRunOptions.Deadline"/>; metadata is only inherited when
    /// <see cref="ChildRunOptions.InheritMetadata"/> is set.
    /// </summary>
    public Task<TOutput> StartChildAsync<TInput, TOutput>(
        string stepKey,
        string workflowName,
        string workflowVersion,
        TInput input,
        ChildRunOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        return StartChildCoreAsync<TInput, TOutput>(
            stepKey,
            workflowName,
            workflowVersion,
            input,
            options,
            cancellationToken);
    }

    private async Task<TOutput> StartChildCoreAsync<TInput, TOutput>(
        string stepKey,
        string workflowName,
        string workflowVersion,
        TInput input,
        ChildRunOptions? options,
        CancellationToken cancellationToken)
    {
        ValidateStepKey(stepKey);
        using var activity = ZhinuDiagnostics.StartActivity(ZhinuDiagnostics.Activities.ChildExecute);
        activity?.SetTag(ZhinuDiagnostics.Attributes.WorkflowRunId, WorkflowRunId);
        activity?.SetTag(ZhinuDiagnostics.Attributes.StepKey, stepKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(workflowName);
        ArgumentException.ThrowIfNullOrWhiteSpace(workflowVersion);
        // Validate both parent boundaries before claiming either one. In
        // particular, an invalid wait binding must not admit a child first.
        ActivityGroupRuntime.ValidateBinding(WorkflowRunId, groupManifest, options?.StartGroup);
        ActivityGroupRuntime.ValidateBinding(WorkflowRunId, groupManifest, options?.WaitGroup);
        var request = new ChildRunCoordinator.ChildStartRequest(
            workflowName,
            workflowVersion,
            JsonSerializer.Serialize(input, serializerOptions),
            SerializationIdentity.TypeId(typeof(TInput)),
            SerializationIdentity.TypeId(typeof(TOutput)),
            options?.Deadline,
            options?.Metadata is null
                ? null
                : JsonSerializer.Serialize(options.Metadata, serializerOptions),
            options?.InheritMetadata ?? false);
        var childId = await StepAsync(
            $"{stepKey}:start",
            request,
            (value, step, ct) => childRuns.CreateChildRunAsync(
                WorkflowRunId,
                stepKey,
                step.Revision,
                value,
                ct),
            new StepOptions { Authorization = options?.StartAuthorization, Group = options?.StartGroup },
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return await StepAsync(
            $"{stepKey}:wait",
            childId,
            (value, step, ct) => childRuns.AwaitChildCoreAsync<TOutput>(
                value,
                step.StepKey,
                step.Revision,
                step.StepExecutionId,
                ct),
            new StepOptions
            {
                DependsOn = [$"{stepKey}:start"],
                Authorization = options?.WaitAuthorization,
                Group = options?.WaitGroup
            },
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<TOutput> ExecuteClaimedAsync<TInput, TOutput>(
        WorkflowStepRun step,
        TInput input,
        Func<TInput, WorkflowStepContext, CancellationToken, Task<TOutput>> operation,
        StepOptions configured,
        string outputType,
        IReadOnlyCollection<string>? dependencies,
        CompensationMetadata? compensation,
        CancellationToken cancellationToken)
    {
        using var activity = ZhinuDiagnostics.StartActivity(
            ZhinuDiagnostics.Activities.StepExecute);
        activity?.SetTag(ZhinuDiagnostics.Attributes.WorkflowRunId, WorkflowRunId);
        activity?.SetTag(ZhinuDiagnostics.Attributes.StepId, step.Id);
        activity?.SetTag(ZhinuDiagnostics.Attributes.StepKey, step.StepKey);
        activity?.SetTag(ZhinuDiagnostics.Attributes.StepRevision, step.Revision);
        activity?.SetTag(ZhinuDiagnostics.Attributes.LeaseGeneration, step.LeaseGeneration);
        var started = timeProvider.GetTimestamp();
        ZhinuDiagnostics.StepsExecutedCounter.Add(1);
        try
        {
            var owned = true;
            await ConsumeRetryWaitAsync(step, cancellationToken).ConfigureAwait(false);
            while (true)
            {
                if (!owned)
                {
                    // Re-acquire after backoff through the shared acquisition
                    // loop: only a fresh Acquired step may enter the delegate.
                    var reacquired = await ClaimAcquisition.AcquireAsync(
                        waitCancellation => ClaimAsync(
                            step.StepKey, step.InputJson, step.InputType, step.InputHash,
                            outputType, dependencies, compensation,
                            step.ImplementationKey, waitCancellation, step.AuthorizationDeclarationHash, configured.Group, configured.FanOutClaim),
                        (waiting, waitCancellation) => WaitUntilAsync(
                            waiting.Step.AvailableAt,
                            waitCancellation),
                        _ => new WorkflowStateException(
                            $"Retry for step '{step.StepKey}' could not be acquired."),
                        timeProvider,
                        options.PollInterval,
                        cancellationToken).ConfigureAwait(false);
                    if (reacquired.Disposition == StepClaimDisposition.Reused)
                        return Deserialize<TOutput>(reacquired.Step.OutputJson, outputType);
                    step = reacquired.Step;
                }
                owned = false;
                activity?.SetTag(ZhinuDiagnostics.Attributes.StepAttempt, step.Attempt);
                var completed = false;
                TOutput? completedOutput = default;
                using var authorizationCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                await using var authorizationRenewal = options.ExecutionAuthorization is null ? null :
                    new LeaseRenewal(timeProvider, options.LeaseRenewalInterval,
                        token => ((IWorkflowAuthorizationRepository)store).RenewAuthorizationClaimLeaseAsync(
                            WorkflowRunId, step.Id, false, ownerId, leaseGeneration, timeProvider.GetUtcNow(),
                            timeProvider.GetUtcNow() + options.LeaseDuration, token),
                        _ => { authorizationCancellation.Cancel(); return ValueTask.CompletedTask; });
                try
                {
                    await authorizationGate.AuthorizeAsync(WorkflowRunId, step.Id, step.StepKey, step.Revision,
                        leaseGeneration, step.Attempt, false, step.AuthorizationDeclarationHash ??
                            WorkflowAuthorizationCodec.Declaration(configured.Authorization, configured.CompensationAuthorization),
                        configured.Authorization, authorizationCancellation.Token).ConfigureAwait(false);
                }
                catch (WorkflowAuthorizationException)
                {
                    Interlocked.Exchange(ref authorizationBlocked, 1);
                    throw;
                }
                using (var timeoutCancellation = configured.ExecutionTimeout is null
                    ? null
                    : new CancellationTokenSource(configured.ExecutionTimeout.Value, timeProvider))
                using (var executionCancellation = timeoutCancellation is null
                    ? CancellationTokenSource.CreateLinkedTokenSource(authorizationCancellation.Token)
                    : CancellationTokenSource.CreateLinkedTokenSource(authorizationCancellation.Token, timeoutCancellation.Token))
                await using (var renewal = new LeaseRenewal(
                    timeProvider,
                    options.LeaseRenewalInterval,
                    token => store.RenewStepLeaseAsync(
                        step.Id,
                        ownerId,
                        timeProvider.GetUtcNow() + options.LeaseDuration,
                        token),
                    _ =>
                    {
                        executionCancellation.Cancel();
                        return ValueTask.CompletedTask;
                    }))
                {
                    try
                    {
                        var buffer = new List<PendingWorkflowEvent>();
                        PendingStepEmits.Value = buffer;
                        try
                        {
                            var output = await operation(
                                input,
                                new WorkflowStepContext(
                                    WorkflowRunId,
                                    step.Id,
                                    step.StepKey,
                                    step.Attempt,
                                    step.Revision,
                                    false,
                                    (artifact, token) => PublishStepArtifactAsync(
                                        step, artifact, token),
                                    (eventType, data, dataType, token) => EmitCoreAsync(
                                        eventType, data, dataType, token)),
                                executionCancellation.Token).ConfigureAwait(false);
                            var outputJson = JsonSerializer.Serialize(output, serializerOptions);
                            var committed = await store.CompleteStepWithEventsAsync(
                                step.Id,
                                ownerId,
                                outputJson,
                                timeProvider.GetUtcNow(),
                                buffer.Count == 0 ? null : buffer,
                                cancellationToken).ConfigureAwait(false);
                            // Forward events emitted inside the step now that they are
                            // durably committed with it (the leading step-completed event
                            // is not part of the emit stream).
                            onEventAppended?.Invoke(WorkflowRunId);
                            if (eventPublisher is not null)
                            {
                                foreach (var @event in committed.Skip(1))
                                {
                                    try
                                    {
                                        await eventPublisher.PublishAsync(
                                            @event,
                                            cancellationToken).ConfigureAwait(false);
                                    }
                                    catch (Exception exception)
                                    {
                                        throw new WorkflowEventPublisherException(
                                            "A registered event publisher failed to forward a committed event.",
                                            exception);
                                    }
                                }
                            }
                            activity?.SetStatus(ActivityStatusCode.Ok);
                            completed = true;
                            completedOutput = output;
                        }
                        finally
                        {
                            PendingStepEmits.Value = null;
                        }
                    }
                    catch (OperationCanceledException) when (
                        timeoutCancellation?.IsCancellationRequested == true &&
                        !cancellationToken.IsCancellationRequested)
                    {
                        var timeout = new WorkflowTimeoutException(
                            $"Workflow step '{step.StepKey}' exceeded its execution timeout.");
                        step = await RecordFailureAsync(
                            step, timeout, configured.Retry, outputType, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (authorizationCancellation.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (ParkedExecutionException)
                    {
                        // Parking is not a failure: release capacity without
                        // recording anything against the step.
                        throw;
                    }
                    catch (Exception exception) when (!configured.Retry.IsRetryable(exception))
                    {
                        // Permanent failures skip backoff: record terminally
                        // with the attempt policy exhausted.
                        step = await RecordFailureAsync(
                            step,
                            exception,
                            configured.Retry with { MaxAttempts = 1 },
                            outputType,
                            cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception exception)
                    {
                        step = await RecordFailureAsync(
                            step, exception, configured.Retry, outputType, cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
                if (completed)
                    return completedOutput!;

                if (step.Status == StepStatus.Failed)
                {
                    ZhinuDiagnostics.StepsFailedCounter.Add(1);
                    throw new WorkflowStepFailedException(
                        step.StepKey, step.Error ?? UnknownFailure(step.StepKey));
                }
                var parked = await TryParkRetryWaitAsync(step, cancellationToken)
                    .ConfigureAwait(false);
                if (parked is null)
                {
                    await WaitUntilAsync(step.AvailableAt, cancellationToken).ConfigureAwait(false);
                    continue;
                }
                throw new ParkedExecutionException(parked.WaitId);
            }
        }
        catch (Exception exception)
        {
            ZhinuDiagnostics.RecordException(activity, exception);
            throw;
        }
        finally
        {
            ZhinuDiagnostics.StepDurationHistogram.Record(
                timeProvider.GetElapsedTime(started).TotalSeconds);
        }
    }

    private async Task<WorkflowStepRun> RecordFailureAsync(
        WorkflowStepRun step,
        Exception exception,
        RetryPolicy retry,
        string outputType,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var error = WorkflowError.FromException(exception, now, step.Attempt);
        var retryAt = step.Attempt < retry.MaxAttempts
            ? now + retry.DelayAfter(step.Attempt)
            : (DateTimeOffset?)null;
        if (retryAt is not null)
        {
            ZhinuDiagnostics.StepsRetriedCounter.Add(1);
            Activity.Current?.SetTag(ZhinuDiagnostics.Attributes.RetryScheduled, true);
        }
        await store.FailStepAsync(
            step.Id,
            ownerId,
            error,
            retryAt,
            now,
            cancellationToken).ConfigureAwait(false);
        return step with
        {
            Status = retryAt is null ? StepStatus.Failed : StepStatus.Waiting,
            AvailableAt = retryAt,
            Error = error,
            LeaseOwner = null,
            LeaseExpiresAt = null,
            OutputType = outputType
        };
    }

    private ValueTask<StepClaimResult> ClaimAsync(
        string stepKey,
        string? inputJson,
        string? inputType,
        string? inputHash,
        string outputType,
        IReadOnlyCollection<string>? dependencies,
        CompensationMetadata? compensation,
        string? implementationKey,
        CancellationToken cancellationToken,
        string? authorizationDeclarationHash = null,
        ActivityGroupStepBinding? group = null,
        ActivityGroupFanOutItemClaim? fanOut = null)
    {
        var now = timeProvider.GetUtcNow();
        return store.ClaimStepAsync(
            new StepClaimRequest
            {
                WorkflowRunId = WorkflowRunId,
                GroupManifestDigest = groupManifest?.ManifestDigest,
                Group = group,
                FanOut = fanOut,
                StepKey = stepKey,
                ImplementationKey = implementationKey,
                InputJson = inputJson,
                InputType = inputType,
                InputHash = inputHash,
                OutputType = outputType,
                OwnerId = ownerId,
                Now = now,
                LeaseExpiresAt = now + options.LeaseDuration,
                LeaseGeneration = leaseGeneration,
                DependsOn = dependencies,
                Compensation = compensation,
                AllowSupersede = allowStepSupersede,
                AuthorizationDeclarationHash = authorizationDeclarationHash
            },
            cancellationToken);
    }

    private bool IsRollback => replaySteps is not null;

    /// <summary>
    /// A compensation registered during a rollback replay, bound to the
    /// committed forward result the workflow produced and ready to execute.
    /// </summary>
    internal sealed record CompensationInvocation(
        string StepKey,
        WorkflowStepCompensation Compensation,
        Func<WorkflowStepCompensation, CancellationToken, Task> Execute);

    /// <summary>Compensations registered while the workflow replayed in rollback mode.</summary>
    internal IReadOnlyList<CompensationInvocation> RollbackInvocations =>
        rollbackInvocations;

    private TOutput ResolveRollbackStep<TOutput>(
        string stepKey,
        string outputType,
        Func<TOutput, WorkflowStepContext, CancellationToken, Task>? compensation,
        string? implementationKey,
        StepOptions? configured = null)
    {
        if (!replaySteps!.TryGetValue(stepKey, out var stored))
        {
            throw new WorkflowStateException(
                $"Step '{stepKey}' has no committed result to replay during rollback.");
        }
        if (!string.Equals(
                stored.ImplementationKey,
                implementationKey,
                StringComparison.Ordinal))
        {
            throw new WorkflowStateException(
                $"Step key '{stepKey}' was reused with a different implementation key.");
        }
        if (rollbackCompensations is not null &&
            rollbackCompensations.TryGetValue(stepKey, out var row) &&
            row.InputJson is not null)
        {
            if (compensation is null)
            {
                throw new WorkflowStateException(
                    $"Workflow definition no longer registers a compensation for step '{stepKey}'.");
            }
            if (options.ExecutionAuthorization is not null &&
                row.AuthorizationDeclarationJson != WorkflowAuthorizationCodec.SerializeDeclaration(configured?.CompensationAuthorization))
                throw new WorkflowAuthorizationException("Durable compensation declaration no longer matches its registered definition.");
            var result = Deserialize<TOutput>(row.InputJson, outputType);
            rollbackInvocations.Add(new CompensationInvocation(
                stepKey,
                row,
                (claim, ct) => compensation(result, new WorkflowStepContext(
                    WorkflowRunId, claim.Id, stepKey, claim.Attempt, claim.Revision, isCompensation: true), ct)));
            return result;
        }
        return Deserialize<TOutput>(stored.OutputJson, outputType);
    }

    private async Task CompensateClassStepAsync<TInput, TOutput>(
        string stepKey,
        StepImplementationKey implementationKey,
        WorkflowStepContext context,
        TOutput output,
        CancellationToken cancellationToken)
    {
        var input = DeserializeRollbackInput<TInput>(stepKey);
        await using var lease = await workflowStepResolver
            .ResolveAsync<IWorkflowStep<TInput, TOutput>>(
                implementationKey,
                cancellationToken)
            .ConfigureAwait(false);
        if (lease.Step is not ICompensatingWorkflowStep<TInput, TOutput> compensatingStep)
        {
            throw new WorkflowConfigurationException(
                $"Workflow step '{implementationKey}' has durable compensation metadata but its current " +
                $"implementation does not implement '{typeof(ICompensatingWorkflowStep<TInput, TOutput>).FullName}'.");
        }
        Activity.Current?.SetTag(
            ZhinuDiagnostics.Attributes.StepImplementationKey,
            implementationKey.Value);
        Activity.Current?.SetTag(
            ZhinuDiagnostics.Attributes.StepImplementationType,
            lease.Step.GetType().FullName);
        await compensatingStep.CompensateAsync(
            context,
            input,
            output,
            cancellationToken).ConfigureAwait(false);
    }

    private TInput DeserializeRollbackInput<TInput>(string stepKey)
    {
        if (!replaySteps!.TryGetValue(stepKey, out var stored))
        {
            throw new WorkflowStateException(
                $"Step '{stepKey}' has no committed input to compensate.");
        }
        var expectedType = SerializationIdentity.TypeId(typeof(TInput));
        if (!string.Equals(stored.InputType, expectedType, StringComparison.Ordinal))
        {
            throw new WorkflowSerializationException(
                $"Stored input type for step '{stepKey}' does not match '{expectedType}'.");
        }
        return Deserialize<TInput>(
            stored.InputJson,
            expectedType);
    }

    private async Task WaitUntilAsync(
        DateTimeOffset? availableAt,
        CancellationToken cancellationToken)
    {
        if (availableAt is null)
            throw new WorkflowStateException("Waiting step has no available time.");
        while (true)
        {
            var delay = availableAt.Value - timeProvider.GetUtcNow();
            if (delay <= TimeSpan.Zero)
                return;
            await Task.Delay(delay, timeProvider, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private T Deserialize<T>(string? json, string expectedType) =>
        StepResultSerializer.Deserialize<T>(json, expectedType, serializerOptions);

    private static WorkflowError UnknownFailure(string stepKey) => new()
    {
        Type = ContractTypeIdentity.FullName(typeof(WorkflowStateException))!,
        Message = $"Step '{stepKey}' has no persisted failure details.",
        Timestamp = DateTimeOffset.MinValue
    };

    private static void ValidateStepKey(string stepKey) =>
        ArgumentException.ThrowIfNullOrWhiteSpace(stepKey);

    private ValueTask<WorkflowArtifactReference> PublishStepArtifactAsync(
        WorkflowStepRun step,
        WorkflowArtifactDescriptor artifact,
        CancellationToken cancellationToken)
    {
        ValidateArtifact(artifact);
        return new ValueTask<WorkflowArtifactReference>(
            PublishArtifactCoreAsync(artifact, step, cancellationToken));
    }

    private async Task<WorkflowArtifactReference> PublishArtifactCoreAsync(
        WorkflowArtifactDescriptor artifact,
        WorkflowStepRun? step,
        CancellationToken cancellationToken)
    {
        using var activity = ZhinuDiagnostics.StartActivity(
            ZhinuDiagnostics.Activities.ArtifactPublish);
        activity?.SetTag(ZhinuDiagnostics.Attributes.WorkflowRunId, WorkflowRunId);
        activity?.SetTag(ZhinuDiagnostics.Attributes.StepKey, step?.StepKey);
        activity?.SetTag(ZhinuDiagnostics.Attributes.StepRevision, step?.Revision);
        activity?.SetTag(ZhinuDiagnostics.Attributes.ArtifactName, artifact.Name);
        activity?.SetTag(ZhinuDiagnostics.Attributes.ArtifactType, artifact.ArtifactType);
        try
        {
            var validationContext = new ArtifactValidationContext
            {
                WorkflowRunId = WorkflowRunId,
                ProducerStepKey = step?.StepKey,
                ProducerStepRevision = step?.Revision
            };
            foreach (var validator in options.ArtifactValidators)
            {
                await validator.ValidateAsync(
                    artifact,
                    validationContext,
                    cancellationToken).ConfigureAwait(false);
            }
            var publication = await store.PublishArtifactAsync(
                new ArtifactPublicationRequest
                {
                    WorkflowRunId = WorkflowRunId,
                    StepExecutionId = step?.Id,
                    ProducerStepKey = step?.StepKey,
                    ProducerStepRevision = step?.Revision,
                    ProducerLeaseOwner = step is null ? null : ownerId,
                    Artifact = artifact,
                    Now = timeProvider.GetUtcNow()
                },
                cancellationToken).ConfigureAwait(false);
            activity?.SetTag(
                ZhinuDiagnostics.Attributes.ArtifactId,
                publication.Artifact.Id);
            activity?.SetTag(
                ZhinuDiagnostics.Attributes.ArtifactRevision,
                publication.Artifact.Revision);
            activity?.SetTag(
                ZhinuDiagnostics.Attributes.ArtifactCreated,
                publication.Created);
            if (publication.Created)
            {
                ZhinuDiagnostics.ArtifactsPublishedCounter.Add(1);
                onEventAppended?.Invoke(WorkflowRunId);
                if (eventPublisher is not null && publication.Event is not null)
                {
                    try
                    {
                        await eventPublisher.PublishAsync(
                            publication.Event,
                            cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception exception)
                    {
                        throw new WorkflowEventPublisherException(
                            "A registered event publisher failed to forward a committed artifact event.",
                            exception);
                    }
                }
            }
            activity?.SetStatus(ActivityStatusCode.Ok);
            return publication.Artifact;
        }
        catch (Exception exception)
        {
            ZhinuDiagnostics.RecordException(activity, exception);
            throw;
        }
    }

    private static void ValidateArtifact(WorkflowArtifactDescriptor artifact)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        ArgumentException.ThrowIfNullOrWhiteSpace(artifact.Name);
        ArgumentException.ThrowIfNullOrWhiteSpace(artifact.ArtifactType);
        ArgumentException.ThrowIfNullOrWhiteSpace(artifact.Location);
    }

    private readonly record struct Unit
    {
        public static Unit Value => default;
    }

    private readonly record struct DurableDelayMarker;
}
