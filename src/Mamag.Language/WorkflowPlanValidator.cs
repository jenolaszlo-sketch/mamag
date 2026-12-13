using System.Text.Json;
using System.Text;
using System.Xml;

namespace Mamag.Language;

/// <summary>Rejects malformed or unsupported executable-plan contracts.</summary>
public static class WorkflowPlanValidator
{
    /// <summary>Validates compatibility and the identity-critical plan invariants.</summary>
    public static void Validate(WorkflowPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ValidateCompatibility(plan);
        StructuralNodeIdentity.ValidateSegment(plan.Name);
        RequireText(plan.LanguageVersion, nameof(plan.LanguageVersion));
        RequireText(plan.CompilerSemanticVersion, nameof(plan.CompilerSemanticVersion));
        RequireText(plan.Revision, nameof(plan.Revision));
        RequireText(plan.RoutingPolicyRevision, nameof(plan.RoutingPolicyRevision));

        ValidateType(plan.InputType);
        ValidateType(plan.OutputType);
        ValidateSchemas(plan.Schemas);
        ValidateDescriptors(plan.CatalogueBindings);
        ValidateCapabilities(plan.CapabilityManifest);
        ValidatePrompts(plan);
        ValidateInferenceContracts(plan);
        var nodes = new Dictionary<string, NodeLocation>(StringComparer.Ordinal);
        ValidateNodes(
            plan.Name,
            plan.Nodes,
            plan.Name,
            new HashSet<string>(StringComparer.Ordinal),
            nodes,
            plan.UsesExpandedGroupScopes);
        foreach (var conditional in FlattenNodes(plan.Nodes).OfType<ConditionalNode>())
        {
            if (conditional.Merge is not null)
            {
                ValidateType(conditional.Merge.ResultType);
            }
        }
        ValidateCatalogueClosure(plan);

        ValidateExecutionOrder(plan, nodes);
    }

    /// <summary>
    /// Validates only the versioned serialization and identity contracts that
    /// this library can safely interpret. It does not semantically admit a plan.
    /// </summary>
    internal static void ValidateCompatibility(WorkflowPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var runScopedVersion = plan.IrVersion == FuwenContracts.RunScopedDynamicsIrVersion;
        if (plan.ExpandedGroupScopes && !runScopedVersion)
            throw new NotSupportedException("The expanded-group flag requires the run-scoped dynamics IR version.");
        var intentVersion = runScopedVersion || string.Equals(plan.IrVersion, FuwenContracts.ExecutionIntentIrVersion, StringComparison.Ordinal);
        var fallbackVersion = runScopedVersion || string.Equals(plan.IrVersion, FuwenContracts.InferenceFallbackIrVersion, StringComparison.Ordinal);
        var selectionVersion = plan.IrVersion == FuwenContracts.SelectionIrVersion;
        var groupVersion = plan.UsesExpandedGroupScopes;
        if (!string.Equals(plan.IrVersion, FuwenContracts.IrVersion, StringComparison.Ordinal) &&
            !fallbackVersion && !intentVersion && !groupVersion)
            throw new NotSupportedException(
                $"Unsupported {nameof(plan.IrVersion)} '{plan.IrVersion}'.");
        ArgumentNullException.ThrowIfNull(plan.Nodes);
        var selections = FlattenNodes(plan.Nodes).OfType<FanOutNode>().Where(node => node.Selection is not null).ToArray();
        if (selections.Length != 0 && !selectionVersion && !(runScopedVersion && groupVersion))
            throw new NotSupportedException("Explicit selection requires the selection IR version.");
        if ((selectionVersion || runScopedVersion && selections.Length != 0) && selections.Length != 1)
            throw new ArgumentException("Selection IR requires exactly one explicit selection fan-out.");
        if (!intentVersion && !groupVersion &&
            FlattenNodes(plan.Nodes).OfType<ActivityNode>().Any(static activity => activity.ExecutionIntent is not null))
            throw new NotSupportedException("Activity execution intent requires the execution-intent IR version.");
        if (!intentVersion && !fallbackVersion && !groupVersion &&
            FlattenNodes(plan.Nodes).OfType<InferenceNode>().Any(static inference => inference.FailureFallback is not null))
            throw new NotSupportedException("Inference fallbacks require the inference-fallback IR version.");

        RequireVersion(plan.CanonicalJsonVersion, FuwenContracts.CanonicalJsonVersion, nameof(plan.CanonicalJsonVersion));
        RequireVersion(plan.FingerprintVersion, FuwenContracts.ExecutionFingerprintVersion, nameof(plan.FingerprintVersion));
        RequireVersion(plan.CompilerSemanticVersion, FuwenContracts.CompilerSemanticVersion, nameof(plan.CompilerSemanticVersion));
        if (plan.ExecutionOrder is null)
            throw new ArgumentException(
                "The current IR requires an explicit execution order.",
                nameof(plan.ExecutionOrder));
        if (FlattenNodes(plan.Nodes).OfType<InferenceNode>().Any(static inference => inference.ContextSnapshots.Count != 0))
            throw new ArgumentException(
                "The current IR uses typed context requirements and does not accept context snapshots.",
                nameof(plan.Nodes));
        if (FlattenNodes(plan.Nodes).OfType<InferenceNode>().Any(static inference => inference.ContextRequirements is null))
            throw new ArgumentException(
                "The current IR requires a context-requirements collection on every inference node.",
                nameof(plan.Nodes));
    }

    private static IEnumerable<WorkflowNode> FlattenNodes(IEnumerable<WorkflowNode> nodes)
    {
        foreach (var node in nodes)
        {
            yield return node;
            if (node is ConditionalNode conditional)
            {
                foreach (var child in FlattenNodes(conditional.Then))
                    yield return child;
                foreach (var child in FlattenNodes(conditional.Else))
                    yield return child;
            }
            else if (node is FanOutNode fanOut)
            {
                foreach (var child in FlattenNodes(fanOut.Body))
                    yield return child;
            }
            else if (node is RepeatNode repeat)
            {
                foreach (var child in FlattenNodes(repeat.Body))
                    yield return child;
            }
        }
    }

    private static bool IsGroupScopedPath(string parentPath, string nodeName, string structuralPath)
    {
        if (!structuralPath.StartsWith(parentPath + "/", StringComparison.Ordinal) ||
            Encoding.UTF8.GetByteCount(structuralPath) > StructuralNodeIdentity.MaximumPathUtf8Bytes)
            return false;
        var suffix = structuralPath[(parentPath.Length + 1)..].Split('/');
        if (suffix.Length < 3 || suffix[^1] != nodeName || (suffix.Length - 1) % 2 != 0)
            return false;
        for (var index = 0; index < suffix.Length - 1; index += 2)
        {
            if (suffix[index] != "$group") return false;
            try { StructuralNodeIdentity.ValidateSegment(suffix[index + 1]); }
            catch (ArgumentException) { return false; }
        }
        return true;
    }

    private static void ValidateNodes(
        string parentPath,
        IEnumerable<WorkflowNode> nodes,
        string regionPath,
        ISet<string> paths,
        IDictionary<string, NodeLocation> locations,
        bool allowGroupScopes)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        foreach (var node in nodes)
        {
            ArgumentNullException.ThrowIfNull(node);
            StructuralNodeIdentity.ValidateSegment(node.Name);
            RequireText(node.StructuralPath, nameof(node.StructuralPath));
            var expectedPath = $"{parentPath}/{node.Name}";
            if (!string.Equals(node.StructuralPath, expectedPath, StringComparison.Ordinal) &&
                (!allowGroupScopes || !IsGroupScopedPath(parentPath, node.Name, node.StructuralPath)))
                throw new ArgumentException($"Node path '{node.StructuralPath}' must equal '{expectedPath}'.", nameof(nodes));
            if (allowGroupScopes && Encoding.UTF8.GetByteCount(node.StructuralPath) > StructuralNodeIdentity.MaximumPathUtf8Bytes)
                throw new ArgumentException($"Node path '{node.StructuralPath}' exceeds the structural path limit.", nameof(nodes));
            if (!paths.Add(node.StructuralPath))
                throw new ArgumentException($"Duplicate structural node path '{node.StructuralPath}'.", nameof(nodes));
            locations.Add(node.StructuralPath, new NodeLocation(node, regionPath));

            switch (node)
            {
                case ContextNode context:
                    RequireKind(context.Provider, DescriptorKind.ContextProvider);
                    ValidateArguments(context.Arguments);
                    ValidateType(context.OutputType);
                    break;
                case InferenceNode inference:
                    RequireKind(inference.Profile, DescriptorKind.InferenceProfile);
                    if (inference.PromptTemplate is not null)
                        RequireKind(inference.PromptTemplate, DescriptorKind.PromptTemplate);
                    ValidateArguments(inference.Arguments);
                    ValidateType(inference.OutputType);
                    ValidateContextRequirementsShape(inference.ContextRequirements);
                    ValidateInferenceFallbackShape(inference.FailureFallback);
                    if (inference.FailureFallback is not null && regionPath.Contains("/$body", StringComparison.Ordinal))
                        throw new ArgumentException("Inference fallbacks inside fan-out or repeat bodies require item-scoped durable failure evidence and are not supported.", nameof(nodes));
                    break;
                case ActivityNode activity:
                    RequireKind(activity.Activity, DescriptorKind.Activity);
                    ValidateArguments(activity.Arguments);
                    ValidateType(activity.OutputType);
                    break;
                case ConditionalNode conditional:
                    ValidateConditionShape(conditional.Condition);
                    ValidateNodes(
                        $"{conditional.StructuralPath}/$then",
                        conditional.Then,
                        $"{conditional.StructuralPath}/$then",
                        paths,
                        locations,
                        allowGroupScopes);
                    ValidateNodes(
                        $"{conditional.StructuralPath}/$else",
                        conditional.Else,
                        $"{conditional.StructuralPath}/$else",
                        paths,
                        locations,
                        allowGroupScopes);
                    break;
                case FanOutNode fanOut:
                    ValidateFanOutShape(fanOut);
                    ValidateNodes(
                        $"{fanOut.StructuralPath}/$body",
                        fanOut.Body,
                        $"{fanOut.StructuralPath}/$body",
                        paths,
                        locations,
                        allowGroupScopes);
                    break;
                case RepeatNode repeat:
                    if (repeat.MaxIterations <= 0 || repeat.MaxIterations > 1000)
                        throw new ArgumentOutOfRangeException(nameof(repeat.MaxIterations), "Repeat maximum iterations must be between 1 and 1000.");
                    ValidateType(repeat.StateType);
                    ValidateType(repeat.ResultType);
                    if (!TypesEquivalent(repeat.StateType, repeat.ResultType))
                        throw new ArgumentException("Repeat ResultType must equal StateType for a single-state loop.", nameof(repeat.ResultType));
                    ArgumentNullException.ThrowIfNull(repeat.InitialState);
                    ArgumentNullException.ThrowIfNull(repeat.ContinueWith);
                    ArgumentNullException.ThrowIfNull(repeat.BreakWhen);
                    ValidateConditionShape(repeat.BreakWhen);
                    ValidateNodes(
                        $"{repeat.StructuralPath}/$body",
                        repeat.Body,
                        $"{repeat.StructuralPath}/$body",
                        paths,
                        locations,
                        allowGroupScopes);
                    break;
                case CheckpointNode checkpoint:
                    ArgumentNullException.ThrowIfNull(checkpoint.Value);
                    ValidateType(checkpoint.OutputType);
                    break;
                case WaitNode wait:
                    RequireText(wait.SignalName, nameof(wait.SignalName));
                    ValidateType(wait.OutputType);
                    if (wait.TimeoutSeconds is <= 0)
                        throw new ArgumentOutOfRangeException(nameof(wait.TimeoutSeconds), "Wait timeout must be positive.");
                    break;
                case ReturnNode:
                    break;
                default:
                    throw new NotSupportedException($"Unsupported workflow node type '{node.GetType().Name}'.");
            }
        }
    }

    private static void ValidateConditionShape(ConditionExpression condition)
    {
        ArgumentNullException.ThrowIfNull(condition);
        ArgumentNullException.ThrowIfNull(condition.Left);
        if (!Enum.IsDefined(condition.Operator))
            throw new ArgumentOutOfRangeException(
                nameof(condition),
                condition.Operator,
                "Condition operator is not supported by this IR version.");

        var unary = condition.Operator is ConditionOperator.Not or ConditionOperator.Exists;
        if (unary && condition.Right is not null)
            throw new ArgumentException(
                $"Unary condition operator '{condition.Operator}' cannot have a right operand.",
                nameof(condition));
        if (!unary && condition.Right is null)
            throw new ArgumentException(
                $"Binary condition operator '{condition.Operator}' requires a right operand.",
                nameof(condition));
    }

    private static void ValidateExecutionOrder(
        WorkflowPlan plan,
        IReadOnlyDictionary<string, NodeLocation> locations)
    {
        var order = plan.ExecutionOrder!;
        ArgumentNullException.ThrowIfNull(order.Regions);
        ValidateExecutionOrderBounds(order);

        var expected = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        CollectExpectedRegions(plan.Name, plan.Nodes, expected);

        var seenRegions = new HashSet<string>(StringComparer.Ordinal);
        var phasesByRegion = new Dictionary<string, IReadOnlyDictionary<string, int>>(StringComparer.Ordinal);
        foreach (var region in order.Regions)
        {
            ArgumentNullException.ThrowIfNull(region);
            RequireText(region.RegionPath, nameof(region.RegionPath));
            if (!expected.TryGetValue(region.RegionPath, out var expectedPaths))
                throw new ArgumentException(
                    $"Execution region '{region.RegionPath}' is unknown or wrongly scoped.",
                    nameof(plan.ExecutionOrder));
            if (!seenRegions.Add(region.RegionPath))
                throw new ArgumentException(
                    $"Duplicate execution region '{region.RegionPath}'.",
                    nameof(plan.ExecutionOrder));

            ArgumentNullException.ThrowIfNull(region.Phases);
            var scheduled = new HashSet<string>(StringComparer.Ordinal);
            var phaseByPath = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var phaseIndex = 0; phaseIndex < region.Phases.Count; phaseIndex++)
            {
                var phase = region.Phases[phaseIndex];
                ArgumentNullException.ThrowIfNull(phase);
                ArgumentNullException.ThrowIfNull(phase.NodePaths);
                if (phase.NodePaths.Count == 0)
                    throw new ArgumentException(
                        $"Execution region '{region.RegionPath}' contains an empty phase.",
                        nameof(plan.ExecutionOrder));

                foreach (var nodePath in phase.NodePaths)
                {
                    RequireText(nodePath, nameof(nodePath));
                    if (!locations.TryGetValue(nodePath, out var location))
                        throw new ArgumentException(
                            $"Execution phase in region '{region.RegionPath}' contains unknown node path '{nodePath}'.",
                            nameof(plan.ExecutionOrder));
                    if (!string.Equals(location.RegionPath, region.RegionPath, StringComparison.Ordinal))
                        throw new ArgumentException(
                            $"Node path '{nodePath}' is wrongly scoped to execution region '{region.RegionPath}'.",
                            nameof(plan.ExecutionOrder));
                    if (!scheduled.Add(nodePath))
                        throw new ArgumentException(
                            $"Node path '{nodePath}' appears more than once in execution region '{region.RegionPath}'.",
                            nameof(plan.ExecutionOrder));
                    phaseByPath.Add(nodePath, phaseIndex);
                }
            }

            var missing = expectedPaths.FirstOrDefault(path => !scheduled.Contains(path));
            if (missing is not null)
                throw new ArgumentException(
                    $"Execution order is missing node path '{missing}' from region '{region.RegionPath}'.",
                    nameof(plan.ExecutionOrder));
            phasesByRegion.Add(region.RegionPath, phaseByPath);
        }

        var missingRegion = expected.Keys.FirstOrDefault(path => !seenRegions.Contains(path));
        if (missingRegion is not null)
            throw new ArgumentException(
                $"Execution order is missing region '{missingRegion}'.",
                nameof(plan.ExecutionOrder));

        ValidateRootReturn(plan, locations, phasesByRegion);
        ValidateBindings(plan, locations, phasesByRegion);
    }

    private static void ValidateExecutionOrderBounds(WorkflowExecutionOrder order)
    {
        if (order.Regions.Count > WorkflowPlanSnapshotLimits.MaximumExecutionRegions)
            throw new ArgumentException(
                "Execution order region count exceeds the bounded limit.",
                nameof(order));

        long phaseCount = 0;
        long entryCount = 0;
        foreach (var region in order.Regions)
        {
            ArgumentNullException.ThrowIfNull(region);
            ArgumentNullException.ThrowIfNull(region.Phases);
            if (region.Phases.Count > WorkflowPlanSnapshotLimits.MaximumExecutionPhases)
                throw new ArgumentException(
                    "Execution order phase count exceeds the bounded limit.",
                    nameof(order));
            phaseCount += region.Phases.Count;
            foreach (var phase in region.Phases)
            {
                ArgumentNullException.ThrowIfNull(phase);
                ArgumentNullException.ThrowIfNull(phase.NodePaths);
                if (phase.NodePaths.Count > WorkflowPlanSnapshotLimits.MaximumExecutionEntries)
                    throw new ArgumentException(
                        "Execution order entry count exceeds the bounded limit.",
                        nameof(order));
                entryCount += phase.NodePaths.Count;
            }
        }

        if (phaseCount > WorkflowPlanSnapshotLimits.MaximumExecutionPhases)
            throw new ArgumentException(
                "Aggregate execution order phase count exceeds the bounded limit.",
                nameof(order));
        if (entryCount > WorkflowPlanSnapshotLimits.MaximumExecutionEntries)
            throw new ArgumentException(
                "Aggregate execution order entry count exceeds the bounded limit.",
                nameof(order));
    }

    private static void CollectExpectedRegions(
        string regionPath,
        IEnumerable<WorkflowNode> nodes,
        IDictionary<string, HashSet<string>> expected)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        if (!expected.TryGetValue(regionPath, out var paths))
        {
            paths = new HashSet<string>(StringComparer.Ordinal);
            expected.Add(regionPath, paths);
        }

        foreach (var node in nodes)
        {
            ArgumentNullException.ThrowIfNull(node);
            paths.Add(node.StructuralPath);
            if (node is not ConditionalNode conditional)
            {
                if (node is FanOutNode fanOut)
                    CollectExpectedRegions($"{fanOut.StructuralPath}/$body", fanOut.Body, expected);
                else if (node is RepeatNode repeat)
                    CollectExpectedRegions($"{repeat.StructuralPath}/$body", repeat.Body, expected);
                continue;
            }

            CollectExpectedRegions($"{conditional.StructuralPath}/$then", conditional.Then, expected);
            CollectExpectedRegions($"{conditional.StructuralPath}/$else", conditional.Else, expected);
        }
    }

    private static void ValidateRootReturn(
        WorkflowPlan plan,
        IReadOnlyDictionary<string, NodeLocation> locations,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, int>> phasesByRegion)
    {
        var rootReturns = locations.Values
            .Where(location => string.Equals(location.RegionPath, plan.Name, StringComparison.Ordinal))
            .Where(location => location.Node is ReturnNode)
            .ToArray();
        if (rootReturns.Length != 1)
            throw new ArgumentException(
                $"The current IR requires exactly one root return node; found {rootReturns.Length}.",
                nameof(plan.Nodes));

        var branchReturn = locations.Values
            .FirstOrDefault(location => !string.Equals(location.RegionPath, plan.Name, StringComparison.Ordinal) && location.Node is ReturnNode);
        if (branchReturn is not null)
            throw new ArgumentException(
                $"Branch-local return node '{branchReturn.Node.StructuralPath}' is not supported.",
                nameof(plan.Nodes));

        if (!phasesByRegion.TryGetValue(plan.Name, out var rootPhases) || rootPhases.Count == 0)
            throw new ArgumentException("The current IR requires a non-empty root execution order.", nameof(plan.ExecutionOrder));

        var rootReturnPath = rootReturns[0].Node.StructuralPath;
        var finalPhase = rootPhases
            .Where(pair => pair.Value == rootPhases.Values.Max())
            .Select(pair => pair.Key)
            .ToArray();
        if (finalPhase.Length != 1 || !string.Equals(finalPhase[0], rootReturnPath, StringComparison.Ordinal))
            throw new ArgumentException(
                "The root return node must be the sole member of the final root execution phase.",
                nameof(plan.ExecutionOrder));
    }

    private static void ValidateBindings(
        WorkflowPlan plan,
        IReadOnlyDictionary<string, NodeLocation> locations,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, int>> phasesByRegion)
    {
        foreach (var location in locations.Values)
        {
            switch (location.Node)
            {
                case ContextNode context:
                    ValidateArgumentsForExecution(context.Arguments, location, locations, phasesByRegion);
                    break;
                case InferenceNode inference:
                    ValidateArgumentsForExecution(inference.Arguments, location, locations, phasesByRegion);
                    ValidateContextRequirements(inference, location, locations, phasesByRegion);
                    break;
                case ActivityNode activity:
                    ValidateArgumentsForExecution(activity.Arguments, location, locations, phasesByRegion);
                    break;
                case ConditionalNode conditional:
                    ValidateBindingForExecution(conditional.Condition.Left, location, locations, phasesByRegion);
                    if (conditional.Condition.Right is not null)
                        ValidateBindingForExecution(conditional.Condition.Right, location, locations, phasesByRegion);
                    break;
                case CheckpointNode checkpoint:
                    ValidateBindingForExecution(checkpoint.Value, location, locations, phasesByRegion);
                    break;
                case WaitNode:
                    break;
                case ReturnNode @return:
                    ValidateBindingForExecution(@return.Value, location, locations, phasesByRegion);
                    ValidateReturnValue(plan, @return, locations);
                    break;
                case FanOutNode fanOut:
                    ValidateBindingForExecution(fanOut.Source, location, locations, phasesByRegion);
                    if (fanOut.Selection is { } selection)
                    {
                        if (selection.MaximumEpochs is < 1 or > 1024)
                            throw new ArgumentOutOfRangeException(nameof(selection.MaximumEpochs));
                        foreach (var binding in new[] { selection.Epoch, selection.ReplacesEpoch })
                        {
                            ValidateBindingForExecution(binding, location, locations, phasesByRegion);
                            if (ResolveBindingType(binding, plan, locations, location.RegionPath) is not PrimitiveType { Primitive: FuwenPrimitiveKind.Integer })
                                throw new ArgumentException("Selection epochs must have integer type.");
                        }
                    }
                    ValidateFanOutKeyBinding(fanOut.Key);
                    ValidateFanOutBinding(fanOut.Yield, new NodeLocation(fanOut, $"{fanOut.StructuralPath}/$body"), locations, phasesByRegion);
                    ValidateFanOutTypes(plan, fanOut, locations);
                    break;
            }
        }
    }

    private static void ValidateInferenceFallbackShape(InferenceFailureFallback? fallback)
    {
        if (fallback is null)
            return;
        if (fallback.Codes is null || fallback.Codes.Count is < 1 or > 16 ||
            fallback.Codes.Distinct().Count() != fallback.Codes.Count ||
            fallback.Codes.Any(static code => !InferenceFailureFallback.IsSupportedCode(code)))
            throw new ArgumentException("An inference fallback must select distinct supported failure codes.", nameof(fallback));
        if (!IsStaticFallbackValue(fallback.Value))
            throw new ArgumentException("An inference fallback must be a static literal, list, or object value.", nameof(fallback));
        if (CanonicalJson.Serialize(fallback.Value).Length > InferenceFailureFallback.MaximumValueUtf8Bytes)
            throw new ArgumentException("An inference fallback exceeds its static byte bound.", nameof(fallback));
    }

    private static bool IsStaticFallbackValue(Binding? value) => value switch
    {
        LiteralBinding literal => literal.Value.ValueKind != System.Text.Json.JsonValueKind.Undefined,
        ListBinding list => list.Items is not null && list.Items.All(IsStaticFallbackValue),
        ObjectBinding obj => obj.Properties is not null && obj.Properties.Values.All(IsStaticFallbackValue),
        _ => false,
    };

    private static void ValidateContextRequirementsShape(IReadOnlyList<ContextRequirement>? requirements)
    {
        if (requirements is null)
            return;
        if (requirements.Count > WorkflowPlanSnapshotLimits.MaximumExecutionEntries)
            throw new ArgumentException("Context requirement count exceeds the bounded limit.", nameof(requirements));
        var names = new HashSet<string>(StringComparer.Ordinal);
        var sources = new HashSet<string>(StringComparer.Ordinal);
        foreach (var requirement in requirements)
        {
            ArgumentNullException.ThrowIfNull(requirement);
            StructuralNodeIdentity.ValidateSegment(requirement.Name);
            if (!names.Add(requirement.Name))
                throw new ArgumentException($"Duplicate context requirement '{requirement.Name}'.", nameof(requirements));
            ArgumentNullException.ThrowIfNull(requirement.Source);
            RequireText(requirement.Source.NodePath, nameof(requirement.Source.NodePath));
            if (requirement.Source.Projection.Count != 0)
                throw new ArgumentException($"Context requirement '{requirement.Name}' must use a direct, unprojected context output.", nameof(requirements));
            if (!sources.Add(requirement.Source.NodePath))
                throw new ArgumentException($"Context requirement source '{requirement.Source.NodePath}' is repeated.", nameof(requirements));
            ValidateType(requirement.ExpectedType);
        }
    }

    private static void ValidateContextRequirements(
        InferenceNode inference,
        NodeLocation consumer,
        IReadOnlyDictionary<string, NodeLocation> locations,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, int>> phasesByRegion)
    {
        foreach (var requirement in inference.ContextRequirements ?? [])
        {
            var source = requirement.Source;
            if (!locations.TryGetValue(source.NodePath, out var sourceLocation) || sourceLocation.Node is not ContextNode context)
                throw new ArgumentException($"Context requirement '{requirement.Name}' must reference a ContextNode.", nameof(inference.ContextRequirements));
            if (!TypesEquivalent(context.OutputType, requirement.ExpectedType))
                throw new ArgumentException($"Context requirement '{requirement.Name}' expects '{DescribeType(requirement.ExpectedType)}', but source '{source.NodePath}' produces '{DescribeType(context.OutputType)}'.", nameof(inference.ContextRequirements));
            ValidateNodeOutputBinding(source, consumer, locations, phasesByRegion);
        }
    }

    private static void ValidateArgumentsForExecution(
        IReadOnlyList<ArgumentBinding> arguments,
        NodeLocation consumer,
        IReadOnlyDictionary<string, NodeLocation> locations,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, int>> phasesByRegion)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        foreach (var argument in arguments)
        {
            ArgumentNullException.ThrowIfNull(argument);
            ValidateBindingForExecution(argument.Value, consumer, locations, phasesByRegion);
        }
    }

    private static void ValidateBindingForExecution(
        Binding binding,
        NodeLocation consumer,
        IReadOnlyDictionary<string, NodeLocation> locations,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, int>> phasesByRegion)
    {
        ArgumentNullException.ThrowIfNull(binding);
        switch (binding)
        {
            case InputBinding input:
                ValidateProjection(input.Projection);
                break;
            case NodeOutputBinding output:
                ValidateNodeOutputBinding(output, consumer, locations, phasesByRegion);
                break;
            case LiteralBinding:
                break;
            case ListBinding list:
                ArgumentNullException.ThrowIfNull(list.Items);
                foreach (var item in list.Items)
                    ValidateBindingForExecution(item, consumer, locations, phasesByRegion);
                break;
            case ObjectBinding @object:
                ArgumentNullException.ThrowIfNull(@object.Properties);
                foreach (var property in @object.Properties)
                    ValidateBindingForExecution(property.Value, consumer, locations, phasesByRegion);
                break;
            case FanOutItemValueBinding item:
                ValidateProjection(item.Projection);
                if (!consumer.RegionPath.Contains("/$body", StringComparison.Ordinal))
                    throw new ArgumentException("Fan-out item binding is only valid inside its closed body region.", nameof(binding));
                break;
            case LoopStateBinding loop:
                ValidateProjection(loop.Projection);
                if (!consumer.RegionPath.Contains("/$body", StringComparison.Ordinal))
                    throw new ArgumentException("Loop state binding is only valid inside its closed repeat body region.", nameof(binding));
                break;
            case LoopIterationBinding iter:
                ValidateProjection(iter.Projection);
                if (!consumer.RegionPath.Contains("/$body", StringComparison.Ordinal))
                    throw new ArgumentException("Loop iteration binding is only valid inside its closed repeat body region.", nameof(binding));
                break;
            default:
                throw new NotSupportedException($"Unsupported binding type '{binding.GetType().Name}'.");
        }
    }

    private static void ValidateFanOutBinding(
        Binding binding,
        NodeLocation consumer,
        IReadOnlyDictionary<string, NodeLocation> locations,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, int>> phasesByRegion)
    {
        switch (binding)
        {
            case FanOutItemValueBinding item:
                ValidateProjection(item.Projection);
                break;
            case NodeOutputBinding output:
                ValidateProjection(output.Projection);
                if (!locations.TryGetValue(output.NodePath, out var source) ||
                    !string.Equals(source.RegionPath, consumer.RegionPath, StringComparison.Ordinal) ||
                    source.Node is ReturnNode or ConditionalNode)
                    throw new ArgumentException("A fan-out yield may reference only an earlier body output within its closed body region.", nameof(binding));
                break;
            case ListBinding list:
                foreach (var item in list.Items)
                    ValidateFanOutBinding(item, consumer, locations, phasesByRegion);
                break;
            case ObjectBinding @object:
                foreach (var item in @object.Properties.Values)
                    ValidateFanOutBinding(item, consumer, locations, phasesByRegion);
                break;
            default:
                ValidateBindingForExecution(binding, consumer, locations, phasesByRegion);
                break;
        }
    }

    private static void ValidateFanOutKeyBinding(Binding binding)
    {
        if (binding is not FanOutItemValueBinding item)
            throw new ArgumentException(
                "A fan-out key must be a projection of the current item so it can be validated before child work starts.",
                nameof(binding));
        ValidateProjection(item.Projection);
    }

    private static void ValidateFanOutShape(FanOutNode fanOut)
    {
        ArgumentNullException.ThrowIfNull(fanOut.Source);
        ArgumentNullException.ThrowIfNull(fanOut.Item);
        ArgumentNullException.ThrowIfNull(fanOut.Item.Type);
        ArgumentNullException.ThrowIfNull(fanOut.Key);
        ArgumentNullException.ThrowIfNull(fanOut.Body);
        ArgumentNullException.ThrowIfNull(fanOut.Yield);
        ArgumentNullException.ThrowIfNull(fanOut.ResultType);
        StructuralNodeIdentity.ValidateSegment(fanOut.Item.Name);
        if (fanOut.MaximumItems <= 0 || fanOut.MaximumItems > WorkflowPlanSnapshotLimits.MaximumCollectionCount)
            throw new ArgumentOutOfRangeException(nameof(fanOut.MaximumItems), "Fan-out maximum item count must be positive and bounded.");
        if (fanOut.MaximumConcurrency <= 0 || fanOut.MaximumConcurrency > WorkflowPlanSnapshotLimits.MaximumCollectionCount)
            throw new ArgumentOutOfRangeException(nameof(fanOut.MaximumConcurrency), "Fan-out maximum concurrency must be positive and bounded.");
        ValidateType(fanOut.Item.Type);
        ValidateType(fanOut.ResultType);
        if (fanOut.ResultType is not ListType)
            throw new ArgumentException("A keyed fan-out result must be a bounded list type.", nameof(fanOut.ResultType));
    }

    private static void ValidateFanOutTypes(
        WorkflowPlan plan,
        FanOutNode fanOut,
        IReadOnlyDictionary<string, NodeLocation> locations)
    {
        var sourceType = ResolveBindingType(fanOut.Source, plan, locations, fanOut.StructuralPath);
        if (sourceType is not ListType sourceList ||
            !TypesEquivalent(sourceList.ItemType, fanOut.Item.Type) ||
            sourceList.MaxItems > fanOut.MaximumItems)
            throw new ArgumentException(
                $"Fan-out source for '{fanOut.StructuralPath}' must be a bounded list of the declared item type within the region maximum.",
                nameof(fanOut.Source));

        var keyType = ResolveBindingType(
            fanOut.Key,
            plan,
            locations,
            $"{fanOut.StructuralPath}/$body",
            fanOut.Item.Type);
        if (!IsFanOutKeyType(keyType, plan.Schemas))
            throw new ArgumentException(
                $"Fan-out key for '{fanOut.StructuralPath}' must be a non-null string, signed integer, or nominal enum value.",
                nameof(fanOut.Key));

        var yieldType = ResolveBindingType(fanOut.Yield, plan, locations, $"{fanOut.StructuralPath}/$body", fanOut.Item.Type);
        if (fanOut.ResultType is not ListType result ||
            result.MaxItems < sourceList.MaxItems ||
            yieldType is null ||
            !TypesEquivalent(result.ItemType, yieldType))
            throw new ArgumentException(
                $"Fan-out yield for '{fanOut.StructuralPath}' must exactly match its declared result item type and the result bound must contain every possible source item.",
                nameof(fanOut.Yield));
    }

    private static bool IsFanOutKeyType(FuwenType? type, IReadOnlyList<ResolvedSchemaDefinition> schemas) =>
        type is PrimitiveType { Primitive: FuwenPrimitiveKind.String or FuwenPrimitiveKind.Integer } ||
        type is NamedTypeReference named && schemas.Any(
            schema => schema is EnumSchemaDefinition && Equals(schema.Descriptor, named.Schema));

    private static FuwenType? ResolveBindingType(
        Binding binding,
        WorkflowPlan plan,
        IReadOnlyDictionary<string, NodeLocation> locations,
        string regionPath,
        FuwenType? fanOutItemType = null)
    {
        return binding switch
        {
            InputBinding input => ResolveProjectionType(plan.InputType, input.Projection, plan.Schemas),
            FanOutItemValueBinding item => fanOutItemType is null ? null : ResolveProjectionType(fanOutItemType, item.Projection, plan.Schemas),
            NodeOutputBinding output when locations.TryGetValue(output.NodePath, out var source) =>
                ResolveProjectionType(GetNodeOutputType(source.Node), output.Projection, plan.Schemas),
            LiteralBinding literal => literal.Value.ValueKind switch
            {
                JsonValueKind.String => new PrimitiveType(FuwenPrimitiveKind.String),
                JsonValueKind.True or JsonValueKind.False => new PrimitiveType(FuwenPrimitiveKind.Boolean),
                JsonValueKind.Number when literal.Value.TryGetInt64(out _) => new PrimitiveType(FuwenPrimitiveKind.Integer),
                JsonValueKind.Number => new PrimitiveType(FuwenPrimitiveKind.Number),
                _ => new PrimitiveType(FuwenPrimitiveKind.Json),
            },
            ListBinding list when list.Items.Count == 0 => null,
            _ => null,
        };
    }

    private static void ValidateNodeOutputBinding(
        NodeOutputBinding output,
        NodeLocation consumer,
        IReadOnlyDictionary<string, NodeLocation> locations,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, int>> phasesByRegion)
    {
        ArgumentNullException.ThrowIfNull(output);
        RequireText(output.NodePath, nameof(output.NodePath));
        ValidateProjection(output.Projection);
        if (!locations.TryGetValue(output.NodePath, out var source))
            throw new ArgumentException(
                $"Node output binding references unknown node path '{output.NodePath}'.",
                nameof(output));
        if (source.Node is ReturnNode || (source.Node is ConditionalNode cond && cond.Merge is null))
            throw new ArgumentException(
                $"Node '{output.NodePath}' cannot be used as an output source.",
                nameof(output));
        if (!string.Equals(source.RegionPath, consumer.RegionPath, StringComparison.Ordinal))
            throw new ArgumentException(
                $"Node output binding from '{output.NodePath}' crosses execution regions '{source.RegionPath}' and '{consumer.RegionPath}'.",
                nameof(output));

        var sourcePhase = phasesByRegion[source.RegionPath][source.Node.StructuralPath];
        var consumerPhase = phasesByRegion[consumer.RegionPath][consumer.Node.StructuralPath];
        if (sourcePhase >= consumerPhase)
            throw new ArgumentException(
                $"Node output binding from '{output.NodePath}' must refer to an earlier execution phase than '{consumer.Node.StructuralPath}'.",
                nameof(output));
    }

    private static void ValidateProjection(IReadOnlyList<string> projection)
    {
        ArgumentNullException.ThrowIfNull(projection);
        foreach (var segment in projection)
            StructuralNodeIdentity.ValidateSegment(segment);
    }

    private static void ValidateReturnValue(
        WorkflowPlan plan,
        ReturnNode returnNode,
        IReadOnlyDictionary<string, NodeLocation> locations)
    {
        if (returnNode.Value is LiteralBinding literal)
        {
            if (!LiteralMatchesType(literal.Value, plan.OutputType, plan.Schemas))
                throw new ArgumentException(
                    $"Return node '{returnNode.StructuralPath}' has a literal value incompatible with the declared output type.",
                    nameof(returnNode.Value));
            return;
        }

        if (returnNode.Value is not InputBinding and not NodeOutputBinding)
            throw new ArgumentException(
                $"The current IR does not support return binding shape '{returnNode.Value.GetType().Name}'; use an input or node-output binding.",
                nameof(returnNode.Value));

        var actualType = returnNode.Value switch
        {
            InputBinding input => ResolveProjectionType(plan.InputType, input.Projection, plan.Schemas),
            NodeOutputBinding output when locations.TryGetValue(output.NodePath, out var source) =>
                ResolveProjectionType(GetNodeOutputType(source.Node), output.Projection, plan.Schemas),
            _ => null,
        };
        if (actualType is null)
            throw new ArgumentException(
                $"The current IR cannot resolve the return binding shape for '{returnNode.StructuralPath}'.",
                nameof(returnNode.Value));
        if (!TypesEquivalent(actualType, plan.OutputType))
            throw new ArgumentException(
                $"Return node '{returnNode.StructuralPath}' produces '{DescribeType(actualType)}', but the declared output type is '{DescribeType(plan.OutputType)}'.",
                nameof(returnNode.Value));
    }

    private static FuwenType? GetNodeOutputType(WorkflowNode node) => node switch
    {
        ContextNode context => context.OutputType,
        InferenceNode inference => inference.OutputType,
        ActivityNode activity => activity.OutputType,
        FanOutNode fanOut => fanOut.ResultType,
        ConditionalNode cond => cond.Merge?.ResultType,
        RepeatNode repeat => repeat.ResultType,
        CheckpointNode checkpoint => checkpoint.OutputType,
        WaitNode wait => wait.OutputType,
        _ => null,
    };

    private static FuwenType? ResolveProjectionType(
        FuwenType? type,
        IReadOnlyList<string> projection,
        IReadOnlyList<ResolvedSchemaDefinition> schemas)
    {
        if (type is null)
            return null;
        ValidateProjection(projection);
        foreach (var segment in projection)
        {
            if (type is not NamedTypeReference named)
                return null;
            var definition = schemas.FirstOrDefault(schema => schema.Descriptor == named.Schema);
            if (definition is not ObjectSchemaDefinition @object)
                return null;
            var field = @object.Fields.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, segment, StringComparison.Ordinal));
            if (field is null)
                return null;
            type = field.Type;
        }
        return type;
    }

    private static bool LiteralMatchesType(
        JsonElement value,
        FuwenType type,
        IReadOnlyList<ResolvedSchemaDefinition> schemas)
    {
        if (value.ValueKind is JsonValueKind.Undefined)
            return false;
        if (type is OptionalType optional)
            return value.ValueKind is JsonValueKind.Null || LiteralMatchesType(value, optional.ValueType, schemas);
        if (type is PrimitiveType primitive)
        {
            return primitive.Primitive switch
            {
                FuwenPrimitiveKind.String => value.ValueKind is JsonValueKind.String,
                FuwenPrimitiveKind.Boolean => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                FuwenPrimitiveKind.Integer => value.ValueKind is JsonValueKind.Number && value.TryGetInt64(out _),
                FuwenPrimitiveKind.Number => value.ValueKind is JsonValueKind.Number,
                FuwenPrimitiveKind.Duration => value.ValueKind is JsonValueKind.String && IsDuration(value),
                FuwenPrimitiveKind.Json => true,
                _ => false,
            };
        }
        if (type is NamedTypeReference named &&
            schemas.FirstOrDefault(schema => schema.Descriptor == named.Schema) is EnumSchemaDefinition @enum)
        {
            return value.ValueKind is JsonValueKind.String &&
                @enum.Members.Any(member => string.Equals(member.Value, value.GetString(), StringComparison.Ordinal));
        }

        return false;
    }

    private static bool IsDuration(JsonElement value)
    {
        try
        {
            _ = XmlConvert.ToTimeSpan(value.GetString()!);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static bool TypesEquivalent(FuwenType left, FuwenType right)
    {
        return (left, right) switch
        {
            (PrimitiveType first, PrimitiveType second) => first.Primitive == second.Primitive,
            (NamedTypeReference first, NamedTypeReference second) => first.Schema == second.Schema,
            (OptionalType first, OptionalType second) => TypesEquivalent(first.ValueType, second.ValueType),
            (ListType first, ListType second) => first.MaxItems == second.MaxItems && TypesEquivalent(first.ItemType, second.ItemType),
            (ArtifactType first, ArtifactType second) => first.ArtifactDescriptor == second.ArtifactDescriptor,
            _ => false,
        };
    }

    private static string DescribeType(FuwenType type) => type switch
    {
        PrimitiveType primitive => primitive.Primitive.ToString(),
        NamedTypeReference named => $"{named.Schema.Kind}:{named.Schema.Name}@{named.Schema.Version}",
        OptionalType optional => $"optional<{DescribeType(optional.ValueType)}>",
        ListType list => $"list<{DescribeType(list.ItemType)}>",
        ArtifactType artifact => $"artifact<{artifact.ArtifactDescriptor.Name}@{artifact.ArtifactDescriptor.Version}>",
        _ => type.GetType().Name,
    };

    private static void ValidateCatalogueClosure(WorkflowPlan plan)
    {
        var bindings = plan.CatalogueBindings.ToHashSet();
        var referenced = new HashSet<DescriptorReference>();
        CollectTypeDescriptors(plan.InputType, referenced);
        CollectTypeDescriptors(plan.OutputType, referenced);
        CollectNodeDescriptors(plan.Nodes, referenced);
        foreach (var schema in plan.Schemas)
        {
            referenced.Add(schema.Descriptor);
            if (schema is ObjectSchemaDefinition @object)
                foreach (var field in @object.Fields)
                    CollectTypeDescriptors(field.Type, referenced);
        }
        var missing = referenced.FirstOrDefault(reference => !bindings.Contains(reference));
        if (missing is not null)
            throw new ArgumentException(
                $"Resolved descriptor '{missing.Kind}:{missing.Name}@{missing.Version}' is absent or differs from the catalogue binding.",
                nameof(plan));

        var definitions = plan.Schemas.Select(schema => schema.Descriptor).ToHashSet();
        var undefined = referenced.FirstOrDefault(reference => reference.Kind == DescriptorKind.Schema && !definitions.Contains(reference));
        if (undefined is not null)
            throw new ArgumentException(
                $"Schema '{undefined.Name}@{undefined.Version}' is referenced but has no resolved definition.",
                nameof(plan));
    }

    private static void ValidateSchemas(IReadOnlyList<ResolvedSchemaDefinition> schemas)
    {
        ArgumentNullException.ThrowIfNull(schemas);
        if (schemas.Count > WorkflowPlanSnapshotLimits.MaximumCollectionCount)
            throw new ArgumentException("schemas collection count exceeds the bounded limit", nameof(schemas));

        var descriptors = new HashSet<DescriptorReference>();
        foreach (var schema in schemas)
        {
            ArgumentNullException.ThrowIfNull(schema);
            RequireKind(schema.Descriptor, DescriptorKind.Schema);
            if (!descriptors.Add(schema.Descriptor))
                throw new ArgumentException($"Duplicate resolved schema '{schema.Descriptor.Name}@{schema.Descriptor.Version}'.", nameof(schemas));

            switch (schema)
            {
                case ObjectSchemaDefinition @object:
                    ArgumentNullException.ThrowIfNull(@object.Fields);
                    if (@object.Fields.Count > WorkflowPlanSnapshotLimits.MaximumCollectionCount)
                        throw new ArgumentException("schema fields collection count exceeds the bounded limit", nameof(schemas));
                    var duplicateField = @object.Fields
                        .GroupBy(field => field.Name, StringComparer.Ordinal)
                        .FirstOrDefault(group => group.Count() > 1);
                    if (duplicateField is not null)
                        throw new ArgumentException($"Duplicate field '{duplicateField.Key}' in schema '{@object.Descriptor.Name}'.", nameof(schemas));
                    foreach (var field in @object.Fields)
                    {
                        ArgumentNullException.ThrowIfNull(field);
                        StructuralNodeIdentity.ValidateSegment(field.Name);
                        ValidateType(field.Type);
                    }
                    break;
                case EnumSchemaDefinition @enum:
                    ArgumentNullException.ThrowIfNull(@enum.Members);
                    if (@enum.Members.Count > WorkflowPlanSnapshotLimits.MaximumCollectionCount)
                        throw new ArgumentException("enum members collection count exceeds the bounded limit", nameof(schemas));
                    if (@enum.Members.Count == 0)
                        throw new ArgumentException($"Enum schema '{@enum.Descriptor.Name}' must declare at least one member.", nameof(schemas));
                    var names = new HashSet<string>(StringComparer.Ordinal);
                    var values = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var member in @enum.Members)
                    {
                        ArgumentNullException.ThrowIfNull(member);
                        StructuralNodeIdentity.ValidateSegment(member.Name);
                        RequireText(member.Value, nameof(member.Value));
                        if (!names.Add(member.Name) || !values.Add(member.Value))
                            throw new ArgumentException($"Enum schema '{@enum.Descriptor.Name}' has duplicate names or values.", nameof(schemas));
                    }
                    break;
                default:
                    throw new NotSupportedException($"Unsupported schema definition type '{schema.GetType().Name}'.");
            }
        }

        ValidateSchemaReferenceGraph(schemas);
    }

    private static void ValidateSchemaReferenceGraph(IReadOnlyList<ResolvedSchemaDefinition> schemas)
    {
        var definitions = schemas.ToDictionary(schema => schema.Descriptor);
        var visited = new HashSet<DescriptorReference>();
        var active = new HashSet<DescriptorReference>();
        var stack = new List<DescriptorReference>();

        // Stable root and field ordering keeps malformed-graph diagnostics
        // deterministic even when source/catalogue enumeration differs.
        foreach (var descriptor in definitions.Keys.OrderBy(DescribeDescriptor, StringComparer.Ordinal))
            VisitSchema(descriptor, definitions, visited, active, stack, 0);
    }

    private static void VisitSchema(
        DescriptorReference descriptor,
        IReadOnlyDictionary<DescriptorReference, ResolvedSchemaDefinition> definitions,
        ISet<DescriptorReference> visited,
        ISet<DescriptorReference> active,
        IList<DescriptorReference> stack,
        int depth)
    {
        if (visited.Contains(descriptor))
            return;
        if (depth >= WorkflowPlanSnapshotLimits.MaximumNestingDepth)
            throw new ArgumentException("schema reference depth exceeds the bounded limit");
        if (!active.Add(descriptor))
        {
            var cycleStart = 0;
            while (cycleStart < stack.Count && stack[cycleStart] != descriptor)
                cycleStart++;
            var cycle = stack.Skip(cycleStart).Append(descriptor).Select(DescribeDescriptor);
            var cycleText = string.Join(" -> ", cycle);
            const int maximumDiagnosticText = 1024;
            if (cycleText.Length > maximumDiagnosticText)
                cycleText = cycleText[..(maximumDiagnosticText - 3)] + "...";
            throw new ArgumentException($"Recursive schema reference is not supported: {cycleText}.");
        }

        stack.Add(descriptor);
        try
        {
            if (definitions.TryGetValue(descriptor, out var schema) && schema is ObjectSchemaDefinition @object)
            {
                foreach (var reference in @object.Fields
                    .OrderBy(field => field.Name, StringComparer.Ordinal)
                    .SelectMany(field => SchemaReferences(field.Type)))
                {
                    if (definitions.ContainsKey(reference))
                        VisitSchema(reference, definitions, visited, active, stack, depth + 1);
                }
            }
            visited.Add(descriptor);
        }
        finally
        {
            stack.RemoveAt(stack.Count - 1);
            active.Remove(descriptor);
        }
    }

    private static IEnumerable<DescriptorReference> SchemaReferences(FuwenType type)
    {
        switch (type)
        {
            case NamedTypeReference named:
                yield return named.Schema;
                break;
            case OptionalType optional:
                foreach (var reference in SchemaReferences(optional.ValueType))
                    yield return reference;
                break;
            case ListType list:
                foreach (var reference in SchemaReferences(list.ItemType))
                    yield return reference;
                break;
        }
    }

    private static string DescribeDescriptor(DescriptorReference descriptor) =>
        $"{descriptor.Kind}:{descriptor.Name}@{descriptor.Version}";

    private static void CollectNodeDescriptors(IEnumerable<WorkflowNode> nodes, ISet<DescriptorReference> descriptors)
    {
        foreach (var node in nodes)
        {
            switch (node)
            {
                case ContextNode context:
                    descriptors.Add(context.Provider);
                    CollectTypeDescriptors(context.OutputType, descriptors);
                    break;
                case InferenceNode inference:
                    descriptors.Add(inference.Profile);
                    if (inference.PromptTemplate is not null)
                        descriptors.Add(inference.PromptTemplate);
                    if (inference.Tools is not null)
                        foreach (var tool in inference.Tools)
                            descriptors.Add(tool);
                    CollectTypeDescriptors(inference.OutputType, descriptors);
                    if (inference.ContextRequirements is not null)
                        foreach (var requirement in inference.ContextRequirements)
                            CollectTypeDescriptors(requirement.ExpectedType, descriptors);
                    break;
                case ActivityNode activity:
                    descriptors.Add(activity.Activity);
                    CollectTypeDescriptors(activity.OutputType, descriptors);
                    break;
                case ConditionalNode conditional:
                    CollectNodeDescriptors(conditional.Then, descriptors);
                    CollectNodeDescriptors(conditional.Else, descriptors);
                    break;
                case FanOutNode fanOut:
                    CollectTypeDescriptors(fanOut.Item.Type, descriptors);
                    CollectTypeDescriptors(fanOut.ResultType, descriptors);
                    CollectNodeDescriptors(fanOut.Body, descriptors);
                    break;
                case RepeatNode repeat:
                    CollectTypeDescriptors(repeat.StateType, descriptors);
                    CollectTypeDescriptors(repeat.ResultType, descriptors);
                    CollectNodeDescriptors(repeat.Body, descriptors);
                    break;
                case CheckpointNode checkpoint:
                    CollectTypeDescriptors(checkpoint.OutputType, descriptors);
                    break;
                case WaitNode wait:
                    CollectTypeDescriptors(wait.OutputType, descriptors);
                    break;
            }
        }
    }

    private static void CollectTypeDescriptors(FuwenType type, ISet<DescriptorReference> descriptors)
    {
        switch (type)
        {
            case NamedTypeReference named:
                descriptors.Add(named.Schema);
                break;
            case OptionalType optional:
                CollectTypeDescriptors(optional.ValueType, descriptors);
                break;
            case ListType list:
                CollectTypeDescriptors(list.ItemType, descriptors);
                break;
            case ArtifactType artifact:
                descriptors.Add(artifact.ArtifactDescriptor);
                break;
        }
    }

    private static void ValidateArguments(IReadOnlyList<ArgumentBinding> arguments)
    {
        var duplicate = arguments.GroupBy(argument => argument.Name, StringComparer.Ordinal).FirstOrDefault(group => group.Count() > 1);
        if (duplicate is not null)
            throw new ArgumentException($"Duplicate argument '{duplicate.Key}'.", nameof(arguments));
        foreach (var argument in arguments)
            RequireText(argument.Name, nameof(argument.Name));
    }

    private static void ValidateDescriptors(IEnumerable<DescriptorReference> descriptors)
    {
        var identities = new HashSet<(DescriptorKind Kind, string Name, string Version)>();
        foreach (var descriptor in descriptors)
        {
            ValidateDescriptor(descriptor);
            var identity = (descriptor.Kind, descriptor.Name, descriptor.Version);
            if (!identities.Add(identity))
                throw new ArgumentException($"Duplicate descriptor binding '{descriptor.Kind}:{descriptor.Name}@{descriptor.Version}'.", nameof(descriptors));
        }
    }

    private static void ValidateDescriptor(DescriptorReference descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        RequireText(descriptor.Name, nameof(descriptor.Name));
        RequireText(descriptor.Version, nameof(descriptor.Version));
        DescriptorDigestValidation.Validate(descriptor.ContentDigest, nameof(descriptor.ContentDigest));
    }

    private static void ValidateCapabilities(CapabilityManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var identities = new HashSet<(string Name, string? ScopeClass)>();
        foreach (var requirement in manifest.Requirements)
        {
            ArgumentNullException.ThrowIfNull(requirement);
            RequireText(requirement.Name, nameof(requirement.Name));
            if (!identities.Add((requirement.Name, requirement.ScopeClass)))
                throw new ArgumentException(
                    $"Duplicate capability requirement '{requirement.Name}|{requirement.ScopeClass}'.",
                    nameof(manifest));
        }
    }

    private static void ValidatePrompts(WorkflowPlan plan)
    {
        var prompts = plan.Prompts ?? (IReadOnlyList<PromptDefinition>)[];
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var prompt in prompts)
        {
            ArgumentNullException.ThrowIfNull(prompt);
            if (!names.Add(prompt.Name))
                throw new ArgumentException(
                    $"Duplicate prompt definition '{prompt.Name}'.",
                    nameof(plan.Prompts));
            foreach (var error in PromptDefinition.ValidateDefinition(prompt))
                throw new ArgumentException(error, nameof(plan.Prompts));
            foreach (var parameter in prompt.Parameters)
                ValidateType(parameter.Type);
            if (prompt.RegisteredSource is not null)
                RequireKind(prompt.RegisteredSource, DescriptorKind.PromptTemplate);
        }
    }

    private static void ValidateInferenceContracts(WorkflowPlan plan)
    {
        var prompts = (plan.Prompts ?? Enumerable.Empty<PromptDefinition>())
            .ToDictionary(static prompt => prompt.Name, StringComparer.Ordinal);
        foreach (var inference in FlattenNodes(plan.Nodes).OfType<InferenceNode>())
        {
            ValidateInferenceTools(plan, inference);
            if (inference.PromptName is null)
            {
                if (inference.PromptTemplate is null)
                    throw new ArgumentException(
                        $"Inference node '{inference.StructuralPath}' requires a prompt template or a workflow-owned prompt reference.",
                        nameof(plan.Nodes));
                if (inference.PromptBindings is not null && inference.PromptBindings.Count != 0)
                    throw new ArgumentException(
                        $"Inference node '{inference.StructuralPath}' has prompt bindings without a prompt reference.",
                        nameof(plan.Nodes));
                continue;
            }
            if (inference.PromptTemplate is not null)
                throw new ArgumentException(
                    $"Inference node '{inference.StructuralPath}' declares both a prompt template and a workflow-owned prompt; exactly one prompt source is allowed.",
                    nameof(plan.Nodes));
            if (inference.Arguments.Count != 0)
                throw new ArgumentException(
                    $"Inference node '{inference.StructuralPath}' uses a workflow-owned prompt and must not declare descriptor arguments.",
                    nameof(plan.Nodes));
            if (!prompts.TryGetValue(inference.PromptName, out var definition))
                throw new ArgumentException(
                    $"Inference node '{inference.StructuralPath}' references unknown prompt '{inference.PromptName}'.",
                    nameof(plan.Nodes));
            var bound = new HashSet<string>(StringComparer.Ordinal);
            foreach (var binding in inference.PromptBindings ?? Enumerable.Empty<PromptBinding>())
            {
                ArgumentNullException.ThrowIfNull(binding);
                if (!bound.Add(binding.ParameterName))
                    throw new ArgumentException(
                        $"Inference node '{inference.StructuralPath}' binds prompt parameter '{binding.ParameterName}' more than once.",
                        nameof(plan.Nodes));
                if (definition.Parameters.All(parameter => parameter.Name != binding.ParameterName))
                    throw new ArgumentException(
                        $"Inference node '{inference.StructuralPath}' binds unknown prompt parameter '{binding.ParameterName}' for prompt '{definition.Name}'.",
                        nameof(plan.Nodes));
                ArgumentNullException.ThrowIfNull(binding.Value);
            }
            foreach (var parameter in definition.Parameters)
            {
                if (!bound.Contains(parameter.Name) && parameter.Type is not OptionalType)
                    throw new ArgumentException(
                        $"Inference node '{inference.StructuralPath}' does not bind required prompt parameter '{parameter.Name}' for prompt '{definition.Name}'.",
                        nameof(plan.Nodes));
            }
        }
    }

    private static void ValidateInferenceTools(WorkflowPlan plan, InferenceNode inference)
    {
        if (inference.Tools is null || inference.Tools.Count == 0)
            return;
        var seen = new HashSet<DescriptorReference>();
        foreach (var tool in inference.Tools)
        {
            ArgumentNullException.ThrowIfNull(tool);
            if (tool.Kind != DescriptorKind.Tool)
                throw new ArgumentException(
                    $"Inference node '{inference.StructuralPath}' declares '{tool.Name}@{tool.Version}' as a tool, but its kind is '{tool.Kind}'.",
                    nameof(plan.Nodes));
            if (!seen.Add(tool))
                throw new ArgumentException(
                    $"Inference node '{inference.StructuralPath}' declares tool '{tool.Name}@{tool.Version}' more than once.",
                    nameof(plan.Nodes));
        }
    }

    private static void ValidateType(FuwenType type) => ValidateType(type, 0);

    private static void ValidateType(FuwenType type, int depth)
    {
        ArgumentNullException.ThrowIfNull(type);
        if (depth >= WorkflowPlanSnapshotLimits.MaximumNestingDepth)
            throw new ArgumentException("type nesting exceeds the bounded limit", nameof(type));
        switch (type)
        {
            case PrimitiveType primitive when Enum.IsDefined(primitive.Primitive):
                break;
            case PrimitiveType:
                throw new ArgumentOutOfRangeException(nameof(type), "Primitive type is not supported.");
            case NamedTypeReference named:
                RequireKind(named.Schema, DescriptorKind.Schema);
                break;
            case OptionalType optional:
                ValidateType(optional.ValueType, depth + 1);
                break;
            case ListType list when list.MaxItems <= 0:
                throw new ArgumentOutOfRangeException(nameof(type), "List maximum must be positive.");
            case ListType list:
                ValidateType(list.ItemType, depth + 1);
                break;
            case ArtifactType artifact:
                RequireKind(artifact.ArtifactDescriptor, DescriptorKind.Artifact);
                break;
            default:
                throw new NotSupportedException($"Unsupported Fuwen type '{type.GetType().Name}'.");
        }
    }

    private static void RequireKind(DescriptorReference descriptor, DescriptorKind expected)
    {
        ValidateDescriptor(descriptor);
        if (descriptor.Kind != expected)
            throw new ArgumentException($"Descriptor '{descriptor.Name}' must be of kind '{expected}', not '{descriptor.Kind}'.", nameof(descriptor));
    }

    private static void RequireVersion(string actual, string expected, string parameterName)
    {
        if (!string.Equals(actual, expected, StringComparison.Ordinal))
            throw new NotSupportedException($"Unsupported {parameterName} '{actual}'. Expected '{expected}'.");
    }

    private static void RequireText(string value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("Value cannot be empty or whitespace.", parameterName);
    }

    private sealed record NodeLocation(WorkflowNode Node, string RegionPath);
}
