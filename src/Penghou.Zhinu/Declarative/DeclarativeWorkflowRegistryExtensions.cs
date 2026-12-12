namespace Penghou.Zhinu.Declarative;

/// <summary>Registers compiled declarative workflows with the durable runtime.</summary>
public static class DeclarativeWorkflowRegistryExtensions
{
    /// <summary>
    /// Validates the compiled artifact against its catalogue and registers its
    /// internal runtime adapter.
    /// </summary>
    public static WorkflowRegistry RegisterDeclarative(
        this WorkflowRegistry registry,
        CompiledWorkflowDefinition definition,
        IActivityCatalogue catalogue)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(catalogue);

        if (catalogue is not IActivityExecutorResolver executorResolver)
        {
            throw new WorkflowConfigurationException(
                "The activity catalogue supports compilation but does not provide runtime activity execution.");
        }

        // Validate and execute the same owned collections even for caller-built artifacts.
        var snapshot = definition with
        {
            Steps = Array.AsReadOnly(definition.Steps.Select(step => step with
            {
                DependsOn = Array.AsReadOnly(step.DependsOn.ToArray())
            }).ToArray())
        };

        foreach (var step in snapshot.Steps)
        {
            var registeredDescriptor = catalogue.GetDescriptor(step.Activity);
            if (!DescriptorMatches(registeredDescriptor, step.Descriptor))
            {
                throw new ArgumentException(
                    $"Compiled contract for step '{step.Id}' does not match registered activity '{step.Activity}'.",
                    nameof(definition));
            }
        }

        CompiledWorkflowDefinitionValidator.Validate(snapshot, catalogue);

        var computedFingerprint = WorkflowFingerprint.Compute(snapshot);
        if (!string.Equals(
            snapshot.Fingerprint,
            computedFingerprint,
            StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "The compiled workflow fingerprint does not match its canonical content.",
                nameof(definition));
        }

        return registry.Register(
            snapshot.Name,
            snapshot.Version,
            new DeclarativeWorkflow(snapshot, executorResolver));
    }

    private static bool DescriptorMatches(ActivityDescriptor registered, ActivityDescriptor compiled)
    {
        if (registered.Reference != compiled.Reference ||
            registered.Input.TypeId != compiled.Input.TypeId ||
            registered.Output.TypeId != compiled.Output.TypeId)
        {
            return false;
        }

        var left = registered.Authorization;
        var right = compiled.Authorization;
        if (left is null || right is null)
            return left is null && right is null;

        return left.PlanId == right.PlanId &&
               left.PlanRevision == right.PlanRevision &&
               left.Requirements.SequenceEqual(right.Requirements);
    }
}
