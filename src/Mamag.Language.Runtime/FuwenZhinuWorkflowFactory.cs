using System.Text.Json;
using Mamag.Language.Compiler;
using Mamag.Runtime;

namespace Mamag.Language.Runtime;

/// <summary>
/// Identifies the immutable provider and descriptor runtime snapshot available
/// to the Fuwen execution adapter.
/// </summary>
public interface IFuwenZhinuProviderRuntimeIdentity
{
    /// <summary>The exact trusted catalogue snapshot revision active at registration.</summary>
    string CatalogueSnapshotRevision { get; }

    /// <summary>The exact resolved descriptor set fingerprint active at registration.</summary>
    string ResolvedDescriptorSetFingerprint { get; }
}

/// <summary>A fixed, validated provider-runtime identity suitable for configuration and tests.</summary>
public sealed record FuwenZhinuProviderRuntimeIdentity : IFuwenZhinuProviderRuntimeIdentity
{
    /// <summary>Creates an exact immutable provider-runtime identity.</summary>
    public FuwenZhinuProviderRuntimeIdentity(
        string catalogueSnapshotRevision,
        string resolvedDescriptorSetFingerprint)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(catalogueSnapshotRevision);
        ArgumentException.ThrowIfNullOrWhiteSpace(resolvedDescriptorSetFingerprint);
        CatalogueSnapshotRevision = catalogueSnapshotRevision;
        ResolvedDescriptorSetFingerprint = resolvedDescriptorSetFingerprint;
    }

    /// <inheritdoc />
    public string CatalogueSnapshotRevision { get; }

    /// <inheritdoc />
    public string ResolvedDescriptorSetFingerprint { get; }
}

/// <summary>Raised when an admission result cannot safely become a Zhinu registration.</summary>
public sealed class FuwenZhinuAdmissionException : InvalidOperationException
{
    /// <summary>Creates an admission-boundary failure with a safe diagnostic message.</summary>
    public FuwenZhinuAdmissionException(string message) : base(message) { }
}

/// <summary>Raised when execution reaches an adapter capability that has not shipped.</summary>
public sealed class FuwenZhinuAdapterException : NotSupportedException
{
    /// <summary>Creates an adapter capability failure with a safe diagnostic message.</summary>
    public FuwenZhinuAdapterException(string message) : base(message) { }
}

/// <summary>Raised when a provider result cannot satisfy the admitted execution contract.</summary>
public sealed class FuwenZhinuExecutionException : InvalidOperationException
{
    /// <summary>Creates an adapter execution failure.</summary>
    public FuwenZhinuExecutionException(string message) : base(message) { }

    /// <summary>Creates an adapter execution failure from a provider-neutral failure.</summary>
    public FuwenZhinuExecutionException(ExecutionFailure failure)
        : base(failure?.Message ?? throw new ArgumentNullException(nameof(failure))) =>
        Failure = failure;

    /// <summary>The provider-neutral failure, when the failure came from an execution port.</summary>
    public ExecutionFailure? Failure { get; }
}

/// <summary>The provider-neutral execution ports used by the sequential Zhinu adapter.</summary>
public sealed class FuwenZhinuExecutionPorts
{
    /// <summary>Creates bounded execution options for provider calls.</summary>
    public sealed class Options
    {
        /// <summary>The maximum total attempts for one infrastructure retry loop.</summary>
        public const int MaximumAllowedInfrastructureAttempts = 8;
        /// <summary>The largest host fan-out concurrency bound accepted by this adapter.</summary>
        public const int MaximumAllowedFanOutConcurrency = 256;

        /// <summary>Creates options. The count includes the first provider attempt.</summary>
        public Options(int maximumInfrastructureAttempts = 1, int maximumFanOutConcurrency = 32)
        {
            if (maximumInfrastructureAttempts < 1 ||
                maximumInfrastructureAttempts > MaximumAllowedInfrastructureAttempts)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maximumInfrastructureAttempts),
                    $"Infrastructure attempts must be between 1 and {MaximumAllowedInfrastructureAttempts}.");
            }

            MaximumInfrastructureAttempts = maximumInfrastructureAttempts;
            if (maximumFanOutConcurrency < 1 || maximumFanOutConcurrency > MaximumAllowedFanOutConcurrency)
                throw new ArgumentOutOfRangeException(nameof(maximumFanOutConcurrency));
            MaximumFanOutConcurrency = maximumFanOutConcurrency;
        }

        /// <summary>The maximum total attempts for one infrastructure retry loop.</summary>
        public int MaximumInfrastructureAttempts { get; }
        /// <summary>The host ceiling applied to all keyed fan-out regions.</summary>
        public int MaximumFanOutConcurrency { get; }
    }

    /// <summary>Creates a complete provider-port set for sequential execution.</summary>
    public FuwenZhinuExecutionPorts(
        IActivityExecutor activityExecutor,
        IContextProvider contextProvider,
        IInferenceExecutor inferenceExecutor)
        : this(activityExecutor, contextProvider, inferenceExecutor, observer: null)
    {
    }

    /// <summary>Creates a complete provider-port set with an optional non-authoritative observer.</summary>
    public FuwenZhinuExecutionPorts(
        IActivityExecutor activityExecutor,
        IContextProvider contextProvider,
        IInferenceExecutor inferenceExecutor,
        IExecutionObserver? observer)
        : this(activityExecutor, contextProvider, inferenceExecutor, observer, new Options())
    {
    }

    /// <summary>Creates a complete provider-port set with bounded retry options.</summary>
    public FuwenZhinuExecutionPorts(
        IActivityExecutor activityExecutor,
        IContextProvider contextProvider,
        IInferenceExecutor inferenceExecutor,
        IExecutionObserver? observer,
        Options options,
        IInferenceTurnExecutor? turnExecutor = null,
        IInferenceReadToolExecutor? readToolExecutor = null,
        InferenceLimitSet? inferenceHostCeilings = null,
        IInferenceEvidenceSink? evidenceSink = null)
        : this(activityExecutor, contextProvider, inferenceExecutor, observer, options,
            turnExecutor, readToolExecutor, inferenceHostCeilings, evidenceSink, protectedPayloadStore: null)
    {
    }

    /// <summary>Creates a provider-port set with host-owned protected storage for coordinated tool results.</summary>
    public FuwenZhinuExecutionPorts(
        IActivityExecutor activityExecutor,
        IContextProvider contextProvider,
        IInferenceExecutor inferenceExecutor,
        IExecutionObserver? observer,
        Options options,
        IInferenceTurnExecutor? turnExecutor,
        IInferenceReadToolExecutor? readToolExecutor,
        InferenceLimitSet? inferenceHostCeilings,
        IInferenceEvidenceSink? evidenceSink,
        IInferenceProtectedPayloadStore? protectedPayloadStore)
    {
        ActivityExecutor = activityExecutor ?? throw new ArgumentNullException(nameof(activityExecutor));
        ContextProvider = contextProvider ?? throw new ArgumentNullException(nameof(contextProvider));
        InferenceExecutor = inferenceExecutor ?? throw new ArgumentNullException(nameof(inferenceExecutor));
        Observer = observer;
        ExecutionOptions = options ?? throw new ArgumentNullException(nameof(options));
        TurnExecutor = turnExecutor;
        ReadToolExecutor = readToolExecutor;
        InferenceHostCeilings = inferenceHostCeilings;
        EvidenceSink = evidenceSink;
        ProtectedPayloadStore = protectedPayloadStore;
    }

    /// <summary>Executes trusted activity descriptors.</summary>
    public IActivityExecutor ActivityExecutor { get; }
    /// <summary>Resolves trusted context-provider descriptors.</summary>
    public IContextProvider ContextProvider { get; }
    /// <summary>Executes trusted inference descriptors.</summary>
    public IInferenceExecutor InferenceExecutor { get; }
    /// <summary>
    /// Executes one bounded normalized model turn for the complex-inference
    /// coordinator, or null when inference nodes use the one-call executor.
    /// </summary>
    public IInferenceTurnExecutor? TurnExecutor { get; }
    /// <summary>
    /// Executes exact admitted read tools for the complex-inference
    /// coordinator, or null when no host tool execution is configured.
    /// </summary>
    public IInferenceReadToolExecutor? ReadToolExecutor { get; }
    /// <summary>
    /// Optional host aggregate ceilings combined with authored protocol limits.
    /// Source bounds may narrow these ceilings and may never expand them.
    /// </summary>
    public InferenceLimitSet? InferenceHostCeilings { get; }
    /// <summary>
    /// Optional non-authoritative sink for coordinated-inference evidence. A
    /// missing sink or a sink failure cannot alter execution truth.
    /// </summary>
    public IInferenceEvidenceSink? EvidenceSink { get; }
    /// <summary>Host-owned durable leaf-account ledger for coordinated inference budgets.</summary>
    public IInferenceBudgetLedger? BudgetLedger { get; init; }
    /// <summary>Host-owned durable storage for raw results of coordinated read-tool calls.</summary>
    public IInferenceProtectedPayloadStore? ProtectedPayloadStore { get; }
    /// <summary>Receives best-effort lifecycle observations, or null when observations are disabled.</summary>
    public IExecutionObserver? Observer { get; }
    /// <summary>The validated bounded execution options.</summary>
    public Options ExecutionOptions { get; }
    /// <summary>
    /// Admitted execution fingerprints whose durable step evidence this
    /// registration accepts from a different source run. The host sets this
    /// when migrating across plan versions, or includes the current
    /// fingerprint when an identical-plan fork may reuse copied evidence.
    /// Reused steps keep their original invocation evidence; exact structural
    /// paths and request fingerprints are still required. Empty by default,
    /// preserving strict run fencing.
    /// </summary>
    public IReadOnlySet<string> PriorExecutionFingerprints { get; init; } =
        new HashSet<string>(StringComparer.Ordinal);
}

/// <summary>
/// A verified, admission-bound Fuwen definition and its Zhinu registration.
/// </summary>
public sealed class FuwenZhinuWorkflowRegistration
{
    internal FuwenZhinuWorkflowRegistration(
        string name,
        string version,
        WorkflowDefinitionDocument definition,
        FuwenZhinuExecutionPorts? executionPorts,
        IReadOnlyDictionary<DescriptorReference, CallableSignature> trustedToolSignatures,
        GroupedWorkflowDefinitionDocument? groupedDefinition,
        ActivityGroupManifest? groupManifest)
    {
        TrustedToolSignatures = trustedToolSignatures ?? throw new ArgumentNullException(nameof(trustedToolSignatures));
        Name = RequireText(name, nameof(name));
        Version = RequireText(version, nameof(version));
        Definition = definition ?? throw new ArgumentNullException(nameof(definition));
        ExecutionPorts = executionPorts;
        GroupedDefinition = groupedDefinition;
        var workflowDefinition = new WorkflowDefinition { Name = Name, Version = Version };
        Func<IWorkflow<JsonElement, JsonElement>> factory = () => new FuwenZhinuSequentialWorkflow(
            Definition.ReadPlan(), Definition.ExecutionFingerprint, ExecutionPorts, TrustedToolSignatures,
            GroupedDefinition?.Groups, GroupedDefinition?.Fingerprint);
        ZhinuRegistration = groupManifest is null
            ? new WorkflowRegistration<JsonElement, JsonElement>(workflowDefinition, factory)
            : new WorkflowRegistration<JsonElement, JsonElement>(workflowDefinition, factory, groupManifest);
    }

    /// <summary>The host-defined durable Zhinu workflow name.</summary>
    public string Name { get; }

    /// <summary>The host-defined durable Zhinu workflow version.</summary>
    public string Version { get; }

    /// <summary>The verified immutable definition stored for this registration.</summary>
    public WorkflowDefinitionDocument Definition { get; }

    /// <summary>The exact hierarchy bundle pinned by this registration, when grouped.</summary>
    public GroupedWorkflowDefinitionDocument? GroupedDefinition { get; }

    internal IReadOnlyDictionary<DescriptorReference, CallableSignature> TrustedToolSignatures { get; }

    /// <summary>The provider ports bound to this registration, or null for admission-only registration.</summary>
    public FuwenZhinuExecutionPorts? ExecutionPorts { get; }

    /// <summary>The durable Zhinu registration carrying the Fuwen execution fingerprint.</summary>
    public WorkflowRegistration<JsonElement, JsonElement> ZhinuRegistration { get; }

    /// <summary>Registers this exact admission-bound definition with a Zhinu registry.</summary>
    public WorkflowRegistry Register(WorkflowRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        return registry.Register(ZhinuRegistration);
    }

    private static string RequireText(string value, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, name);
        return value;
    }
}

/// <summary>
/// Creates Zhinu registrations only from a successful, in-process Fuwen
/// admission receipt and matching immutable provider runtime identity.
/// </summary>
/// <remarks>
/// A <see cref="WorkflowAdmissionReceipt"/> is deliberately not serialized or
/// reconstructed. On process startup, hosts must re-admit and re-register a
/// definition before resuming a durable Zhinu run.
/// </remarks>
public sealed class FuwenZhinuWorkflowFactory
{
    private readonly IWorkflowDefinitionStore definitionStore;
    private readonly IFuwenZhinuProviderRuntimeIdentity providerRuntimeIdentity;
    private readonly FuwenZhinuExecutionPorts? executionPorts;

    /// <summary>Creates the registration boundary over one immutable definition store and runtime identity.</summary>
    public FuwenZhinuWorkflowFactory(
        IWorkflowDefinitionStore definitionStore,
        IFuwenZhinuProviderRuntimeIdentity providerRuntimeIdentity)
    {
        this.definitionStore = definitionStore ?? throw new ArgumentNullException(nameof(definitionStore));
        this.providerRuntimeIdentity = providerRuntimeIdentity ?? throw new ArgumentNullException(nameof(providerRuntimeIdentity));
    }

    /// <summary>Creates an admission and sequential-execution boundary.</summary>
    public FuwenZhinuWorkflowFactory(
        IWorkflowDefinitionStore definitionStore,
        IFuwenZhinuProviderRuntimeIdentity providerRuntimeIdentity,
        FuwenZhinuExecutionPorts executionPorts)
    {
        this.definitionStore = definitionStore ?? throw new ArgumentNullException(nameof(definitionStore));
        this.providerRuntimeIdentity = providerRuntimeIdentity ?? throw new ArgumentNullException(nameof(providerRuntimeIdentity));
        this.executionPorts = executionPorts ?? throw new ArgumentNullException(nameof(executionPorts));
    }

    /// <summary>
    /// Verifies, stores, reloads, and adapts one successfully admitted definition.
    /// </summary>
    public ValueTask<FuwenZhinuWorkflowRegistration> CreateAsync(
        string name,
        string version,
        WorkflowAdmissionResult admission,
        CancellationToken cancellationToken = default) => CreateCoreAsync(name, version, admission, null, cancellationToken);

    /// <summary>Registers an admitted pinned expansion and its exact hierarchy companion.</summary>
    public ValueTask<FuwenZhinuWorkflowRegistration> CreateGroupedAsync(
        string name, string version, GroupedWorkflowAdmissionResult admission, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(admission);
        if (!admission.Succeeded) throw new FuwenZhinuAdmissionException("Grouped registration requires successful admission of the exact bundle.");
        var verified = GroupedWorkflowDefinitionDocument.LoadVerified(admission.Definition.Fingerprint, admission.Definition.CanonicalBytes.Span);
        return CreateCoreAsync(name, version, admission.Admission, verified, cancellationToken);
    }

    private async ValueTask<FuwenZhinuWorkflowRegistration> CreateCoreAsync(
        string name, string version, WorkflowAdmissionResult admission, GroupedWorkflowDefinitionDocument? groupedDefinition,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        ArgumentNullException.ThrowIfNull(admission);
        cancellationToken.ThrowIfCancellationRequested();

        if (!admission.Succeeded || admission.Receipt is null || admission.Compilation.Definition is null)
        {
            throw new FuwenZhinuAdmissionException(
                "Zhinu registration requires a successful Fuwen admission result with an in-process receipt and immutable definition.");
        }

        var receipt = admission.Receipt;
        var definition = admission.Compilation.Definition;
        VerifyDefinitionFingerprint(receipt, definition);
        VerifyProviderRuntimeIdentity(receipt, providerRuntimeIdentity);

        var admittedPlan = definition.ReadPlan();
        if (!admittedPlan.UsesExpandedGroupScopes && EnumerateNodes(admittedPlan.Nodes).OfType<RepeatNode>()
            .GroupBy(node => node.Name, StringComparer.Ordinal).Any(group => group.Count() > 1))
            throw new FuwenZhinuAdmissionException("Ungrouped repeats require unique native loop names across structured regions.");
        if (groupedDefinition is null && admittedPlan.UsesExpandedGroupScopes)
            throw new FuwenZhinuAdmissionException("Expanded group scopes require their admitted hierarchy companion.");
        ActivityGroupManifest? groupManifest = null;
        if (groupedDefinition is not null)
        {
            if (definitionStore is not IGroupedWorkflowDefinitionStore)
                throw new FuwenZhinuAdmissionException("Grouped registration requires an immutable grouped-definition store.");
            if (groupedDefinition.Definition.ExecutionFingerprint != definition.ExecutionFingerprint)
                throw new FuwenZhinuAdmissionException("Grouped definition differs from the admitted execution plan.");
            if (EnumerateNodes(admittedPlan.Nodes).Any(node => node is InferenceNode { Protocol: not null }))
                throw new FuwenZhinuAdmissionException("The group profile does not support coordinated inference.");
            var fanOuts = EnumerateNodes(admittedPlan.Nodes).OfType<FanOutNode>().ToArray();
            if (fanOuts.Length != 0)
            {
                if (!admittedPlan.UsesExpandedGroupScopes || fanOuts.Length != 1 ||
                    EnumerateNodes(admittedPlan.Nodes).Any(node => node is RepeatNode))
                    throw new FuwenZhinuAdmissionException("Grouped fan-out supports one root scope without repeat composition under the v4 key contract.");
                var fanOut = fanOuts[0];
                if (fanOut.Selection is not null)
                {
                    // Only a terminal root selection is qualified. No fixed-key downstream
                    // operations or conditional/loop ancestors may observe changing values.
                    var roots = admittedPlan.Nodes;
                    if (roots.Count is < 2 or > 3 || roots[^2] != fanOut || roots[^1] is not ReturnNode
                        { Value: NodeOutputBinding { Projection.Count: 0 } output } || output.NodePath != fanOut.StructuralPath ||
                        roots.Take(roots.Count - 2).Any(node => node is not (ActivityNode or ContextNode or InferenceNode)))
                        throw new FuwenZhinuAdmissionException("Explicit selection requires at most one root selector followed by one terminal fan-out and its direct return.");
                }
                var epochCount = fanOut.Selection?.MaximumEpochs ?? 1;
                _ = FuwenGroupExecution.FanOutItemRoot(groupedDefinition.Groups, fanOut);
                if (!HasGuaranteedFanOutOperation(fanOut.Body))
                    throw new FuwenZhinuAdmissionException("Grouped fan-out requires a durable operation on every structural body path.");
                var body = EnumerateNodes(fanOut.Body).ToArray();
                var itemGroupCount = groupedDefinition.Groups.Groups.Count(group =>
                    group.GroupKey.StartsWith(fanOut.StructuralPath + "/$body/", StringComparison.Ordinal));
                if ((long)epochCount * fanOut.MaximumItems * itemGroupCount + groupedDefinition.Groups.Groups.Count - itemGroupCount >
                    ActivityGroupOccurrence.MaximumAllowedOccurrencesPerRun)
                    throw new FuwenZhinuAdmissionException("Grouped fan-out exceeds the occurrence budget.");
                if ((long)epochCount * fanOut.MaximumItems * (body.Length + 1) > 4096)
                    throw new FuwenZhinuAdmissionException("Grouped fan-out exceeds the bounded item-operation budget.");
                if (body.OfType<InferenceNode>().Any(node => node.FailureFallback is not null))
                    throw new FuwenZhinuAdmissionException("Grouped fan-out inference fallback has no qualified lowering.");
                foreach (var child in body.Where(node => node is ActivityNode or ContextNode or InferenceNode))
                    try
                    {
                        _ = RuntimeNodeIdentity.CreateFanOutItem(fanOut.Selection is null ? fanOut.StructuralPath : FuwenZhinuStepKeys.SelectionRuntimePath(fanOut.StructuralPath, epochCount), new IntegerRuntimeKey(0),
                            FuwenZhinuStepKeys.RepeatBodyStepName(child.StructuralPath, fanOut.StructuralPath, true));
                    }
                    catch (ArgumentException)
                    {
                        throw new FuwenZhinuAdmissionException("Grouped fan-out runtime paths exceed the identity budget.");
                    }
            }
            if (!admittedPlan.UsesExpandedGroupScopes && EnumerateNodes(admittedPlan.Nodes).Any(node => node is RepeatNode))
                throw new FuwenZhinuAdmissionException("Grouped repeats require the v4 expansion/key contract.");
            ValidateExecutableSubset(admittedPlan.Nodes, insideFanOut: false, insideRepeat: false, coordinated: false);
            if (EnumerateNodes(admittedPlan.Nodes).OfType<RepeatNode>().SelectMany(repeat => EnumerateNodes(repeat.Body))
                .OfType<InferenceNode>().Any(inference => inference.FailureFallback is not null))
                throw new FuwenZhinuAdmissionException("Inference fallback inside a grouped repeat has no qualified lowering.");
            foreach (var repeat in EnumerateNodes(admittedPlan.Nodes).OfType<RepeatNode>())
                foreach (var child in EnumerateNodes(repeat.Body).Where(child => child is ActivityNode or ContextNode or InferenceNode))
                    try
                    {
                        _ = RuntimeNodeIdentity.CreateIteration(repeat.StructuralPath, repeat.MaxIterations,
                        FuwenZhinuStepKeys.RepeatBodyStepName(child.StructuralPath, repeat.StructuralPath, true));
                    }
                    catch (ArgumentException) { throw new FuwenZhinuAdmissionException("Grouped repeat runtime paths exceed the identity budget."); }
            groupManifest = FuwenGroupExecution.Translate(groupedDefinition.Groups);
        }
        if (executionPorts?.TurnExecutor is not null)
        {
            foreach (var node in EnumerateNodes(admittedPlan.Nodes).OfType<InferenceNode>())
            {
                if (node.Protocol is null) continue;
                foreach (var tool in node.Tools ?? [])
                {
                    if (!admission.TrustedToolSignatures.ContainsKey(tool))
                        throw new FuwenZhinuAdmissionException(
                            $"Inference node '{node.StructuralPath}' has no exact trusted callable signature for tool '{tool.Name}@{tool.Version}'.");
                }
            }
        }
        var coordinated = executionPorts?.TurnExecutor is not null;
        if (executionPorts is not null)
            ValidateExecutableSubset(admittedPlan.Nodes, insideFanOut: false, insideRepeat: false, coordinated);
        if (executionPorts is not null)
            ValidateInferenceBindings(
                admittedPlan,
                executionPorts.InferenceExecutor as IInferenceExecutorManifest,
                executionPorts.InferenceExecutor as IInferenceExecutorPreflight,
                executionPorts.TurnExecutor as IInferenceTurnExecutorManifest,
                requiresProtocol: executionPorts.TurnExecutor is not null,
                hasReadToolExecutor: executionPorts.ReadToolExecutor is not null,
                hostCeilings: executionPorts.InferenceHostCeilings,
                hasProtectedPayloadStore: executionPorts.ProtectedPayloadStore is not null,
                trustedToolSignatures: admission.TrustedToolSignatures);

        ValidateProviderIdentityBudgets(admittedPlan);
        await definitionStore.StoreAsync(definition, cancellationToken).ConfigureAwait(false);
        var stored = await definitionStore.ReadAsync(receipt.ExecutionFingerprint, cancellationToken).ConfigureAwait(false);
        if (stored is null)
        {
            throw new FuwenZhinuAdmissionException(
                "The immutable Fuwen definition was not available after storage and cannot be registered.");
        }

        VerifyStoredDefinition(definition, stored);
        if (groupedDefinition is not null)
        {
            var groupedStore = (IGroupedWorkflowDefinitionStore)definitionStore;
            await groupedStore.StoreGroupedAsync(groupedDefinition, cancellationToken).ConfigureAwait(false);
            var restored = await groupedStore.ReadGroupedAsync(groupedDefinition.Fingerprint, cancellationToken).ConfigureAwait(false);
            if (restored is null || restored.Fingerprint != groupedDefinition.Fingerprint ||
                !restored.CanonicalBytes.Span.SequenceEqual(groupedDefinition.CanonicalBytes.Span))
                throw new FuwenZhinuAdmissionException("The stored group companion differs from the admitted bundle.");
            groupedDefinition = restored;
        }
        return new FuwenZhinuWorkflowRegistration(name, version, stored, executionPorts,
            admission.TrustedToolSignatures, groupedDefinition, groupManifest);
    }

    private static bool HasGuaranteedFanOutOperation(IEnumerable<WorkflowNode> nodes) => nodes.Any(node =>
        node is ActivityNode or ContextNode or InferenceNode || node is ConditionalNode conditional &&
        HasGuaranteedFanOutOperation(conditional.Then) && HasGuaranteedFanOutOperation(conditional.Else));

    private static void ValidateProviderIdentityBudgets(WorkflowPlan plan)
    {
        // Runtime paths include a run GUID and slash wherever invocation identity
        // is run-scoped. Check the full identity before writing an executable bundle.
        const int runPrefixBytes = 37;
        void Walk(IEnumerable<WorkflowNode> nodes, RepeatNode? repeat = null, FanOutNode? fanOut = null)
        {
            foreach (var node in nodes)
            {
                if (node is ConditionalNode condition)
                {
                    Walk(condition.Then, repeat, fanOut);
                    Walk(condition.Else, repeat, fanOut);
                }
                else if (node is RepeatNode nestedRepeat) Walk(nestedRepeat.Body, nestedRepeat, fanOut);
                else if (node is FanOutNode nestedFanOut) Walk(nestedFanOut.Body, repeat, nestedFanOut);
                else if (node is ActivityNode or ContextNode or InferenceNode)
                {
                    try
                    {
                        var path = node.StructuralPath;
                        var scoped = repeat is null && fanOut is null || plan.IrVersion == FuwenContracts.RunScopedDynamicsIrVersion;
                        if (fanOut is not null)
                        {
                            var parentPath = fanOut.Selection is { } selection
                                ? FuwenZhinuStepKeys.SelectionRuntimePath(fanOut.StructuralPath, selection.MaximumEpochs) : fanOut.StructuralPath;
                            var itemPath = RuntimeNodeIdentity.CreateFanOutItem(parentPath, new IntegerRuntimeKey(0));
                            if (plan.UsesExpandedGroupScopes)
                            {
                                path = itemPath + "/" + FuwenZhinuStepKeys.RepeatBodyStepName(node.StructuralPath, fanOut.StructuralPath, true);
                                scoped = true;
                            }
                            else path = itemPath + "/" + node.StructuralPath[(node.StructuralPath.IndexOf("/$body/", StringComparison.Ordinal) + 7)..];
                        }
                        else if (repeat is not null)
                            path = RuntimeNodeIdentity.CreateIteration(repeat.StructuralPath, repeat.MaxIterations,
                                FuwenZhinuStepKeys.RepeatBodyStepName(node.StructuralPath, repeat.StructuralPath, plan.UsesExpandedGroupScopes));
                        if (System.Text.Encoding.UTF8.GetByteCount(path) + (scoped ? runPrefixBytes : 0) > ExecutionInvocation.MaximumPathUtf8Bytes)
                            throw new ArgumentException("Provider invocation path exceeds its UTF-8 budget.");
                    }
                    catch (ArgumentException)
                    {
                        throw new FuwenZhinuAdmissionException($"Provider invocation identity at '{node.StructuralPath}' exceeds its runtime path budget.");
                    }
                }
            }
        }
        Walk(plan.Nodes);
    }

    private static void ValidateExecutableSubset(IEnumerable<WorkflowNode> nodes, bool insideFanOut, bool insideRepeat, bool coordinated)
    {
        foreach (var node in nodes)
        {
            if (insideFanOut && node is not ActivityNode and not ContextNode and not InferenceNode and not ConditionalNode)
            {
                throw new FuwenZhinuAdmissionException(
                    $"The sequential Zhinu adapter does not support '{node.GetType().Name}' inside fan-out body '{node.StructuralPath}'.");
            }
            if (insideFanOut && coordinated && node is InferenceNode protocolInference && protocolInference.Protocol is not null)
            {
                throw new FuwenZhinuAdmissionException(
                    $"The sequential Zhinu adapter does not support coordinated inference '{node.StructuralPath}' inside fan-out; " +
                    "a fan-out item has no item-scoped nested-loop primitive for per-operation durable steps.");
            }
            if (insideRepeat && node is not ActivityNode and not ContextNode and not InferenceNode and not ConditionalNode and not CheckpointNode and not WaitNode)
            {
                throw new FuwenZhinuAdmissionException(
                    $"The sequential Zhinu adapter does not support '{node.GetType().Name}' inside repeat body '{node.StructuralPath}'.");
            }

            switch (node)
            {
                case ConditionalNode conditional:
                    if (conditional.Merge is not null && insideFanOut)
                        throw new FuwenZhinuAdmissionException(
                            $"The sequential Zhinu adapter does not support value-producing conditional '{conditional.StructuralPath}' inside fan-out.");
                    ValidateExecutableSubset(conditional.Then, insideFanOut, insideRepeat, coordinated);
                    ValidateExecutableSubset(conditional.Else, insideFanOut, insideRepeat, coordinated);
                    break;
                case FanOutNode fanOut:
                    if (insideFanOut)
                    {
                        throw new FuwenZhinuAdmissionException(
                            $"The sequential Zhinu adapter does not support nested fan-out body '{fanOut.StructuralPath}'.");
                    }
                    if (insideRepeat)
                    {
                        throw new FuwenZhinuAdmissionException(
                            $"The sequential Zhinu adapter does not support fan-out '{fanOut.StructuralPath}' inside repeat; nested regions need iteration-scoped step keys.");
                    }
                    ValidateExecutableSubset(fanOut.Body, insideFanOut: true, insideRepeat: false, coordinated);
                    break;
                case RepeatNode repeat:
                    if (insideFanOut)
                    {
                        throw new FuwenZhinuAdmissionException(
                            $"The sequential Zhinu adapter does not support repeat '{repeat.StructuralPath}' inside fan-out; nested regions need iteration-scoped step keys.");
                    }
                    if (insideRepeat)
                    {
                        throw new FuwenZhinuAdmissionException(
                            $"The sequential Zhinu adapter does not support nested repeat '{repeat.StructuralPath}'; nested regions need iteration-scoped step keys.");
                    }
                    ValidateExecutableSubset(repeat.Body, insideFanOut: false, insideRepeat: true, coordinated);
                    break;
            }
        }
    }

    private static void ValidateInferenceBindings(
        WorkflowPlan plan,
        IInferenceExecutorManifest? manifest,
        IInferenceExecutorPreflight? preflight,
        IInferenceTurnExecutorManifest? turnManifest,
        bool requiresProtocol,
        bool hasReadToolExecutor,
        InferenceLimitSet? hostCeilings,
        bool hasProtectedPayloadStore,
        IReadOnlyDictionary<DescriptorReference, CallableSignature> trustedToolSignatures)
    {
        foreach (var node in EnumerateNodes(plan.Nodes).OfType<InferenceNode>())
        {
            DescriptorReference? promptTemplate = node.PromptTemplate;
            string? promptDigest = null;
            if (node.PromptName is not null)
            {
                var prompt = plan.Prompts!.Single(candidate =>
                    string.Equals(candidate.Name, node.PromptName, StringComparison.Ordinal));
                promptTemplate = prompt.RegisteredSource;
                if (promptTemplate is null)
                    promptDigest = prompt.GetSemanticDigest();
                else if (manifest is null && preflight is null)
                {
                    throw new FuwenZhinuAdmissionException(
                        $"Inference node '{node.StructuralPath}' uses registered prompt alias '{prompt.Name}', " +
                        "but the configured inference executor cannot preflight exact prompt-template bindings.");
                }
            }

            // Only nodes carrying aggregate protocol limits take the
            // coordinated path; one-call nodes keep their established behavior
            // even when a turn executor is configured for other nodes.
            var coordinated = requiresProtocol && node.Protocol is not null;
            if (coordinated && hostCeilings?.GetMaximum(InferenceLimitDimension.CostMicrounits) is not null &&
                node.Protocol!.Limits.Cost is null)
            {
                throw new FuwenZhinuAdmissionException(
                    $"Inference node '{node.StructuralPath}' has a host cost ceiling without an admitted source currency; a currency-free amount cannot bound monetary spend.");
            }
            if (coordinated &&
                CoordinatedInferenceBudgetPolicy.RequiresUnsupportedHardCeiling(node, hostCeilings))
            {
                throw new FuwenZhinuAdmissionException(
                    $"Inference node '{node.StructuralPath}' requires a hard prompt, total-token, or cost ceiling, " +
                    "but the configured turn executor has no provider-backed maximum-charge guarantee for strict admission. " +
                    "Use explicit aggregate advisory monitoring only when an after-call overrun is acceptable.");
            }
            if (coordinated && turnManifest is null)
            {
                throw new FuwenZhinuAdmissionException(
                    $"Inference node '{node.StructuralPath}' requires a manifest from the configured turn executor; " +
                    "preflight from a different inference executor cannot establish turn capabilities.");
            }
            if (!coordinated && manifest is null && preflight is null)
            {
                throw new FuwenZhinuAdmissionException(
                    $"Inference node '{node.StructuralPath}' requires an inference executor manifest or preflight implementation.");
            }
            if (coordinated && !hasReadToolExecutor && node.Tools is { Count: > 0 })
            {
                throw new FuwenZhinuAdmissionException(
                    $"Inference node '{node.StructuralPath}' declares model-callable tools for coordinated inference, " +
                    "but no read-tool executor is configured.");
            }
            if (coordinated && !hasProtectedPayloadStore && node.Tools is { Count: > 0 })
            {
                throw new FuwenZhinuAdmissionException(
                    $"Inference node '{node.StructuralPath}' declares model-callable tools for coordinated inference, " +
                    "but no host-owned protected-payload store is configured for durable tool results.");
            }
            if (coordinated && node.Tools is { Count: > 0 } declaredTools &&
                declaredTools.Select(static tool => tool.Name).Distinct(StringComparer.Ordinal).Count() != declaredTools.Count)
            {
                throw new FuwenZhinuAdmissionException(
                    $"Inference node '{node.StructuralPath}' declares multiple tools with the same provider-visible name.");
            }

            // The coordinator renders workflow-owned prompts itself; a
            // registered template or alias has no renderer on this path, so
            // reject it at admission rather than at runtime.
            if (coordinated && (node.PromptTemplate is not null || promptTemplate is not null))
            {
                throw new FuwenZhinuAdmissionException(
                    $"Inference node '{node.StructuralPath}' uses a registered prompt template, " +
                    "but coordinated inference requires a workflow-owned prompt.");
            }

            var requiresHardCompletionTokenLimit = coordinated &&
                (node.Limits?.MaxTokens is not null ||
                 node.Protocol?.Limits.MaxCompletionTokens is not null ||
                 hostCeilings?.GetMaximum(InferenceLimitDimension.CompletionTokens) is not null);
            var requiredLimits = node.Protocol is null
                ? new InferenceLimitSet()
                : ToInferenceLimitSet(node.Protocol.Limits);
            if (coordinated && node.Protocol!.BudgetEnforcement == InferenceBudgetEnforcement.Advisory)
            {
                // These are post-call monitoring allowances, not capabilities
                // the selected transport must claim to enforce before spend.
                requiredLimits = new InferenceLimitSet(requiredLimits.Limits.Where(static limit =>
                    limit.Dimension is not (InferenceLimitDimension.PromptTokens or
                        InferenceLimitDimension.TotalTokens or InferenceLimitDimension.CostMicrounits)).ToArray());
            }
            if (coordinated && hostCeilings?.GetMaximum(InferenceLimitDimension.CompletionTokens) is long hostCompletionMaximum)
            {
                var authoredCompletionMaximum = requiredLimits.GetMaximum(InferenceLimitDimension.CompletionTokens);
                var effectiveCompletionMaximum = authoredCompletionMaximum is long authoredMaximum
                    ? Math.Min(authoredMaximum, hostCompletionMaximum)
                    : hostCompletionMaximum;
                requiredLimits = new InferenceLimitSet(requiredLimits.Limits
                    .Where(static limit => limit.Dimension != InferenceLimitDimension.CompletionTokens)
                    .Append(new InferenceLimit(InferenceLimitDimension.CompletionTokens, effectiveCompletionMaximum))
                    .ToArray());
            }
            IReadOnlyList<InferenceToolRequirement>? modelToolRequirements = null;
            if (coordinated && node.Tools is { Count: > 0 } modelTools)
            {
                var requirements = new List<InferenceToolRequirement>(modelTools.Count);
                foreach (var tool in modelTools)
                {
                    if (!trustedToolSignatures.TryGetValue(tool, out var signature))
                        throw new FuwenZhinuAdmissionException(
                            $"Inference node '{node.StructuralPath}' has no trusted model-facing signature for tool '{tool.Name}@{tool.Version}'.");
                    try
                    {
                        var contract = ModelFacingToolContractBuilder.Build(tool, signature, plan.Schemas);
                        requirements.Add(new InferenceToolRequirement(tool, modelContract: contract));
                    }
                    catch (ArgumentException exception)
                    {
                        throw new FuwenZhinuAdmissionException(
                            $"Inference node '{node.StructuralPath}' cannot expose tool '{tool.Name}@{tool.Version}' to the model: {exception.Message}");
                    }
                }
                modelToolRequirements = requirements;
            }
            var requirement = new InferenceExecutionRequirement(
                requiresHardCompletionTokenLimit: requiresHardCompletionTokenLimit,
                profile: node.Profile,
                promptTemplate: promptTemplate,
                promptDigest: promptDigest,
                tools: node.Tools,
                hasContextInputs: node.ContextRequirements is { Count: > 0 },
                modality: null,
                toolRequirements: modelToolRequirements,
                limits: requiredLimits);
            // Only coordinated nodes are preflighted against the turn
            // executor; one-call nodes keep the one-call executor's manifest
            // or preflight hook even when a turn executor is configured.
            ExecutionFailure? failure;
            if (coordinated)
            {
                var turnReport = turnManifest!.PreflightTurnDetailed(requirement) ??
                    throw new FuwenZhinuAdmissionException("The configured turn executor returned no structured preflight report.");
                var advertisedManifest = turnManifest.TurnFeatureManifest ??
                    throw new FuwenZhinuAdmissionException("The configured turn executor returned no capability manifest.");
                // A custom preflight hook may add restrictions, but it cannot override
                // or contradict the immutable capabilities the executor advertises.
                failure = turnReport.Failure;
                if (requirement.RequiresHardCompletionTokenLimit && !advertisedManifest.SupportsHardCompletionTokenLimit)
                    failure ??= new ExecutionFailure(
                        ExecutionFailureKind.Admission,
                        ExecutionFailureCode.NotAdmitted,
                        "The adapter does not guarantee provider-side enforcement of the hard completion-token ceiling.");
            }
            else if (manifest is not null)
                failure = (manifest.PreflightDetailed(requirement) ?? throw new FuwenZhinuAdmissionException(
                    "The configured inference executor returned no structured preflight report.")).Failure;
            else
                failure = preflight!.Preflight(requirement);
            // Preserve the established failure vocabulary when a dual-
            // capability adapter can explain the same structured rejection
            // more specifically through its compatibility surface.
            if (!coordinated && failure is not null && manifest is not null && preflight is not null)
                failure = preflight.Preflight(requirement) ?? failure;
            if (failure is not null)
            {
                throw new FuwenZhinuAdmissionException(
                    $"Inference node '{node.StructuralPath}' failed executor preflight " +
                    $"[{failure.Code}]: {failure.Message}");
            }
        }
    }

    private static InferenceLimitSet ToInferenceLimitSet(InferenceProtocolLimits limits)
    {
        ArgumentNullException.ThrowIfNull(limits);
        var mapped = new List<InferenceLimit>();
        Add(mapped, InferenceLimitDimension.Turns, limits.MaxTurns);
        Add(mapped, InferenceLimitDimension.ModelCalls, limits.MaxModelCalls);
        Add(mapped, InferenceLimitDimension.ToolCalls, limits.MaxToolCalls);
        Add(mapped, InferenceLimitDimension.PromptTokens, limits.MaxPromptTokens);
        Add(mapped, InferenceLimitDimension.CompletionTokens, limits.MaxCompletionTokens);
        Add(mapped, InferenceLimitDimension.TotalTokens, limits.MaxTotalTokens);
        Add(mapped, InferenceLimitDimension.DurationMilliseconds, limits.MaxDurationMilliseconds);
        Add(mapped, InferenceLimitDimension.ToolArgumentBytes, limits.MaxToolArgumentBytes);
        Add(mapped, InferenceLimitDimension.ToolResultBytes, limits.MaxToolResultBytes);
        Add(mapped, InferenceLimitDimension.RetainedConversationBytes, limits.MaxRetainedConversationBytes);
        Add(mapped, InferenceLimitDimension.RetainedEvidenceBytes, limits.MaxRetainedEvidenceBytes);
        if (limits.Cost is not null)
            mapped.Add(new InferenceLimit(InferenceLimitDimension.CostMicrounits, limits.Cost.MaximumMicrounits));
        return new InferenceLimitSet(mapped);

        static void Add(List<InferenceLimit> target, InferenceLimitDimension dimension, long? maximum)
        {
            if (maximum is not null)
                target.Add(new InferenceLimit(dimension, maximum.Value));
        }
    }

    private static IEnumerable<WorkflowNode> EnumerateNodes(IEnumerable<WorkflowNode> nodes)
    {
        foreach (var node in nodes)
        {
            yield return node;
            var children = node switch
            {
                ConditionalNode conditional => conditional.Then.Concat(conditional.Else),
                FanOutNode fanOut => fanOut.Body,
                RepeatNode repeat => repeat.Body,
                _ => [],
            };
            foreach (var child in EnumerateNodes(children))
                yield return child;
        }
    }

    private static void VerifyDefinitionFingerprint(
        WorkflowAdmissionReceipt receipt,
        WorkflowDefinitionDocument definition)
    {
        if (!string.Equals(receipt.ExecutionFingerprint, definition.ExecutionFingerprint, StringComparison.Ordinal))
        {
            throw new FuwenZhinuAdmissionException(
                "The admission receipt execution fingerprint does not match the immutable definition.");
        }
    }

    private static void VerifyProviderRuntimeIdentity(
        WorkflowAdmissionReceipt receipt,
        IFuwenZhinuProviderRuntimeIdentity runtimeIdentity)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runtimeIdentity.CatalogueSnapshotRevision);
        ArgumentException.ThrowIfNullOrWhiteSpace(runtimeIdentity.ResolvedDescriptorSetFingerprint);

        if (!string.Equals(
                receipt.CatalogueSnapshotRevision,
                runtimeIdentity.CatalogueSnapshotRevision,
                StringComparison.Ordinal) ||
            !string.Equals(
                receipt.ResolvedDescriptorSetFingerprint,
                runtimeIdentity.ResolvedDescriptorSetFingerprint,
                StringComparison.Ordinal))
        {
            throw new FuwenZhinuAdmissionException(
                "The active provider runtime identity does not match the Fuwen admission receipt.");
        }
    }

    private static void VerifyStoredDefinition(
        WorkflowDefinitionDocument expected,
        WorkflowDefinitionDocument stored)
    {
        if (!string.Equals(expected.ExecutionFingerprint, stored.ExecutionFingerprint, StringComparison.Ordinal) ||
            !expected.CanonicalBytes.Span.SequenceEqual(stored.CanonicalBytes.Span))
        {
            throw new FuwenZhinuAdmissionException(
                "The immutable Fuwen definition loaded from storage differs from the admitted definition.");
        }
    }

}

internal sealed class FuwenZhinuSequentialWorkflow(
    WorkflowPlan plan,
    string fingerprint,
    FuwenZhinuExecutionPorts? executionPorts,
    IReadOnlyDictionary<DescriptorReference, CallableSignature> trustedToolSignatures,
    WorkflowGroupManifest? groups = null,
    string? groupedFingerprint = null)
    : IWorkflow<JsonElement, JsonElement>, IWorkflowFingerprint
{
    public string Fingerprint { get; } = groupedFingerprint ?? fingerprint;

    public Task<JsonElement> RunAsync(
        WorkflowContext context,
        JsonElement input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        if (executionPorts is null)
        {
            throw new FuwenZhinuAdapterException(
                "This registration is admission-only. Supply FuwenZhinuExecutionPorts to execute the admitted plan.");
        }

        return FuwenZhinuSequentialInterpreter.ExecuteAsync(
            plan,
            fingerprint,
            executionPorts,
            trustedToolSignatures,
            context,
            input,
            cancellationToken, groups);
    }
}
