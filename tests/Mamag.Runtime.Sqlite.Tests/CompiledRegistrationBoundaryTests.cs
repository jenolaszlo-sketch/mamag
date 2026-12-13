using System.Text.Json;
using FluentAssertions;
using Mamag.Runtime.Declarative;

namespace Mamag.Runtime.Sqlite.Tests;

public sealed class CompiledRegistrationBoundaryTests : WorkflowEngineTestBase
{
    private static readonly ActivityReference Append = new("append", "1");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Registration_owns_steps_and_dependencies_after_start(bool mutateSteps)
    {
        var ct = TestContext.Current.CancellationToken;
        var provider = new AppendActivity();
        var (catalogue, compiled) = Compile(provider);
        var dependencies = new List<string> { "head" };
        var steps = compiled.Steps.ToList();
        var tail = steps.FindIndex(step => step.Id == "tail");
        steps[tail] = steps[tail] with { DependsOn = dependencies };
        var registry = new WorkflowRegistry().RegisterDeclarative(compiled with { Steps = steps }, catalogue);

        await using var starter = CreateEngine(registry);
        var id = await starter.StartAsync("boundary", "1", JsonSerializer.SerializeToElement("start"), cancellationToken: ct);
        provider.Calls.Should().Be(0);

        if (mutateSteps)
            steps.RemoveAt(tail);
        else
            dependencies.Clear();

        await using var executor = CreateEngine(registry);
        await executor.ExecuteAsync(id, ct);
        var output = await executor.WaitForCompletionAsync<JsonElement>(id, cancellationToken: ct);
        output.GetString().Should().Be("start!!");
        var run = await executor.GetRunAsync(id, ct);
        run!.DefinitionFingerprint.Should().Be(compiled.Fingerprint);
        var durableSteps = await executor.GetStepsAsync(id, ct);
        durableSteps.Select(step => step.StepKey).Should().BeEquivalentTo(new[] { "head", "tail" });
        var edges = await executor.GetDependencyGraphAsync(id, ct);
        edges.Should().Contain(edge => edge.StepKey == "tail" && edge.DependsOnStepKey == "head");
        provider.Calls.Should().Be(2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Rejected_compiled_content_cannot_start_a_run(bool tamperCanonicalContent)
    {
        var ct = TestContext.Current.CancellationToken;
        var provider = new AppendActivity();
        var (catalogue, compiled) = Compile(provider);
        if (tamperCanonicalContent)
            compiled = compiled with { Steps = compiled.Steps.Where(step => step.Id == "head").ToArray() };
        else
        {
            var incompatibleCatalogue = new ActivityCatalogue();
            incompatibleCatalogue.Register(Append, new NumberActivity(provider));
            catalogue = incompatibleCatalogue;
        }

        var registry = new WorkflowRegistry();
        var reject = () => registry.RegisterDeclarative(compiled, catalogue);
        reject.Should().Throw<ArgumentException>().WithMessage(tamperCanonicalContent
            ? "*fingerprint does not match*"
            : "*does not match registered activity*");
        registry.TryGet("boundary", "1", out _).Should().BeFalse();

        await using var engine = CreateEngine(registry);
        var id = Guid.NewGuid();
        var start = () => engine.StartAsync("boundary", "1", JsonSerializer.SerializeToElement("start"), id, cancellationToken: ct);
        await start.Should().ThrowAsync<WorkflowDefinitionUnavailableException>();
        (await engine.GetRunAsync(id, ct)).Should().BeNull();
        provider.Calls.Should().Be(0);
    }

    [Fact]
    public async Task Concurrent_duplicate_registration_has_one_winner()
    {
        var ct = TestContext.Current.CancellationToken;
        var firstProvider = new AppendActivity();
        var secondProvider = new AppendActivity();
        var first = Compile(firstProvider);
        var second = Compile(secondProvider);
        var registry = new WorkflowRegistry();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstAttempt = RegisterAsync(first.Catalogue, first.Definition);
        var secondAttempt = RegisterAsync(second.Catalogue, second.Definition);
        ready.SetResult();
        var results = await Task.WhenAll(firstAttempt, secondAttempt);
        results.Count(registered => registered).Should().Be(1);
        firstProvider.Calls.Should().Be(0);
        secondProvider.Calls.Should().Be(0);

        await using var engine = CreateEngine(registry);
        var output = await engine.RunAsync<JsonElement, JsonElement>("boundary", "1", JsonSerializer.SerializeToElement("start"), cancellationToken: ct);
        output.GetString().Should().Be("start!!");
        firstProvider.Calls.Should().Be(results[0] ? 2 : 0);
        secondProvider.Calls.Should().Be(results[1] ? 2 : 0);

        async Task<bool> RegisterAsync(ActivityCatalogue catalogue, CompiledWorkflowDefinition definition)
        {
            await ready.Task.WaitAsync(ct);
            try
            {
                registry.RegisterDeclarative(definition, catalogue);
                return true;
            }
            catch (WorkflowRegistrationException)
            {
                return false;
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Activated_factory_must_return_the_workflow_whose_fingerprint_was_pinned(bool changedFingerprint)
    {
        var ct = TestContext.Current.CancellationToken;
        var provider = new AppendActivity();
        IWorkflow<string, string> current = new FingerprintedWorkflow("original", provider);
        var registry = new WorkflowRegistry().Register(new WorkflowRegistration<string, string>(
            new WorkflowDefinition { Name = "factory", Version = "1" }, () => current));
        await using var starter = CreateEngine(registry);
        var id = await starter.StartAsync("factory", "1", "start", cancellationToken: ct);
        (await starter.GetRunAsync(id, ct))!.DefinitionFingerprint.Should().Be("original");

        current = changedFingerprint ? new FingerprintedWorkflow("changed", provider) : new CodeFirstWorkflow(provider);

        await using var executor = CreateEngine(registry);
        await executor.ExecuteAsync(id, ct);
        var run = await executor.GetRunAsync(id, ct);
        run!.Status.Should().Be(WorkflowStatus.Failed);
        run.DefinitionFingerprint.Should().Be("original");
        (await executor.GetStepsAsync(id, ct)).Should().BeEmpty();
        provider.Calls.Should().Be(0);
    }

    [Fact]
    public async Task Cancelled_activation_leaves_an_unfingerprinted_code_first_run_resumable()
    {
        var ct = TestContext.Current.CancellationToken;
        var provider = new AppendActivity();
        var registry = new WorkflowRegistry().Register("code-first", "1", new CodeFirstWorkflow(provider));
        await using var starter = CreateEngine(registry);
        var id = await starter.StartAsync("code-first", "1", "start", cancellationToken: ct);

        await using var executor = CreateEngine(registry);
        var execute = () => executor.ExecuteAsync(id, new CancellationToken(canceled: true));
        await execute.Should().ThrowAsync<OperationCanceledException>();
        var pending = await starter.GetRunAsync(id, ct);
        pending!.Status.Should().Be(WorkflowStatus.Pending);
        pending.DefinitionFingerprint.Should().BeNull();
        (await starter.GetStepsAsync(id, ct)).Should().BeEmpty();
        provider.Calls.Should().Be(0);

        await executor.ExecuteAsync(id, ct);
        (await executor.WaitForCompletionAsync<string>(id, cancellationToken: ct)).Should().Be("start!");
        provider.Calls.Should().Be(1);
    }

    private static (ActivityCatalogue Catalogue, CompiledWorkflowDefinition Definition) Compile(AppendActivity provider)
    {
        var catalogue = new ActivityCatalogue();
        catalogue.Register(Append, provider);
        var compiled = WorkflowCompiler.Compile(new DeclarativeWorkflowDefinition
        {
            Name = "boundary",
            Version = "1",
            Steps =
            [
                new() { Id = "head", Activity = Append },
                new() { Id = "tail", Activity = Append, DependsOn = ["head"] }
            ]
        }, catalogue).Compiled!;
        return (catalogue, compiled);
    }

    private sealed class AppendActivity : IActivity<string, string>
    {
        private int calls;
        public int Calls => Volatile.Read(ref calls);

        public Task<string> ExecuteAsync(string input, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(input + "!");
        }
    }

    private sealed class NumberActivity(AppendActivity provider) : IActivity<int, string>
    {
        public Task<string> ExecuteAsync(int input, CancellationToken cancellationToken) =>
            provider.ExecuteAsync("number", cancellationToken);
    }

    private class CodeFirstWorkflow(AppendActivity provider) : IWorkflow<string, string>
    {
        public Task<string> RunAsync(WorkflowContext context, string input, CancellationToken cancellationToken) =>
            provider.ExecuteAsync(input, cancellationToken);
    }

    private sealed class FingerprintedWorkflow(string fingerprint, AppendActivity provider)
        : CodeFirstWorkflow(provider), IWorkflowFingerprint
    {
        public string Fingerprint { get; } = fingerprint;
    }
}
