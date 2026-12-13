namespace Mamag.Runtime.Declarative;

public sealed class ActivityCatalogue : IActivityCatalogue, IActivityExecutorResolver
{
    private readonly Dictionary<ActivityReference, (ActivityDescriptor Descriptor, IActivityExecutor Executor)> entries = new();

    public void Register<TInput, TOutput>(ActivityReference reference, IActivity<TInput, TOutput> implementation)
        => RegisterCore(reference, implementation, authorization: null);

    /// <summary>Registers an activity with explicit immutable execution requirements.</summary>
    public void Register<TInput, TOutput>(ActivityReference reference, IActivity<TInput, TOutput> implementation,
        WorkflowAuthorizationDeclaration authorization)
    {
        ArgumentNullException.ThrowIfNull(authorization);
        RegisterCore(reference, implementation, authorization);
    }

    private void RegisterCore<TInput, TOutput>(ActivityReference reference, IActivity<TInput, TOutput> implementation,
        WorkflowAuthorizationDeclaration? authorization)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(implementation);
        if (entries.ContainsKey(reference))
            throw new WorkflowRegistrationException($"Activity '{reference}' is already registered.");

        var descriptor = new ActivityDescriptor
        {
            Reference = reference,
            Input = new ActivityContract { TypeId = ActivityContractIdentity.Create(typeof(TInput)) },
            Output = new ActivityContract { TypeId = ActivityContractIdentity.Create(typeof(TOutput)) },
            Authorization = authorization is null
                ? null
                : new WorkflowAuthorizationDeclaration(
                    authorization.Requirements.ToArray(), authorization.PlanId, authorization.PlanRevision)
        };
        entries[reference] = (descriptor, new ActivityExecutor<TInput, TOutput>(implementation));
    }

    public ActivityDescriptor GetDescriptor(ActivityReference reference)
    {
        if (TryGetDescriptor(reference, out var descriptor))
            return descriptor;
        throw new KeyNotFoundException($"Activity '{reference}' is not registered.");
    }

    public bool TryGetDescriptor(ActivityReference reference, out ActivityDescriptor descriptor)
    {
        if (entries.TryGetValue(reference, out var entry))
        {
            descriptor = entry.Descriptor;
            return true;
        }
        descriptor = null!;
        return false;
    }

    internal IActivityExecutor Resolve(ActivityReference reference)
    {
        if (entries.TryGetValue(reference, out var entry))
            return entry.Executor;
        throw new KeyNotFoundException($"Activity '{reference}' is not registered.");
    }

    IActivityExecutor IActivityExecutorResolver.Resolve(ActivityReference reference) =>
        Resolve(reference);

    public IReadOnlyList<ActivityDescriptor> ListDescriptors() => entries.Values.Select(e => e.Descriptor).ToList();
}
