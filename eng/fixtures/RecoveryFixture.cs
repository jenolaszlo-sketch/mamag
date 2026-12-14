using System.Text.Json;
#if PREDECESSOR
using Penghou.Fuwen;
using Penghou.Fuwen.Compiler;
using Penghou.Fuwen.Zhinu;
using Penghou.Zhinu;
using Penghou.Zhinu.Sqlite;
#else
using Mamag.Language;
using Mamag.Language.Compiler;
using Mamag.Language.Runtime;
using Mamag.Runtime;
using Mamag.Runtime.Sqlite;
#endif

if (args is not [var mode, var directory] || mode is not ("seed" or "resume" or "reject"))
    throw new ArgumentException("Supply seed, resume or reject and a fixture directory.");

using var bounded = new CancellationTokenSource(TimeSpan.FromSeconds(45));
var ct = bounded.Token;
Directory.CreateDirectory(directory);
var database = Path.Combine(directory, "workflows.db");
var effects = Path.Combine(directory, "provider-effects.txt");
var planFile = Path.Combine(directory, "plan.json");
var receiptFile = Path.Combine(directory, "predecessor.json");
var retryFile = Path.Combine(directory, "retry-policy.json");
var seed = mode == "seed" ? null : JsonSerializer.Deserialize<RecoverySeed>(await File.ReadAllTextAsync(receiptFile, ct))!;
var recoveredAfterCancellation = false;
var concurrentDefinitionWrites = 0;

var catalogue = new InMemoryTrustedCatalogue([]);
var admissionService = new WorkflowAdmissionService(new WorkflowCompiler(
    catalogue, capabilityPolicy: new CapabilityGrantPolicy("migration-fixture/1", [])));
var originalBytes = seed is null ? [] : await File.ReadAllBytesAsync(planFile, ct);
var plan = mode == "resume"
    ? WorkflowDefinitionDocument.LoadVerified(seed!.CompiledFingerprint, originalBytes).ReadPlan()
    : CreatePlan(mode == "reject" ? "changed_return" : "original_return");
var admission = await admissionService.AdmitAsync(plan, cancellationToken: ct);
Require(admission.Succeeded && admission.Receipt is not null, "plan admission failed");
var noProviders = new UnexpectedProvider();
var factory = new FuwenZhinuWorkflowFactory(new InMemoryWorkflowDefinitionStore(), new FuwenZhinuProviderRuntimeIdentity(
    admission.Receipt!.CatalogueSnapshotRevision, admission.Receipt.ResolvedDescriptorSetFingerprint),
    new FuwenZhinuExecutionPorts(noProviders, noProviders, noProviders));
var registration = await factory.CreateAsync("migration-compiled", "1", admission, ct);
var registry = registration.Register(new WorkflowRegistry().Register("migration-native", "1", new NativeFixture(effects)));
var store = new SqliteWorkflowStore(new ZhinuSqliteOptions { DatabasePath = database, Pooling = false });
await using var engine = new WorkflowEngine(store, registry);

if (seed is null)
{
    await File.WriteAllBytesAsync(planFile, registration.Definition.CanonicalBytes.ToArray(), ct);
    var predecessorRetry = new RetryPolicy { MaxAttempts = 3, NonRetryableErrorTypes = [typeof(WorkflowStateException).FullName!] };
    Require(!predecessorRetry.IsRetryable(new WorkflowStateException("historical state failure")), "historical retry decision changed during seeding");
    await File.WriteAllTextAsync(retryFile, JsonSerializer.Serialize(predecessorRetry), ct);
    var native = await engine.StartAsync("migration-native", "1", new List<WorkflowDefinition>
    {
        new() { Name = "original-input", Version = "1" }
    }, cancellationToken: ct);
    await engine.ExecuteAsync(native, ct);
    var waiting = await store.GetWaitAsync(native, "wait", ct);
    Require(waiting?.Status == WaitStatus.Parked, "historical runtime did not park");
    var committed = (await engine.GetStepsAsync(native, ct)).Single(step => step.StepKey == "provider");
    Require(committed.Status == StepStatus.Completed && File.ReadAllLines(effects).Length == 1,
        "historical provider operation was not committed once");
    var compiled = await engine.StartAsync("migration-compiled", "1", JsonSerializer.SerializeToElement("historical input"), cancellationToken: ct);
    var run = await engine.GetRunAsync(compiled, ct);
    Require(run?.DefinitionFingerprint == registration.Definition.ExecutionFingerprint,
        "historical compiled run did not persist its executable pin");
    var nativeRun = (await engine.GetRunAsync(native, ct))!;
    var observed = new RecoverySeed(native, compiled, committed.Id, nativeRun.InputType!, run!.DefinitionFingerprint!);
    await File.WriteAllTextAsync(receiptFile, JsonSerializer.Serialize(observed), ct);
}
else if (mode == "reject")
{
    Require(seed.CompiledFingerprint != registration.Definition.ExecutionFingerprint, "negative control supplied the original plan");
    await engine.ExecuteAsync(seed.CompiledRun, ct);
    var rejected = await engine.GetRunAsync(seed.CompiledRun, ct);
    Require(rejected?.Status == WorkflowStatus.Failed && rejected.DefinitionFingerprint == seed.CompiledFingerprint,
        "a changed plan did not fail against the original durable pin");
    Require(rejected?.Error?.Message.Contains("fingerprint does not match", StringComparison.Ordinal) == true,
        "the changed plan failed for a reason other than the recorded executable pin");
    Require((await engine.GetStepsAsync(seed.CompiledRun, ct)).Count == 0 && File.ReadAllLines(effects).Length == 1,
        "changed plan caused provider or durable step effects");
}
else
{
    var retry = JsonSerializer.Deserialize<RetryPolicy>(await File.ReadAllTextAsync(retryFile, ct))!;
    Require(retry.MaxAttempts == 3 && retry.NonRetryableErrorTypes is ["Penghou.Zhinu.WorkflowStateException"] &&
            !retry.IsRetryable(new WorkflowStateException("historical state failure")) && retry.IsRetryable(new IOException("ordinary failure")),
        "historical retry policy did not preserve its filtered and unfiltered outcomes");
    var native = (await engine.GetRunAsync(seed.NativeRun, ct))!;
    Require(native.InputType == seed.NativeInputType && native.InputType!.Contains("Penghou.Zhinu.WorkflowDefinition", StringComparison.Ordinal),
        "the predecessor's persisted CLR token changed");
    Require((await store.GetWaitAsync(seed.NativeRun, "wait", ct))?.Status == WaitStatus.Parked,
        "candidate did not recover the parked predecessor wait");
#if !PREDECESSOR
    using (var cancellation = new CancellationTokenSource())
    {
        cancellation.Cancel();
        try
        {
            await store.GetWaitAsync(seed.NativeRun, "wait", cancellation.Token);
            throw new InvalidOperationException("Historical-state access ignored its cancellation token.");
        }
        catch (OperationCanceledException error) when (error.CancellationToken == cancellation.Token)
        {
            recoveredAfterCancellation = (await store.GetWaitAsync(seed.NativeRun, "wait", ct))?.Status == WaitStatus.Parked;
            Require(recoveredAfterCancellation, "Historical wait did not reopen after cancellation.");
        }
    }
    var definitions = Path.Combine(directory, "definitions");
    var original = WorkflowDefinitionDocument.LoadVerified(seed.CompiledFingerprint, originalBytes);
    var writes = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
        new DirectoryWorkflowDefinitionStore(definitions).StoreAsync(original, ct).AsTask()));
    Require(writes.Count(write => write == WorkflowDefinitionWriteDisposition.Created) == 1 &&
            writes.Count(write => write == WorkflowDefinitionWriteDisposition.AlreadyExists) == 7,
        "concurrent publication did not preserve the single-winner invariant for the predecessor plan");
    var published = await new DirectoryWorkflowDefinitionStore(definitions).ReadAsync(seed.CompiledFingerprint, ct);
    Require(published is not null && published.CanonicalBytes.Span.SequenceEqual(originalBytes) &&
            Directory.GetFiles(definitions).Length == 1, "concurrent publication left modified bytes or temporary files");
    concurrentDefinitionWrites = writes.Length;
#endif
    await engine.SendSignalAsync(seed.NativeRun, "release", "continued", ct);
    await engine.ExecuteAsync(seed.NativeRun, ct);
    var nativeResult = await engine.WaitForCompletionAsync<string>(seed.NativeRun, cancellationToken: ct);
    Require(nativeResult == "original-input-continued", "durable runtime resumed with a different result");
    var committed = (await engine.GetStepsAsync(seed.NativeRun, ct)).Single(step => step.StepKey == "provider");
    Require(committed.Id == seed.CommittedStep && File.ReadAllLines(effects).Length == 1,
        "runtime replaced the committed step identity or repeated the provider effect");
    Require(seed.CompiledFingerprint == registration.Definition.ExecutionFingerprint &&
            registration.Definition.CanonicalBytes.Span.SequenceEqual(originalBytes),
        "candidate did not reproduce the original admitted plan bytes");
    await engine.ExecuteAsync(seed.CompiledRun, ct);
    var compiledResult = await engine.WaitForCompletionAsync<JsonElement>(seed.CompiledRun, cancellationToken: ct);
    Require(compiledResult.GetString() == "historical input", "compiled run did not resume with its historical input");
}

Console.WriteLine(JsonSerializer.Serialize(new
{
    Mode = mode, Status = "passed", Runtime = typeof(WorkflowEngine).Assembly.FullName,
    Language = typeof(WorkflowPlan).Assembly.FullName, EffectCount = File.ReadAllLines(effects).Length,
    RecoveredAfterCancellation = recoveredAfterCancellation, ConcurrentDefinitionWrites = concurrentDefinitionWrites
}));

static WorkflowPlan CreatePlan(string step)
{
    var type = new PrimitiveType(FuwenPrimitiveKind.String);
    var path = StructuralNodeIdentity.Create("echo", step);
    return new WorkflowPlan(FuwenContracts.IrVersion, "fuwen-language/v1", FuwenContracts.CompilerSemanticVersion,
        FuwenContracts.CanonicalJsonVersion, FuwenContracts.ExecutionFingerprintVersion, "echo", "1", type, type,
        "routing/1", [], [], new CapabilityManifest([]), [new ReturnNode(step, path, new InputBinding([]))],
        new WorkflowExecutionOrder([new WorkflowExecutionRegion("echo", [new WorkflowExecutionPhase([path])])]));
}

static void Require(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

sealed record RecoverySeed(Guid NativeRun, Guid CompiledRun, Guid CommittedStep, string NativeInputType, string CompiledFingerprint);

sealed class UnexpectedProvider : IActivityExecutor, IContextProvider, IInferenceExecutor
{
    public ValueTask<ActivityExecutionResult> ExecuteAsync(ActivityExecutionRequest request, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("The recovery echo plan does not invoke an activity provider.");

    public ValueTask<ContextExecutionResult> ExecuteAsync(ContextExecutionRequest request, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("The recovery echo plan does not invoke a context provider.");

    public ValueTask<InferenceExecutionResult> ExecuteAsync(InferenceExecutionRequest request, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("The recovery echo plan does not invoke an inference provider.");
}

sealed class NativeFixture(string effects) : IWorkflow<List<WorkflowDefinition>, string>
{
    public async Task<string> RunAsync(WorkflowContext context, List<WorkflowDefinition> input, CancellationToken cancellationToken)
    {
        var saved = await context.StepAsync("provider", async token =>
        {
            await File.AppendAllTextAsync(effects, "once" + Environment.NewLine, token);
            return input.Single();
        }, cancellationToken: cancellationToken);
        var signal = await context.WaitForSignalAsync<string>("wait", "release", cancellationToken: cancellationToken);
        return $"{saved.Name}-{signal}";
    }
}
