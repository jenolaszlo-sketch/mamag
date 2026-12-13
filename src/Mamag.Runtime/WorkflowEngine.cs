using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mamag.Runtime.Execution.Outcomes;
using Mamag.Runtime.Execution.Steps;
using Mamag.Runtime.Subscriptions;

namespace Mamag.Runtime;

/// <summary>
/// Runs registered workflows against an explicit durable store. The engine is
/// embedded and does not require a server, scheduler, or message broker.
/// </summary>
public sealed class WorkflowEngine : IWorkflowRuntime, IWorkflowClient,
    IIdempotentWorkflowClient, IWorkflowAdministration, IWorkflowStarter,
    IWorkflowReader, IWorkflowSnapshotReader, IWorkflowOperator, IHostedWorkflowRuntime, IWorkflowEventPageReader,
    IAsyncDisposable
{
    private readonly IWorkflowStore store;
    private readonly IWorkflowRegistry registry;
    private readonly ZhinuOptions options;
    private readonly JsonSerializerOptions serializerOptions;
    private readonly TimeProvider timeProvider;
    private readonly ILogger<WorkflowEngine> logger;
    private readonly IWorkflowEventPublisher? eventPublisher;
    private readonly string ownerId =
        $"process-{Environment.ProcessId}-{Guid.NewGuid():N}";
    private readonly LeaseRecoveryScheduler leaseRecovery;
    private readonly RunExecutionPipeline executionPipeline;
    private readonly RunScanner scanner;
    private readonly RollbackCoordinator rollbackCoordinator;
    private readonly RollbackAndRestartCoordinator rollbackAndRestart;
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource>
        runningCancellations = new();
    private readonly EventSubscriptionHub eventSubscriptions = new();
    private int disposed;

    /// <summary>Creates an independently bounded reader; the caller owns its lifetime.</summary>
    public WorkflowGroupReader CreateGroupReader(WorkflowGroupQueryOptions? options = null,
        IWorkflowGroupReadAuthorizer? authorizer = null) => new(store, options, timeProvider, authorizer);

    public WorkflowEngine(
        IWorkflowStore store,
        IWorkflowRegistry registry,
        ZhinuOptions? options = null,
        JsonSerializerOptions? serializerOptions = null,
        TimeProvider? timeProvider = null,
        ILogger<WorkflowEngine>? logger = null,
        IWorkflowEventPublisher? eventPublisher = null)
        : this(
            store,
            registry,
            options,
            serializerOptions,
            timeProvider,
            logger,
            eventPublisher,
            workflowStepResolver: null)
    {
    }

    /// <summary>
    /// Creates an engine with a provider-neutral class-based step resolver.
    /// Each resolver lease owns the resources for one execution or
    /// compensation attempt.
    /// </summary>
    public WorkflowEngine(
        IWorkflowStore store,
        IWorkflowRegistry registry,
        ZhinuOptions? options,
        JsonSerializerOptions? serializerOptions,
        TimeProvider? timeProvider,
        ILogger<WorkflowEngine>? logger,
        IWorkflowEventPublisher? eventPublisher,
        IWorkflowStepResolver? workflowStepResolver)
    {
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        this.registry = registry ?? throw new ArgumentNullException(nameof(registry));
        this.options = (options ?? new ZhinuOptions()).Clone();
        this.options.Validate();
        if (this.options.ExecutionAuthorization is not null && store is not IWorkflowAuthorizationRepository)
            throw new WorkflowConfigurationException("Protected execution requires an authorization-capable workflow store.");
        this.serializerOptions = serializerOptions is null
            ? ZhinuJsonDefaults.CreateDefault()
            : ZhinuJsonDefaults.CloneAndFreeze(serializerOptions);
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.logger = logger ?? NullLogger<WorkflowEngine>.Instance;
        this.eventPublisher = eventPublisher;
        leaseRecovery = new LeaseRecoveryScheduler(
            store,
            this.options,
            this.timeProvider);
        var outcomeHandler = new RunOutcomeHandler(
            store,
            ownerId,
            this.timeProvider,
            this.logger,
            NotifyEventAppended);
        var compensationExecutor = new CompensationExecutor(
            store,
            registry,
            this.options,
            this.serializerOptions,
            this.timeProvider,
            eventPublisher,
            ownerId,
            NotifyEventAppended,
            workflowStepResolver);
        rollbackCoordinator = new RollbackCoordinator(
            store,
            this.options,
            this.serializerOptions,
            this.timeProvider,
            this.logger,
            ownerId,
            NotifyEventAppended,
            compensationExecutor);
        rollbackAndRestart = new RollbackAndRestartCoordinator(
            store,
            this.options,
            this.serializerOptions,
            this.timeProvider,
            this.logger,
            ownerId,
            NotifyEventAppended,
            compensationExecutor);
        executionPipeline = new RunExecutionPipeline(
            store,
            registry,
            this.options,
            this.serializerOptions,
            this.timeProvider,
            this.logger,
            eventPublisher,
            ownerId,
            runningCancellations,
            NotifyEventAppended,
            (workflowRunId, cancellationToken) =>
                rollbackAndRestart.ResumeAsync(
                    workflowRunId,
                    cancellationToken),
            outcomeHandler,
            workflowStepResolver);
        scanner = new RunScanner(
            store,
            this.options,
            this.timeProvider,
            leaseRecovery,
            (workflowRunId, cancellationToken) =>
                ExecuteAsync(workflowRunId, cancellationToken),
            this.logger);
    }

    /// <summary>Preserves the pre-authority-binding binary start contract.</summary>
    public Task<Guid> StartAsync<TInput>(
        string workflowName, string workflowVersion, TInput input,
        Guid? workflowRunId, DateTimeOffset? deadline, object? metadata,
        CancellationToken cancellationToken) =>
        StartAsync(workflowName, workflowVersion, input, workflowRunId,
            deadline, metadata, authoritySubjectBinding: null, cancellationToken);

    /// <summary>Creates a pending durable run without waiting for its execution.</summary>
    public async Task<Guid> StartAsync<TInput>(
        string workflowName,
        string workflowVersion,
        TInput input,
        Guid? workflowRunId = null,
        DateTimeOffset? deadline = null,
        object? metadata = null,
        string? authoritySubjectBinding = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await leaseRecovery.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var registration = registry.Get(workflowName, workflowVersion);
        var groupManifest = ActivityGroupRuntime.Capture(registration, store);
        if (registration.InputType != typeof(TInput))
        {
            throw new ArgumentException(
                $"Workflow '{workflowName}' version '{workflowVersion}' expects input type '{registration.InputType}', not '{typeof(TInput)}'.",
                nameof(input));
        }
        var id = workflowRunId ?? Guid.NewGuid();
        var inputJson = registration.SerializeInput(input, serializerOptions);
        ValidateAuthoritySubjectBinding(authoritySubjectBinding);
        if (workflowRunId is not null)
        {
            var existing = await store.GetRunAsync(id, cancellationToken)
                .ConfigureAwait(false);
            if (existing is not null)
            {
                if (existing.WorkflowName == workflowName &&
                    existing.WorkflowVersion == workflowVersion &&
                    existing.InputType ==
                        SerializationIdentity.TypeId(registration.InputType) &&
                    existing.InputJson == inputJson &&
                    string.Equals(
                        existing.DefinitionFingerprint,
                        registration.DefinitionFingerprint,
                        StringComparison.Ordinal) &&
                    string.Equals(
                        existing.AuthoritySubjectBinding,
                        authoritySubjectBinding,
                        StringComparison.Ordinal))
                {
                    WorkflowAuthorizationGate.ValidateBinding(existing, this.options);
                    await ActivityGroupRuntime.ValidateRunAsync(store, existing, groupManifest, cancellationToken)
                        .ConfigureAwait(false);
                    await EnsureGenerationBindingAsync(
                        id,
                        registration.DefinitionFingerprint,
                        workflowName,
                        workflowVersion,
                        cancellationToken).ConfigureAwait(false);
                    return id;
                }
                throw new WorkflowStateException(
                    $"Workflow run ID '{id:D}' is already associated with a different workflow, input, or authority binding.");
            }
        }
        var now = timeProvider.GetUtcNow();
        var fingerprint = registration.DefinitionFingerprint;
        try
        {
            await ActivityGroupRuntime.CreateRunAsync(store,
                new WorkflowRun
                {
                    Id = id,
                    WorkflowName = workflowName,
                    WorkflowVersion = workflowVersion,
                    Status = WorkflowStatus.Pending,
                    CreatedAt = now,
                    UpdatedAt = now,
                    InputJson = inputJson,
                    InputType = SerializationIdentity.TypeId(registration.InputType),
                    OutputType = SerializationIdentity.TypeId(registration.OutputType),
                    Deadline = deadline,
                    MetadataJson = metadata is null
                        ? null
                        : JsonSerializer.Serialize(metadata, serializerOptions),
                    DefinitionFingerprint = fingerprint,
                    GroupManifestDigest = groupManifest?.ManifestDigest,
                    AuthorizationProviderId = this.options.ExecutionAuthorization?.ProviderId,
                    AuthorizationBindingId = this.options.ExecutionAuthorization is { } authority
                        ? WorkflowAuthorizationCodec.Binding(authority) : null,
                    AuthoritySubjectBinding = authoritySubjectBinding,
                    TraceId = (Activity.Current?.TraceId ?? ActivityTraceId.CreateRandom())
                        .ToHexString()
                },
                groupManifest, cancellationToken).ConfigureAwait(false);
        }
        catch (WorkflowConcurrencyException) when (workflowRunId is not null)
        {
            // A concurrent identical start won the creation race. Converge on
            // the admitted record instead of failing the retry.
            return await StartAsync(
                workflowName, workflowVersion, input, workflowRunId,
                deadline, metadata, authoritySubjectBinding, cancellationToken).ConfigureAwait(false);
        }
        await BindFirstGenerationAsync(
            id,
            fingerprint,
            workflowName,
            workflowVersion,
            cancellationToken).ConfigureAwait(false);
        logger.LogInformation(
            ZhinuLogEvents.RunCreated,
            "Created workflow {WorkflowRunId} for {WorkflowName} version {WorkflowVersion}.",
            id,
            workflowName,
            workflowVersion);
        ZhinuDiagnostics.RunsStartedCounter.Add(
            1,
            new KeyValuePair<string, object?>(ZhinuDiagnostics.Attributes.WorkflowName, workflowName),
            new KeyValuePair<string, object?>(ZhinuDiagnostics.Attributes.WorkflowVersion, workflowVersion));
        return id;
    }

    /// <summary>
    /// Binds a run to its first execution generation. Each started or forked
    /// run opens its own instance: exactly one generation owns forward
    /// progression per instance, so sharing the source instance would violate
    /// single ownership.
    /// </summary>
    private Task BindFirstGenerationAsync(
        Guid workflowRunId,
        string? planRevision,
        string workflowName,
        string workflowVersion,
        CancellationToken cancellationToken) =>
        InitialGenerationBinding.BindAsync(
            store, workflowRunId, planRevision, workflowName, workflowVersion,
            cancellationToken).AsTask();

    /// <summary>
    /// Heals runs created without a generation binding (legacy runs, or a
    /// crash between run creation and binding on an idempotent retry), and
    /// completes an interrupted initial admission. See
    /// <see cref="InitialGenerationBinding"/> for the recovery rule.
    /// </summary>
    private Task EnsureGenerationBindingAsync(
        Guid workflowRunId,
        string? planRevision,
        string workflowName,
        string workflowVersion,
        CancellationToken cancellationToken) =>
        InitialGenerationBinding.EnsureAsync(
            store, workflowRunId, planRevision, workflowName, workflowVersion,
            cancellationToken).AsTask();

    private async ValueTask ValidateGroupOperationAsync(Guid workflowRunId, CancellationToken cancellationToken)
    {
        var run = await store.GetRunAsync(workflowRunId, cancellationToken).ConfigureAwait(false);
        if (run?.GroupManifestDigest is null)
            return; // Preserve the operation's existing not-found result.
        registry.TryGet(run.WorkflowName, run.WorkflowVersion, out var registration);
        if (registration is null)
            throw new WorkflowDefinitionUnavailableException(run.WorkflowName, run.WorkflowVersion);
        var manifest = registration is null ? null : ActivityGroupRuntime.Capture(registration, store);
        await ActivityGroupRuntime.ValidateRunAsync(store, run, manifest, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Preserves the pre-authority-binding binary handle-start contract.</summary>
    public Task<WorkflowHandle<TOutput>> StartHandleAsync<TInput, TOutput>(
        string workflowName, string workflowVersion, TInput input,
        Guid? workflowRunId, DateTimeOffset? deadline, object? metadata,
        CancellationToken cancellationToken) =>
        StartHandleAsync<TInput, TOutput>(workflowName, workflowVersion, input,
            workflowRunId, deadline, metadata, authoritySubjectBinding: null, cancellationToken);

    /// <summary>Starts a run and returns a typed durable handle.</summary>
    public async Task<WorkflowHandle<TOutput>> StartHandleAsync<TInput, TOutput>(
        string workflowName, string workflowVersion, TInput input,
        Guid? workflowRunId = null, DateTimeOffset? deadline = null,
        object? metadata = null, string? authoritySubjectBinding = null,
        CancellationToken cancellationToken = default)
    {
        var registration = registry.Get(workflowName, workflowVersion);
        if (registration.OutputType != typeof(TOutput))
        {
            throw new ArgumentException(
                $"Workflow '{workflowName}' version '{workflowVersion}' returns '{registration.OutputType}', not '{typeof(TOutput)}'.",
                nameof(TOutput));
        }
        var id = await StartAsync(workflowName, workflowVersion, input,
            workflowRunId, deadline, metadata, authoritySubjectBinding, cancellationToken).ConfigureAwait(false);
        return new WorkflowHandle<TOutput>(this, id);
    }

    /// <summary>Creates a typed handle for an existing durable run.</summary>
    public WorkflowHandle<TOutput> GetHandle<TOutput>(Guid workflowRunId)
    {
        ThrowIfDisposed();
        return new WorkflowHandle<TOutput>(this, workflowRunId);
    }

    /// <summary>Preserves the pre-authority-binding binary run contract.</summary>
    public Task<TOutput> RunAsync<TInput, TOutput>(
        string workflowName, string workflowVersion, TInput input,
        Guid? workflowRunId, DateTimeOffset? deadline, object? metadata,
        CancellationToken cancellationToken) =>
        RunAsync<TInput, TOutput>(workflowName, workflowVersion, input,
            workflowRunId, deadline, metadata, authoritySubjectBinding: null, cancellationToken);

    /// <summary>Starts, executes, and waits for one workflow result.</summary>
    public async Task<TOutput> RunAsync<TInput, TOutput>(
        string workflowName,
        string workflowVersion,
        TInput input,
        Guid? workflowRunId = null,
        DateTimeOffset? deadline = null,
        object? metadata = null,
        string? authoritySubjectBinding = null,
        CancellationToken cancellationToken = default)
    {
        var id = await StartAsync(
            workflowName,
            workflowVersion,
            input,
            workflowRunId,
            deadline,
            metadata,
            authoritySubjectBinding,
            cancellationToken).ConfigureAwait(false);
        await ExecuteAsync(id, cancellationToken).ConfigureAwait(false);
        return await WaitForCompletionAsync<TOutput>(
            id,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Executes or resumes one run. Completed step results reconstruct values
    /// while code outside step boundaries may execute again.
    /// </summary>
    public async Task ExecuteAsync(
        Guid workflowRunId,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await leaseRecovery.EnsureInitializedAsync(cancellationToken)
            .ConfigureAwait(false);
        var diagnosticRun = await store.GetRunAsync(workflowRunId, cancellationToken)
            .ConfigureAwait(false);
        using var activity = ZhinuDiagnostics.StartWorkflowActivity(diagnosticRun);
        var started = timeProvider.GetTimestamp();
        ZhinuDiagnostics.RunsActiveCounter.Add(1);
        try
        {
            await executionPipeline.ExecuteAsync(workflowRunId, cancellationToken, 0)
                .ConfigureAwait(false);
            var run = await store.GetRunAsync(workflowRunId, CancellationToken.None)
                .ConfigureAwait(false);
            activity?.SetTag(
                ZhinuDiagnostics.Attributes.WorkflowStatus,
                run?.Status.ToString());
            activity?.SetStatus(ActivityStatusCode.Ok);
        }
        catch (Exception exception)
        {
            ZhinuDiagnostics.RecordException(activity, exception);
            throw;
        }
        finally
        {
            ZhinuDiagnostics.RunsActiveCounter.Add(-1);
            ZhinuDiagnostics.RunDurationHistogram.Record(
                timeProvider.GetElapsedTime(started).TotalSeconds);
        }
    }

    /// <summary>Recovers expired leases and executes every currently runnable run.</summary>
    public async Task<int> RunAvailableAsync(
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        return await scanner.RunAvailableAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Admits runnable runs into locally owned execution without awaiting
    /// their completion, filling free hosted capacity. Returns the newly
    /// admitted count; zero means nothing runnable or no free capacity, in
    /// which case the caller should poll again later. Intended for hosted
    /// dispatch loops; direct callers that need completion should use
    /// <see cref="RunAvailableAsync"/>.
    /// </summary>
    public Task<int> AdmitAvailableAsync(
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        return scanner.AdmitAvailableAsync(cancellationToken);
    }

    /// <summary>
    /// Waits for locally owned admitted executions to finish, for example at
    /// hosted shutdown. Cancellation ends the wait, not the executions; their
    /// failures remain observable through the usual run state and logging.
    /// </summary>
    public Task DrainAdmittedAsync(
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        return scanner.DrainAdmittedAsync(cancellationToken);
    }

    /// <summary>Persists cancellation and signals an active local execution.</summary>
    public async Task CancelAsync(
        Guid workflowRunId,
        CancellationToken cancellationToken = default) =>
        await CancelAsync(workflowRunId, actor: null, reason: null, cancellationToken)
            .ConfigureAwait(false);

    /// <summary>Persists cancellation with audit fields and signals an active local execution.</summary>
    public async Task CancelAsync(
        Guid workflowRunId,
        string? actor,
        string? reason,
        CancellationToken cancellationToken = default)
    {
        await leaseRecovery.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var previous = await store.GetRunAsync(workflowRunId, cancellationToken)
            .ConfigureAwait(false);
        await CancelRunDurablyAsync(
            workflowRunId,
            actor,
            reason,
            cancellationToken).ConfigureAwait(false);
        if (previous?.Status != WorkflowStatus.Cancelled)
        {
            var current = await store.GetRunAsync(workflowRunId, cancellationToken)
                .ConfigureAwait(false);
            if (current?.Status == WorkflowStatus.Cancelled)
                ZhinuDiagnostics.RunsCancelledCounter.Add(1);
        }
        if (actor is not null || reason is not null)
        {
            logger.LogInformation(
                ZhinuLogEvents.RunCancelled,
                "Cancelled workflow {WorkflowRunId} by {Actor}: {Reason}",
                workflowRunId,
                actor ?? "unknown",
                reason ?? "no reason");
        }
        try
        {
            var subtree = await store.GetRunSubtreeAsync(
                workflowRunId, options.MaxNestingDepth, cancellationToken)
                .ConfigureAwait(false);
            foreach (var child in subtree)
            {
                if (child.Id == workflowRunId) continue;
                if (child.Status is WorkflowStatus.Completed or WorkflowStatus.Failed
                    or WorkflowStatus.Cancelled or WorkflowStatus.Compensated)
                    continue;
                await CancelRunDurablyAsync(
                    child.Id,
                    actor,
                    reason,
                    cancellationToken)
                    .ConfigureAwait(false);
                NotifyEventAppended(child.Id);
                if (runningCancellations.TryGetValue(child.Id, out var childCancellation))
                    await childCancellation.CancelAsync().ConfigureAwait(false);
            }
        }
        catch { /* best-effort child cancellation */ }
        NotifyEventAppended(workflowRunId);
        if (runningCancellations.TryGetValue(
                workflowRunId,
                out var runningCancellation))
        {
            await runningCancellation.CancelAsync().ConfigureAwait(false);
        }
    }

    private ValueTask CancelRunDurablyAsync(
        Guid workflowRunId,
        string? actor,
        string? reason,
        CancellationToken cancellationToken)
    {
        return store is IAuditedWorkflowCancellationRepository audited
            ? audited.CancelRunAsync(
                workflowRunId,
                actor,
                reason,
                timeProvider.GetUtcNow(),
                cancellationToken)
            : store.CancelRunAsync(
                workflowRunId,
                timeProvider.GetUtcNow(),
                cancellationToken);
    }

    public async Task<WorkflowRun?> GetRunAsync(
        Guid workflowRunId,
        CancellationToken cancellationToken = default)
    {
        await leaseRecovery.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        return await store.GetRunAsync(workflowRunId, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Queries persisted runs with optional filters and cursor pagination.</summary>
    public async Task<IReadOnlyList<WorkflowRun>> GetRunsAsync(
        RunQuery query,
        CancellationToken cancellationToken = default)
    {
        await leaseRecovery.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        return await store.GetRunsAsync(query, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Streams runs matching <paramref name="query"/> using cursor pagination.</summary>
    public async IAsyncEnumerable<WorkflowRun> EnumerateRunsAsync(
        RunQuery query,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var cursor = query;
        while (true)
        {
            var page = await GetRunsAsync(cursor, cancellationToken).ConfigureAwait(false);
            foreach (var run in page) yield return run;
            if (page.Count < cursor.Limit) yield break;
            cursor = cursor with { AfterId = page[^1].Id };
        }
    }

    /// <summary>Streams events for a run in sequence order.</summary>
    public async IAsyncEnumerable<WorkflowEvent> EnumerateEventsAsync(
        Guid workflowRunId,
        long afterSequence = 0,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var cursor = afterSequence;
        while (true)
        {
            var page = await GetEventsAsync(workflowRunId, cursor, 100, cancellationToken)
                .ConfigureAwait(false);
            foreach (var @event in page) yield return @event;
            if (page.Count == 0) yield break;
            cursor = page[^1].Sequence;
        }
    }

    /// <summary>
    /// Cancels all non-terminal runs matching <paramref name="query"/>. Each run
    /// is cancelled independently; the operation may partially succeed. Terminal
    /// runs are skipped (not counted as failures).
    /// </summary>
    public async Task<BulkOperationResult> CancelManyAsync(
        RunQuery query,
        string? actor = null,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        var succeeded = 0;
        var failed = new List<BulkOperationFailure>();
        await foreach (var run in EnumerateRunsAsync(query, cancellationToken).ConfigureAwait(false))
        {
            if (run.Status is WorkflowStatus.Completed or WorkflowStatus.Failed
                or WorkflowStatus.Cancelled or WorkflowStatus.Compensated)
                continue;
            try
            {
                await CancelAsync(run.Id, actor, reason, cancellationToken).ConfigureAwait(false);
                succeeded++;
            }
            catch (Exception exception)
            {
                failed.Add(new BulkOperationFailure
                {
                    ItemId = run.Id,
                    Error = exception.Message
                });
            }
        }
        return new BulkOperationResult { Succeeded = succeeded, Failed = failed };
    }

    /// <summary>Replaces a run's metadata without affecting its identity or contracts.</summary>
    public async Task<WorkflowRun?> UpdateRunMetadataAsync(
        Guid workflowRunId,
        object? metadata,
        CancellationToken cancellationToken = default)
    {
        await leaseRecovery.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var metadataJson = metadata is null
            ? null
            : JsonSerializer.Serialize(metadata, serializerOptions);
        return await store.UpdateRunMetadataAsync(
            workflowRunId,
            metadataJson,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes runs older than <paramref name="olderThan"/> (optionally limited
    /// to specific statuses) and returns the number deleted. Steps and events of
    /// purged runs are removed via cascade. Prefer purging terminal runs;
    /// deleting an active run abandons its execution record.
    /// </summary>
    public async Task<int> PurgeRunsAsync(
        DateTimeOffset olderThan,
        IReadOnlyList<WorkflowStatus>? statuses = null,
        CancellationToken cancellationToken = default)
    {
        await leaseRecovery.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        return await store.PurgeRunsAsync(
            olderThan,
            statuses,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Resolves which steps a restart of <paramref name="stepKey"/> would
    /// invalidate under <paramref name="mode"/> without changing any state, so
    /// callers can inspect and confirm the effect before applying it. Returns
    /// the requested step followed by its invalidated dependents.
    /// </summary>
    public async Task<RestartPlan> PlanRestartAsync(
        Guid workflowRunId,
        string stepKey,
        StepRestartMode mode = StepRestartMode.Dependents,
        CancellationToken cancellationToken = default)
    {
        await leaseRecovery.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        return await store.PlanRestartAsync(
            workflowRunId,
            stepKey,
            mode,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Previews the dependency-aware effect of restarting a semantic loop
    /// boundary without exposing its provider storage key.
    /// </summary>
    public Task<RestartPlan> PlanLoopRestartAsync(
        Guid workflowRunId,
        WorkflowLoopStepReference target,
        StepRestartMode mode = StepRestartMode.Dependents,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        return PlanRestartAsync(
            workflowRunId,
            target.StepKey,
            mode,
            cancellationToken);
    }

    /// <summary>
    /// Returns the durable compensations registered for a run, one per step
    /// revision, in creation order. Each row records the committed forward
    /// result it would undo and its own lifecycle status; compensations are
    /// persisted separately from step revisions so rollback history stays
    /// understandable.
    /// </summary>
    public async Task<IReadOnlyList<WorkflowStepCompensation>> GetCompensationsAsync(
        Guid workflowRunId,
        CancellationToken cancellationToken = default)
    {
        await leaseRecovery.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        return await store.GetCompensationsAsync(
            workflowRunId,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Returns the durable dependency edges recorded for a run, where each edge
    /// states that <see cref="StepDependency.StepKey"/> depends on
    /// <see cref="StepDependency.DependsOnStepKey"/>. The dependency graph is
    /// the basis for dependency-aware restarts.
    /// </summary>
    public async Task<IReadOnlyList<StepDependency>> GetDependencyGraphAsync(
        Guid workflowRunId,
        CancellationToken cancellationToken = default)
    {
        await leaseRecovery.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        return await store.GetStepDependenciesAsync(
            workflowRunId,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Transactionally restarts <paramref name="stepKey"/> under
    /// <paramref name="options"/>. Mode decides which steps are invalidated:
    /// <see cref="StepRestartMode.Dependents"/> (default) invalidates the step
    /// and its transitive durable dependents while reusing unrelated branches;
    /// <see cref="StepRestartMode.StepOnly"/> invalidates just the step.
    /// Previous step revisions are preserved, the run
    /// is reset to <see cref="WorkflowStatus.Pending"/>, and the run's fencing
    /// generation is bumped so stale workers can no longer commit. If this
    /// process is currently executing the run, its execution is cancelled
    /// first (best-effort). Returns the plan that was applied.
    /// </summary>
    public async Task<RestartPlan> RestartStepAsync(
        Guid workflowRunId,
        string stepKey,
        RestartStepOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.OperationId is not null)
        {
            var receipt = await RestartStepWithReceiptAsync(
                workflowRunId,
                stepKey,
                options,
                cancellationToken).ConfigureAwait(false);
            return receipt.Plan;
        }

        await leaseRecovery.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await ValidateGroupOperationAsync(workflowRunId, cancellationToken).ConfigureAwait(false);
        if (runningCancellations.TryGetValue(
                workflowRunId,
                out var runningCancellation))
        {
            await runningCancellation.CancelAsync().ConfigureAwait(false);
        }
        var plan = await store.RestartStepAsync(
            workflowRunId,
            stepKey,
            options.Mode,
            options.Actor,
            options.Reason,
            timeProvider.GetUtcNow(),
            cancellationToken).ConfigureAwait(false);
        logger.LogInformation(
            ZhinuLogEvents.StepRestarted,
            "Restarted step '{StepKey}' of workflow {WorkflowRunId} ({Mode}); " +
            "invalidated {InvalidatedCount} step(s).",
            stepKey,
            workflowRunId,
            options.Mode,
            plan.StepsToInvalidate.Count);
        return plan;
    }

    /// <summary>
    /// Transactionally restarts a step and returns an authoritative durable
    /// receipt. <see cref="RestartStepOptions.OperationId"/> is required.
    /// Repeating identical intent returns the original receipt with
    /// <see cref="RestartReceipt.WasApplied"/> set to false. Reusing the same
    /// operation ID for different intent throws
    /// <see cref="WorkflowOperationConflictException"/>.
    /// </summary>
    public async Task<RestartReceipt> RestartStepWithReceiptAsync(
        Guid workflowRunId,
        string stepKey,
        RestartStepOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.OperationId is null || options.OperationId == Guid.Empty)
        {
            throw new ArgumentException(
                "A non-empty operation ID is required for a restart receipt.",
                nameof(options));
        }
        if (store is not IIdempotentWorkflowRestartRepository repository)
        {
            throw new NotSupportedException(
                $"The configured workflow store '{store.GetType().FullName}' does not support " +
                "idempotent administrative restarts.");
        }

        await leaseRecovery.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await ValidateGroupOperationAsync(workflowRunId, cancellationToken).ConfigureAwait(false);
        var receipt = await repository.RestartStepIdempotentlyAsync(
            workflowRunId,
            stepKey,
            options.Mode,
            options.OperationId.Value,
            options.Actor,
            options.Reason,
            timeProvider.GetUtcNow(),
            cancellationToken).ConfigureAwait(false);
        if (receipt.WasApplied && runningCancellations.TryGetValue(
                workflowRunId,
                out var runningCancellation))
        {
            await runningCancellation.CancelAsync().ConfigureAwait(false);
        }
        logger.LogInformation(
            ZhinuLogEvents.StepRestarted,
            "Restart operation {OperationId} for step '{StepKey}' of workflow " +
            "{WorkflowRunId} ({Mode}) returned {Disposition}; invalidated " +
            "{InvalidatedCount} step(s).",
            receipt.OperationId,
            stepKey,
            workflowRunId,
            options.Mode,
            receipt.WasApplied ? "applied" : "existing receipt",
            receipt.Plan.StepsToInvalidate.Count);
        return receipt;
    }

    /// <summary>
    /// Restarts a semantic loop boundary without requiring callers to construct
    /// an encoded step key. An operation ID in <paramref name="options"/>
    /// retains the ordinary retry-safe restart semantics.
    /// </summary>
    public Task<RestartPlan> RestartLoopStepAsync(
        Guid workflowRunId,
        WorkflowLoopStepReference target,
        RestartStepOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        return RestartStepAsync(
            workflowRunId,
            target.StepKey,
            options ?? new RestartStepOptions(),
            cancellationToken);
    }

    /// <summary>
    /// Restarts a semantic loop boundary and returns its authoritative durable
    /// receipt. <see cref="RestartStepOptions.OperationId"/> is required.
    /// </summary>
    public Task<RestartReceipt> RestartLoopStepWithReceiptAsync(
        Guid workflowRunId,
        WorkflowLoopStepReference target,
        RestartStepOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        return RestartStepWithReceiptAsync(
            workflowRunId,
            target.StepKey,
            options,
            cancellationToken);
    }

    /// <summary>Restarts <paramref name="stepKey"/> with dependency-aware defaults.</summary>
    public Task<RestartPlan> RestartStepAsync(
        Guid workflowRunId,
        string stepKey,
        CancellationToken cancellationToken = default) =>
        RestartStepAsync(
            workflowRunId,
            stepKey,
            new RestartStepOptions(),
            cancellationToken);

    /// <summary>
    /// Previews a new run seeded from completed source steps. The source run is
    /// not changed and no new run is created.
    /// </summary>
    public async Task<ForkPlan> PlanForkAsync(
        Guid sourceWorkflowRunId,
        string targetStepKey,
        StepRestartMode mode = StepRestartMode.Dependents,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(targetStepKey);
        await leaseRecovery.EnsureInitializedAsync(cancellationToken)
            .ConfigureAwait(false);
        return await store.PlanForkAsync(
            sourceWorkflowRunId,
            targetStepKey,
            mode,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Atomically creates a pending run with the same workflow contract and
    /// input as <paramref name="sourceWorkflowRunId"/>. Completed source steps
    /// outside the selected restart boundary are copied as reusable results;
    /// the selected step, its invalidated dependents, and incomplete steps run
    /// normally under the new identity. The source run is never modified.
    /// When <see cref="ForkRunOptions.TargetWorkflowName"/> or
    /// <see cref="ForkRunOptions.TargetWorkflowVersion"/> is set, the new run
    /// binds to that definition instead, migrating completed work across
    /// versions; reuse stays keyed by step identity (key, implementation,
    /// input) and the input/output contract must be equal. A completed step
    /// inherited from the source whose input differs in the destination
    /// definition is superseded by a fresh revision and re-runs under the new
    /// contract instead of failing the run.
    /// </summary>
    public async Task<Guid> ForkAsync(
        Guid sourceWorkflowRunId,
        string targetStepKey,
        ForkRunOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(targetStepKey);
        options ??= new ForkRunOptions();
        if (options.TargetWorkflowName is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(
                options.TargetWorkflowName, nameof(options));
        if (options.TargetWorkflowVersion is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(
                options.TargetWorkflowVersion, nameof(options));
        await leaseRecovery.EnsureInitializedAsync(cancellationToken)
            .ConfigureAwait(false);
        var source = await store.GetRunAsync(sourceWorkflowRunId, cancellationToken)
            .ConfigureAwait(false) ??
            throw new WorkflowNotFoundException(
                $"Workflow '{sourceWorkflowRunId:D}' does not exist.");
        WorkflowAuthorizationGate.ValidateBinding(source, this.options);
        var registration = registry.Get(source.WorkflowName, source.WorkflowVersion);
        if (source.InputType != SerializationIdentity.TypeId(registration.InputType) ||
            source.OutputType != SerializationIdentity.TypeId(registration.OutputType))
        {
            throw new WorkflowStateException(
                "The source run's serialized contract does not match the registered workflow.");
        }
        var targetName = options.TargetWorkflowName ?? source.WorkflowName;
        var targetVersion = options.TargetWorkflowVersion ?? source.WorkflowVersion;
        var targetRegistration = ReferenceEquals(targetName, source.WorkflowName) &&
            ReferenceEquals(targetVersion, source.WorkflowVersion)
            ? registration
            : registry.Get(targetName, targetVersion);
        var sourceManifest = ActivityGroupRuntime.Capture(registration, store);
        await ActivityGroupRuntime.ValidateRunAsync(store, source, sourceManifest, cancellationToken).ConfigureAwait(false);
        var targetManifest = ActivityGroupRuntime.Capture(targetRegistration, store);
        var groupedFork = source.GroupManifestDigest is not null || targetManifest is not null;
        if (groupedFork && store is not IWorkflowGroupForkRepository)
            throw new WorkflowConfigurationException("Grouped workflow forks require a durable IWorkflowGroupForkRepository.");
        if (source.GroupFanOutUsed)
            throw new WorkflowConfigurationException("Forking a run with grouped fan-out evidence is not qualified by this fork profile.");
        if (source.InputType != SerializationIdentity.TypeId(targetRegistration.InputType) ||
            source.OutputType != SerializationIdentity.TypeId(targetRegistration.OutputType))
        {
            throw new WorkflowStateException(
                $"The target workflow '{targetName}' version '{targetVersion}' does not preserve " +
                "the source run's input/output contract; versioned mutation requires an equal contract.");
        }
        var id = options.WorkflowRunId ?? Guid.NewGuid();
        var now = timeProvider.GetUtcNow();
        var newRun = new WorkflowRun
        {
            Id = id,
            WorkflowName = targetName,
            WorkflowVersion = targetVersion,
            Status = WorkflowStatus.Pending,
            InputJson = source.InputJson,
            InputType = source.InputType,
            OutputType = source.OutputType,
            CreatedAt = now,
            UpdatedAt = now,
            Deadline = options.Deadline,
            MetadataJson = source.MetadataJson,
            DefinitionFingerprint = targetRegistration.DefinitionFingerprint,
            GroupManifestDigest = targetManifest?.ManifestDigest,
            SourceRunId = sourceWorkflowRunId,
            AuthorizationProviderId = this.options.ExecutionAuthorization?.ProviderId,
            AuthorizationBindingId = this.options.ExecutionAuthorization is { } authority
                ? WorkflowAuthorizationCodec.Binding(authority) : null,
            // Forks continue the same authority principal: the binding is
            // inherited, never cleared or reassigned here. There is no
            // authority-transfer operation in this version.
            AuthoritySubjectBinding = source.AuthoritySubjectBinding,
            TraceId = (Activity.Current?.TraceId ?? ActivityTraceId.CreateRandom())
                .ToHexString()
        };
        var plan = groupedFork
            ? await ((IWorkflowGroupForkRepository)store).ForkGroupedRunAsync(
                sourceWorkflowRunId, newRun, targetManifest, targetStepKey, options.Mode,
                options.Actor, options.Reason, cancellationToken).ConfigureAwait(false)
            : await store.ForkRunAsync(
                sourceWorkflowRunId, newRun, targetStepKey, options.Mode,
                options.Actor, options.Reason, cancellationToken).ConfigureAwait(false);
        await BindFirstGenerationAsync(
            id,
            targetRegistration.DefinitionFingerprint,
            targetName,
            targetVersion,
            cancellationToken).ConfigureAwait(false);
        logger.LogInformation(
            "Forked workflow {SourceWorkflowRunId} into {WorkflowRunId} from " +
            "step '{StepKey}'; reused {ReusedCount} step(s).",
            sourceWorkflowRunId,
            id,
            targetStepKey,
            plan.StepsToReuse.Count);
        ZhinuDiagnostics.RunsStartedCounter.Add(
            1,
            new KeyValuePair<string, object?>(
                ZhinuDiagnostics.Attributes.WorkflowName,
                source.WorkflowName),
            new KeyValuePair<string, object?>(
                ZhinuDiagnostics.Attributes.WorkflowVersion,
                source.WorkflowVersion));
        return id;
    }

    /// <summary>Creates a typed handle for a forked pending run.</summary>
    public async Task<WorkflowHandle<TOutput>> ForkHandleAsync<TOutput>(
        Guid sourceWorkflowRunId,
        string targetStepKey,
        ForkRunOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await leaseRecovery.EnsureInitializedAsync(cancellationToken)
            .ConfigureAwait(false);
        var source = await store.GetRunAsync(sourceWorkflowRunId, cancellationToken)
            .ConfigureAwait(false) ??
            throw new WorkflowNotFoundException(
                $"Workflow '{sourceWorkflowRunId:D}' does not exist.");
        var registration = registry.Get(source.WorkflowName, source.WorkflowVersion);
        if (registration.OutputType != typeof(TOutput))
        {
            throw new ArgumentException(
                $"Workflow '{source.WorkflowName}' version '{source.WorkflowVersion}' " +
                $"returns '{registration.OutputType}', not '{typeof(TOutput)}'.",
                nameof(TOutput));
        }
        var id = await ForkAsync(
            sourceWorkflowRunId,
            targetStepKey,
            options,
            cancellationToken).ConfigureAwait(false);
        return new WorkflowHandle<TOutput>(this, id);
    }

    /// <summary>
    /// Resolves which steps a full rollback of <paramref name="workflowRunId"/>
    /// would compensate without changing any state: every step with a committed
    /// forward result and a claimable compensation, in reverse dependency order.
    /// </summary>
    public async Task<RollbackPlan> PlanRollbackAsync(
        Guid workflowRunId,
        CancellationToken cancellationToken = default)
    {
        await leaseRecovery.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        return await store.PlanRollbackAsync(
            workflowRunId,
            null,
            RollbackBoundary.AfterStep,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Resolves which steps rolling back <paramref name="workflowRunId"/> to
    /// <paramref name="targetStepKey"/> would compensate, without changing any
    /// state. <see cref="RollbackBoundary.BeforeStep"/> includes the target
    /// itself; <see cref="RollbackBoundary.AfterStep"/> preserves it. Each plan
    /// entry states what would happen to the step and why (boundary, dependent,
    /// ancestor, or independent branch).
    /// </summary>
    public async Task<RollbackPlan> PlanRollbackAsync(
        Guid workflowRunId,
        string targetStepKey,
        RollbackOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetStepKey);
        ArgumentNullException.ThrowIfNull(options);
        await leaseRecovery.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        return await store.PlanRollbackAsync(
            workflowRunId,
            targetStepKey,
            options.Boundary,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Plans a rollback to a step with <c>AfterStep</c> boundary defaults.</summary>
    public Task<RollbackPlan> PlanRollbackAsync(
        Guid workflowRunId,
        string targetStepKey,
        CancellationToken cancellationToken = default) =>
        PlanRollbackAsync(
            workflowRunId,
            targetStepKey,
            new RollbackOptions(RollbackBoundary.AfterStep),
            cancellationToken);

    /// <summary>
    /// Rolls back a completed or failed run by compensating every successfully
    /// completed compensatable forward operation in reverse dependency order.
    /// On success the run reaches <see cref="WorkflowStatus.Compensated"/>;
    /// a compensation that exhausts its retries fails the run, which stays
    /// claimable by a later rollback attempt. Already-completed compensations
    /// are reused, so rollback is safe to repeat (at-least-once).
    /// </summary>
    public async Task RollbackAsync(
        Guid workflowRunId,
        string? actor = null,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        await leaseRecovery.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await ValidateGroupOperationAsync(workflowRunId, cancellationToken).ConfigureAwait(false);
        await rollbackCoordinator.RollbackAsync(
            workflowRunId,
            null,
            RollbackBoundary.AfterStep,
            actor,
            reason,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Rolls back to <paramref name="stepKey"/>.
    /// <see cref="RollbackBoundary.AfterStep"/> leaves the target's committed
    /// operation intact and compensates only its transitive dependents;
    /// <see cref="RollbackBoundary.BeforeStep"/> compensates the target too.
    /// </summary>
    public async Task RollbackToStepAsync(
        Guid workflowRunId,
        string stepKey,
        RollbackBoundary boundary,
        string? actor = null,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stepKey);
        await leaseRecovery.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await ValidateGroupOperationAsync(workflowRunId, cancellationToken).ConfigureAwait(false);
        await rollbackCoordinator.RollbackAsync(
            workflowRunId,
            stepKey,
            boundary,
            actor,
            reason,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Rolls a run all the way back (compensating every step that has a
    /// claimable compensation), then rewinds it to a re-executable state and
    /// lets it run forward again. The rollback-and-restart work is durable:
    /// should the process die mid-operation, a later
    /// <see cref="ExecuteAsync"/> call resumes it.
    /// </summary>
    public async Task RollbackAndRestartAsync(
        Guid workflowRunId,
        string? actor = null,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        await leaseRecovery.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await ValidateGroupOperationAsync(workflowRunId, cancellationToken).ConfigureAwait(false);
        await rollbackAndRestart.RollbackAndRestartAsync(
            workflowRunId,
            actor,
            reason,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Buffers a typed external signal for <paramref name="workflowRunId"/>.
    /// </summary>
    public Task SendSignalAsync<TPayload>(
        Guid workflowRunId,
        SignalDefinition<TPayload> signal,
        TPayload? data = default,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(signal);
        return SendSignalAsync(workflowRunId, signal.Name, data, cancellationToken);
    }

    /// <summary>
    /// Buffers an external signal for <paramref name="workflowRunId"/> under
    /// <paramref name="signalName"/>. Signals are consumed by a
    /// <c>WaitForSignalAsync</c> wait in the workflow; signals sent before any
    /// wait are held until a matching wait appears. A signal is delivered to
    /// exactly one waiting step.
    /// </summary>
    public async Task SendSignalAsync(
        Guid workflowRunId,
        string signalName,
        object? data = null,
        CancellationToken cancellationToken = default)
    {
        await leaseRecovery.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        ArgumentException.ThrowIfNullOrWhiteSpace(signalName);
        var dataJson = data is null
            ? null
            : JsonSerializer.Serialize(data, serializerOptions);
        await store.SendSignalAsync(
            workflowRunId,
            signalName,
            dataJson,
            cancellationToken).ConfigureAwait(false);
        ZhinuDiagnostics.SignalsBufferedCounter.Add(1);
        logger.LogInformation(
            ZhinuLogEvents.SignalBuffered,
            "Buffered signal '{SignalName}' for workflow {WorkflowRunId}.",
            signalName,
            workflowRunId);
    }

    /// <summary>
    /// Transactionally buffers a signal and returns its authoritative durable
    /// receipt. Repeating identical intent returns the original receipt with
    /// <see cref="SignalSendReceipt.WasBuffered"/> set to false. Reusing the
    /// signal ID for different intent throws
    /// <see cref="WorkflowOperationConflictException"/>.
    /// </summary>
    public async Task<SignalSendReceipt> SendSignalWithReceiptAsync(
        Guid workflowRunId,
        string signalName,
        SignalSendOptions options,
        object? data = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(signalName);
        ArgumentNullException.ThrowIfNull(options);
        if (options.SignalId == Guid.Empty)
            throw new ArgumentException("A non-empty signal ID is required.", nameof(options));
        if (store is not IIdempotentWorkflowSignalRepository repository)
        {
            throw new NotSupportedException(
                $"The configured workflow store '{store.GetType().FullName}' does not support " +
                "idempotent signal sends.");
        }
        await leaseRecovery.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var dataJson = data is null
            ? null
            : JsonSerializer.Serialize(data, serializerOptions);
        var receipt = await repository.SendSignalIdempotentlyAsync(
            workflowRunId,
            signalName,
            dataJson,
            options.SignalId,
            timeProvider.GetUtcNow(),
            cancellationToken).ConfigureAwait(false);
        if (receipt.WasBuffered)
            ZhinuDiagnostics.SignalsBufferedCounter.Add(1);
        logger.LogInformation(
            ZhinuLogEvents.SignalBuffered,
            "Signal {SignalId} ('{SignalName}') for workflow {WorkflowRunId} returned {Disposition}.",
            receipt.SignalId,
            signalName,
            workflowRunId,
            receipt.WasBuffered ? "buffered" : "existing receipt");
        return receipt;
    }

    /// <summary>Transactionally buffers a typed signal with a durable receipt.</summary>
    public Task<SignalSendReceipt> SendSignalWithReceiptAsync<TPayload>(
        Guid workflowRunId,
        SignalDefinition<TPayload> signal,
        SignalSendOptions options,
        TPayload? data = default,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(signal);
        return SendSignalWithReceiptAsync(
            workflowRunId, signal.Name, options, data, cancellationToken);
    }

    /// <summary>
    /// Lists a run's signal inbox with stable cursor pagination. Includes both
    /// buffered and consumed records so unbounded buffering is visible.
    /// </summary>
    public async Task<IReadOnlyList<WorkflowSignalRecord>> GetSignalsAsync(
        Guid workflowRunId,
        SignalQuery? query = null,
        CancellationToken cancellationToken = default)
    {
        var signalQuery = query ?? new SignalQuery();
        await leaseRecovery.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        return await store.ListSignalsAsync(
            workflowRunId,
            signalQuery,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Bounds a run's signal inbox by removing matching rows and returning the
    /// count removed. Consumed signals remain in the durable
    /// <c>signal-delivered</c> event history; this only affects the inbox.
    /// </summary>
    public async Task<int> PurgeSignalsAsync(
        Guid workflowRunId,
        SignalPurgeOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var purgeOptions = options ?? new SignalPurgeOptions();
        await leaseRecovery.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        return await store.PurgeSignalsAsync(
            workflowRunId,
            purgeOptions,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<WorkflowStepRun>> GetStepsAsync(
        Guid workflowRunId,
        CancellationToken cancellationToken = default)
    {
        await leaseRecovery.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        return await store.GetStepsAsync(workflowRunId, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Groups the current durable steps of one root or nested loop by semantic
    /// iteration boundaries. Returns null only when the workflow run does not
    /// exist; a loop not reached yet returns an empty snapshot.
    /// </summary>
    public async Task<WorkflowLoopProgress?> GetLoopProgressAsync(
        Guid workflowRunId,
        WorkflowLoopReference loop,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(loop);
        await leaseRecovery.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        if (await store.GetRunAsync(workflowRunId, cancellationToken)
                .ConfigureAwait(false) is null)
        {
            return null;
        }

        var steps = await store.GetStepsAsync(workflowRunId, cancellationToken)
            .ConfigureAwait(false);
        var scope = loop.ToDurableScope();
        var prefix = $"{scope.StepKeyPrefix}/";
        var groups = new SortedDictionary<int, LoopProgressBuilder>();

        foreach (var step in steps)
        {
            if (!step.StepKey.StartsWith(prefix, StringComparison.Ordinal))
                continue;

            var remainder = step.StepKey[prefix.Length..];
            var segments = remainder.Split('/');
            if (segments.Length < 2 ||
                !int.TryParse(segments[0], out var iterationNumber) ||
                iterationNumber < 1)
            {
                continue;
            }

            if (!groups.TryGetValue(iterationNumber, out var group))
            {
                group = new LoopProgressBuilder();
                groups.Add(iterationNumber, group);
            }

            if (segments.Length == 2 && segments[1] == "condition")
                group.Condition = step;
            else if (segments.Length == 2 && segments[1] == "commit")
                group.Commit = step;
            else if (segments.Length == 3 && segments[1] == "body")
                group.Body.Add(step);
        }

        var iterations = groups.Select(pair =>
            new WorkflowLoopIterationProgress
            {
                Iteration = loop.Iteration(pair.Key),
                ConditionStep = pair.Value.Condition,
                BodySteps = pair.Value.Body
                    .OrderBy(step => step.StepKey, StringComparer.Ordinal)
                    .ToArray(),
                CommitStep = pair.Value.Commit,
                Outcome = TryReadLoopOutcome(pair.Value.Commit)
            }).ToArray();

        return new WorkflowLoopProgress
        {
            WorkflowRunId = workflowRunId,
            Loop = loop,
            Iterations = iterations,
            LimitsStep = steps.SingleOrDefault(step =>
                step.StepKey == DurableLoopStepKeys.Limits(scope)),
            LimitStep = steps.SingleOrDefault(step =>
                step.StepKey == DurableLoopStepKeys.Limit(scope)),
            FinalStep = steps.SingleOrDefault(step =>
                step.StepKey == scope.FinalStepKey)
        };
    }

    /// <summary>
    /// Returns every durable artifact reference published by a run, including
    /// artifacts produced before a later step or workflow failure.
    /// </summary>
    public async Task<IReadOnlyList<WorkflowArtifactReference>> GetArtifactsAsync(
        Guid workflowRunId,
        CancellationToken cancellationToken = default)
    {
        await leaseRecovery.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        return await store.GetArtifactsAsync(workflowRunId, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Filters and pages artifact references belonging to a run.</summary>
    public async Task<IReadOnlyList<WorkflowArtifactReference>> QueryArtifactsAsync(
        Guid workflowRunId,
        ArtifactQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        query.Validate();
        await leaseRecovery.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        return await store.QueryArtifactsAsync(workflowRunId, query, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Streams artifact references for a run using cursor pagination (AfterId) for stable ordering.</summary>
    public async IAsyncEnumerable<WorkflowArtifactReference> EnumerateArtifactsAsync(
        Guid workflowRunId,
        ArtifactQuery? query = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var baseQuery = query ?? new ArtifactQuery();
        Guid? afterId = baseQuery.AfterId;
        while (true)
        {
            var pageQuery = new ArtifactQuery
            {
                Name = baseQuery.Name,
                ArtifactType = baseQuery.ArtifactType,
                ProducerStepKey = baseQuery.ProducerStepKey,
                AfterId = afterId,
                Limit = baseQuery.Limit
            };
            var page = await QueryArtifactsAsync(workflowRunId, pageQuery, cancellationToken)
                .ConfigureAwait(false);
            foreach (var artifact in page) yield return artifact;
            if (page.Count < baseQuery.Limit) yield break;
            afterId = page[^1].Id;
        }
    }

    /// <summary>Returns the newest revision of a named artifact in a run.</summary>
    public async Task<WorkflowArtifactReference?> GetLatestArtifactAsync(
        Guid workflowRunId,
        string name,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        await leaseRecovery.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        return await store.GetLatestArtifactAsync(workflowRunId, name, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Gets an immutable artifact reference by its globally unique id.</summary>
    public async Task<WorkflowArtifactReference?> GetArtifactAsync(
        Guid artifactId,
        CancellationToken cancellationToken = default)
    {
        await leaseRecovery.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        return await store.GetArtifactAsync(artifactId, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<WorkflowEvent>> GetEventsAsync(
        Guid workflowRunId,
        long afterSequence = 0,
        int limit = 100,
        CancellationToken cancellationToken = default)
    {
        await leaseRecovery.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        if (afterSequence < 0)
            throw new ArgumentOutOfRangeException(nameof(afterSequence));
        if (limit is < 1 or > 1000)
            throw new ArgumentOutOfRangeException(nameof(limit));
        return await store.GetEventsAsync(
            workflowRunId,
            afterSequence,
            limit,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<WorkflowEventPage> GetEventPageAsync(
        Guid workflowRunId,
        long afterSequence = 0,
        int limit = 100,
        CancellationToken cancellationToken = default)
    {
        await leaseRecovery.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        if (afterSequence < 0)
            throw new ArgumentOutOfRangeException(nameof(afterSequence));
        if (limit is < 1 or > 1000)
            throw new ArgumentOutOfRangeException(nameof(limit));
        if (store is not IWorkflowEventPageRepository pages)
            throw new NotSupportedException(
                "The configured workflow store does not support event-page reads.");
        return await pages.ReadEventPageAsync(
            workflowRunId,
            afterSequence,
            limit,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Returns a point-in-time progress snapshot of a run and its child-run
    /// subtree: the run itself, its durable steps, its recent events, and
    /// (recursively) the same shape for each child run. Returns null when the
    /// run does not exist.
    /// </summary>
    public async Task<WorkflowRunProgress?> GetRunProgressAsync(
        Guid workflowRunId,
        RunProgressOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        await leaseRecovery.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var progressOptions = options ?? new RunProgressOptions();
        progressOptions.Validate();
        var runs = await store.GetRunSubtreeAsync(
            workflowRunId,
            progressOptions.MaxDepth,
            cancellationToken).ConfigureAwait(false);
        if (runs.Count == 0)
            return null;
        var byId = runs.ToDictionary(run => run.Id);
        var childrenByParent = new Dictionary<Guid, List<WorkflowRunProgress>>();
        for (var index = runs.Count - 1; index >= 0; index--)
        {
            var run = runs[index];
            var node = await CreateProgressSnapshotAsync(
                run,
                progressOptions,
                cancellationToken).ConfigureAwait(false);
            var children = childrenByParent.GetValueOrDefault(run.Id);
            if (children is not null)
                node = node with { Children = children.ToArray() };
            if (run.Id == workflowRunId)
                return node;
            if (run.ParentRunId is { } parentId && byId.ContainsKey(parentId))
            {
                if (!childrenByParent.TryGetValue(parentId, out var parentChildren))
                {
                    parentChildren = childrenByParent[parentId] = [];
                }
                parentChildren.Insert(0, node);
            }
        }
        return null;
    }

    /// <summary>
    /// Returns an authoritative run projection snapshot whose rows and durable
    /// watermark come from one consistent read boundary.
    /// </summary>
    public async Task<WorkflowRunSnapshot?> GetRunSnapshotAsync(
        Guid workflowRunId,
        RunSnapshotOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        await leaseRecovery.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var snapshotOptions = options ?? new RunSnapshotOptions();
        snapshotOptions.Validate();
        if (store is not IWorkflowSnapshotRepository snapshots)
            throw new NotSupportedException(
                "The configured workflow store does not support run snapshots.");
        var snapshot = await snapshots.ReadRunSnapshotAsync(
            workflowRunId,
            snapshotOptions,
            cancellationToken).ConfigureAwait(false);
        if (snapshot is null || !snapshotOptions.IncludeDiagnosis)
            return snapshot;
        var now = timeProvider.GetUtcNow();
        return WithDiagnosis(snapshot, now);
    }

    private WorkflowRunSnapshot WithDiagnosis(WorkflowRunSnapshot node, DateTimeOffset now) =>
        node with
        {
            Diagnosis = RunDiagnosis.Evaluate(
                node.Run,
                node.Steps,
                node.Dependencies,
                node.ActiveOperation,
                now,
                registry.TryGet(node.Run.WorkflowName, node.Run.WorkflowVersion, out _)),
            Children = node.Children.Select(child => WithDiagnosis(child, now)).ToArray()
        };

    /// <summary>
    /// Explains why a run is terminal, executable, waiting, blocked, leased,
    /// or unable to continue. Returns null when the run does not exist.
    /// </summary>
    public async Task<RunDiagnosis?> DiagnoseAsync(
        Guid workflowRunId,
        CancellationToken cancellationToken = default)
    {
        await leaseRecovery.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var run = await store.GetRunAsync(workflowRunId, cancellationToken)
            .ConfigureAwait(false);
        if (run is null)
            return null;
        var steps = await store.GetStepsAsync(workflowRunId, cancellationToken)
            .ConfigureAwait(false);
        var dependencies = await store.GetStepDependenciesAsync(
            workflowRunId, cancellationToken).ConfigureAwait(false);
        var operation = await store.GetActiveOperationAsync(
            workflowRunId, cancellationToken).ConfigureAwait(false);
        return Diagnose(run, steps, dependencies, operation);
    }

    private async Task<WorkflowRunProgress> CreateProgressSnapshotAsync(
        WorkflowRun run,
        RunProgressOptions options,
        CancellationToken cancellationToken)
    {
        var steps = await store.GetStepsAsync(run.Id, cancellationToken).ConfigureAwait(false);
        var events = options.IncludeEvents
            ? await store.GetEventsAsync(
                run.Id,
                afterSequence: 0,
                limit: options.EventsLimit,
                cancellationToken).ConfigureAwait(false)
            : [];
        var artifacts = options.IncludeArtifacts
            ? await store.GetArtifactsAsync(run.Id, cancellationToken).ConfigureAwait(false)
            : [];
        var operation = options.IncludeDiagnosis || options.IncludeActiveOperation
            ? await store.GetActiveOperationAsync(run.Id, cancellationToken).ConfigureAwait(false)
            : null;
        RunDiagnosis? diagnosis = null;
        if (options.IncludeDiagnosis)
        {
            var dependencies = await store.GetStepDependenciesAsync(
                run.Id, cancellationToken).ConfigureAwait(false);
            diagnosis = Diagnose(run, steps, dependencies, operation);
        }
        var sourceLineage = options.IncludeSourceLineage
            ? await GetSourceLineageAsync(
                run.SourceRunId,
                options.SourceLineageMaxDepth,
                cancellationToken).ConfigureAwait(false)
            : [];
        return new WorkflowRunProgress
        {
            Run = run,
            Steps = steps,
            Events = events,
            Artifacts = artifacts,
            ActiveOperation = operation,
            Diagnosis = diagnosis,
            SourceRun = sourceLineage.FirstOrDefault(),
            SourceLineage = sourceLineage
        };
    }

    private async Task<IReadOnlyList<WorkflowRun>> GetSourceLineageAsync(
        Guid? sourceRunId,
        int maxDepth,
        CancellationToken cancellationToken)
    {
        var lineage = new List<WorkflowRun>();
        var visited = new HashSet<Guid>();
        while (sourceRunId is { } id &&
            lineage.Count < maxDepth &&
            visited.Add(id))
        {
            var source = await store.GetRunAsync(id, cancellationToken).ConfigureAwait(false);
            if (source is null)
                break;
            lineage.Add(source);
            sourceRunId = source.SourceRunId;
        }
        return lineage;
    }

    private RunDiagnosis Diagnose(
        WorkflowRun run,
        IReadOnlyList<WorkflowStepRun> steps,
        IReadOnlyList<StepDependency> dependencies,
        WorkflowRunOperation? operation) =>
        RunDiagnosis.Evaluate(
            run,
            steps,
            dependencies,
            operation,
            timeProvider.GetUtcNow(),
            registry.TryGet(run.WorkflowName, run.WorkflowVersion, out _));

    /// <summary>
    /// Polls durable state without blocking a thread until a run terminates.
    /// Best-effort drives execution while waiting so parked waits resume
    /// without an external worker; terminal outcomes still come only from
    /// durable run state.
    /// </summary>
    public async Task<TOutput> WaitForCompletionAsync<TOutput>(
        Guid workflowRunId,
        DateTimeOffset? deadline = null,
        CancellationToken cancellationToken = default)
    {
        await leaseRecovery.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        while (true)
        {
            if (deadline is { } waitDeadline &&
                timeProvider.GetUtcNow() > waitDeadline)
            {
                throw new WorkflowTimeoutException(
                    $"Workflow '{workflowRunId:D}' did not complete before the wait deadline of {waitDeadline:O}.");
            }
            var run = await store.GetRunAsync(workflowRunId, cancellationToken)
                .ConfigureAwait(false) ??
                throw new WorkflowNotFoundException(
                    $"Workflow '{workflowRunId:D}' does not exist.");
            switch (run.Status)
            {
                case WorkflowStatus.Completed:
                    var expectedType = SerializationIdentity.TypeId(typeof(TOutput));
                    if (!string.Equals(
                            run.OutputType,
                            expectedType,
                            StringComparison.Ordinal))
                    {
                        throw new WorkflowSerializationException(
                            $"Workflow result was stored as '{run.OutputType}', not '{expectedType}'.");
                    }
                    try
                    {
                        var output = JsonSerializer.Deserialize<TOutput>(
                            run.OutputJson ?? "null",
                            serializerOptions);
                        if (output is null && default(TOutput) is not null)
                        {
                            throw new WorkflowSerializationException(
                                $"Stored workflow result '{expectedType}' was null.");
                        }
                        return output!;
                    }
                    catch (JsonException exception)
                    {
                        throw new WorkflowSerializationException(
                            $"Workflow result could not be deserialized as '{expectedType}'.",
                            exception);
                    }
                case WorkflowStatus.Failed:
                    throw new WorkflowExecutionFailedException(
                        workflowRunId,
                        run.Error ?? new WorkflowError
                        {
                            Type = ContractTypeIdentity.FullName(typeof(WorkflowStateException))!,
                            Message = "Workflow failed without persisted details.",
                            Timestamp = run.UpdatedAt
                        });
                case WorkflowStatus.Cancelled:
                    throw new OperationCanceledException(
                        $"Workflow '{workflowRunId:D}' was cancelled.");
                case WorkflowStatus.Compensated:
                    throw new WorkflowStateException(
                        $"Workflow '{workflowRunId:D}' was compensated and has no forward result to return.");
            }
            try
            {
                await ExecuteAsync(workflowRunId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // Driving is best-effort: terminal outcomes surface through
                // durable state on the next iteration with their mapped errors.
                ZhinuDiagnostics.RecordException(null, exception);
            }
            await Task.Delay(
                options.PollInterval,
                timeProvider,
                cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Lists a run's persisted wait records.</summary>
    public async Task<IReadOnlyList<WorkflowWait>> GetWaitsAsync(
        Guid workflowRunId,
        CancellationToken cancellationToken = default)
    {
        await leaseRecovery.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        if (store is not IWorkflowWaitRepository waits)
            return Array.Empty<WorkflowWait>();
        return await waits.ListWaitsAsync(workflowRunId, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Returns when a run has no immediately runnable work: terminal, or every
    /// open step covered by a parked wait that is neither ready nor due. The
    /// returned waits are the precise blocked reason. This observes; pair it
    /// with a driver (hosted dispatch or <c>ExecuteAsync</c>) to make progress.
    /// </summary>
    public async Task<BlockedRun> WaitUntilBlockedAsync(
        Guid workflowRunId,
        CancellationToken cancellationToken = default)
    {
        await leaseRecovery.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var run = await store.GetRunAsync(workflowRunId, cancellationToken)
                .ConfigureAwait(false) ??
                throw new WorkflowNotFoundException(
                    $"Workflow '{workflowRunId:D}' does not exist.");
            if (RunExecutionPipeline.IsTerminal(run.Status))
                return new BlockedRun { Run = run, BlockingWaits = Array.Empty<WorkflowWait>() };
            var waits = await GetWaitsAsync(workflowRunId, cancellationToken)
                .ConfigureAwait(false);
            var now = timeProvider.GetUtcNow();
            var blocking = waits
                .Where(wait => wait.Status == WaitStatus.Parked &&
                    (wait.AvailableAt is null || wait.AvailableAt > now))
                .ToList();
            var steps = await store.GetStepsAsync(workflowRunId, cancellationToken)
                .ConfigureAwait(false);
            var open = steps.Where(step =>
                step.Status is StepStatus.Pending or StepStatus.Running or StepStatus.Waiting);
            if (open.Any() && open.All(step => blocking.Any(wait => wait.StepKey == step.StepKey)))
                return new BlockedRun { Run = run, BlockingWaits = blocking };
            await Task.Delay(options.PollInterval, timeProvider, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>Streams committed events and survives missed in-process notifications.</summary>
    public async IAsyncEnumerable<WorkflowEvent> SubscribeAsync(
        Guid workflowRunId,
        long afterSequence = 0,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var cursor = afterSequence;
        using var subscription = eventSubscriptions.Own(workflowRunId);
        while (!cancellationToken.IsCancellationRequested)
        {
            var events = await GetEventsAsync(
                workflowRunId,
                cursor,
                100,
                cancellationToken).ConfigureAwait(false);
            foreach (var item in events)
            {
                cursor = item.Sequence;
                yield return item;
            }
            var run = await GetRunAsync(workflowRunId, cancellationToken)
                .ConfigureAwait(false);
            if (run is null || (RunExecutionPipeline.IsTerminal(run.Status) && events.Count == 0))
            {
                // A terminal transition may have committed events after the
                // events query above; re-read once before concluding, or a
                // torn read drops the terminal events.
                var tail = await GetEventsAsync(
                        workflowRunId, cursor, 100, cancellationToken)
                    .ConfigureAwait(false);
                var tailed = false;
                foreach (var item in tail)
                {
                    cursor = item.Sequence;
                    yield return item;
                    tailed = true;
                }
                if (tailed)
                    continue;
                yield break;
            }
            if (events.Count == 0)
            {
                await eventSubscriptions.WaitForNotificationOrPollAsync(
                    workflowRunId,
                    options.PollInterval,
                    timeProvider,
                    cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private void NotifyEventAppended(Guid workflowRunId) =>
        eventSubscriptions.Notify(workflowRunId);

    /// <summary>Returns a non-throwing point-in-time result for a run.</summary>
    public async Task<WorkflowResult<TOutput>> GetResultAsync<TOutput>(
        Guid workflowRunId,
        CancellationToken cancellationToken = default)
    {
        var run = await GetRunAsync(workflowRunId, cancellationToken)
            .ConfigureAwait(false) ?? throw new WorkflowNotFoundException(
                $"Workflow '{workflowRunId:D}' does not exist.");
        TOutput? value = default;
        if (run.Status == WorkflowStatus.Completed)
        {
            var expectedType = SerializationIdentity.TypeId(typeof(TOutput));
            if (!string.Equals(run.OutputType, expectedType, StringComparison.Ordinal))
            {
                throw new WorkflowSerializationException(
                    $"Workflow result was stored as '{run.OutputType}', not '{expectedType}'.");
            }
            try
            {
                value = JsonSerializer.Deserialize<TOutput>(
                    run.OutputJson ?? "null", serializerOptions);
            }
            catch (JsonException exception)
            {
                throw new WorkflowSerializationException(
                    $"Workflow result could not be deserialized as '{expectedType}'.",
                    exception);
            }
        }
        return new WorkflowResult<TOutput>
        {
            WorkflowRunId = workflowRunId,
            Status = run.Status,
            Value = value,
            Error = run.Error
        };
    }

    /// <summary>Cancels local executions and closes local subscriptions.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        foreach (var cancellation in runningCancellations.Values)
            await cancellation.CancelAsync().ConfigureAwait(false);
        var settleDeadline = timeProvider.GetUtcNow() + options.ShutdownTimeout;
        while (!runningCancellations.IsEmpty &&
               timeProvider.GetUtcNow() < settleDeadline)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(10), timeProvider)
                .ConfigureAwait(false);
        }
        eventSubscriptions.CompleteAll();
    }

    private void ThrowIfDisposed() =>
        ObjectDisposedException.ThrowIf(disposed != 0, this);

    /// <summary>
    /// Validates the opaque authority-subject binding without interpreting it:
    /// null means the run carries no authority identity; otherwise it must be
    /// a bounded token. Zhinu never assigns Hufu meaning to the value.
    /// </summary>
    private static void ValidateAuthoritySubjectBinding(string? binding)
    {
        if (binding is null) return;
        if (string.IsNullOrWhiteSpace(binding))
            throw new ArgumentException(
                "An authority-subject binding must be null or a bounded non-empty token.",
                nameof(binding));
        if (binding.Length > 4096 || binding.Any(char.IsControl))
            throw new ArgumentException(
                "An authority-subject binding must be at most 4096 characters with no control characters.",
                nameof(binding));
    }

    internal int SubscriptionChannelCount => eventSubscriptions.Count;

    private sealed class LoopProgressBuilder
    {
        public WorkflowStepRun? Condition { get; set; }

        public List<WorkflowStepRun> Body { get; } = [];

        public WorkflowStepRun? Commit { get; set; }
    }

    private static LoopBodyOutcomeKind? TryReadLoopOutcome(WorkflowStepRun? commit)
    {
        if (commit?.Status != StepStatus.Completed || commit.OutputJson is null)
            return null;

        try
        {
            using var document = JsonDocument.Parse(commit.OutputJson);
            var kind = document.RootElement
                .EnumerateObject()
                .FirstOrDefault(property =>
                    string.Equals(property.Name, "kind", StringComparison.OrdinalIgnoreCase))
                .Value;
            if (kind.ValueKind == JsonValueKind.String &&
                Enum.TryParse<LoopBodyOutcomeKind>(
                    kind.GetString(),
                    ignoreCase: true,
                    out var named) &&
                Enum.IsDefined(named))
            {
                return named;
            }
            if (kind.ValueKind == JsonValueKind.Number &&
                kind.TryGetInt32(out var numeric) &&
                Enum.IsDefined(typeof(LoopBodyOutcomeKind), numeric))
            {
                return (LoopBodyOutcomeKind)numeric;
            }
        }
        catch (JsonException)
        {
            // The raw durable row remains available to diagnostics. Progress
            // projection must not hide the rest of a run because one payload
            // is malformed or uses an unknown future representation.
        }
        return null;
    }

    private static JsonSerializerOptions CreateSerializerOptions() =>
        ZhinuJsonDefaults.CreateDefault();
}
