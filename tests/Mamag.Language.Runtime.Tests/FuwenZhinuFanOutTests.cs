using System.Collections.Concurrent;
using System.Text.Json;
using FluentAssertions;
using Penghou.Baize;
using Mamag.Language.Inference.Baize;
using Mamag.Language.Compiler;
using Mamag.Runtime;
using Mamag.Runtime.Sqlite;

namespace Mamag.Language.Runtime.Tests;

public sealed partial class FuwenZhinuSequentialInterpreterTests
{
    [Fact]
    public async Task Baize_json_list_inference_feeds_fan_out_and_replays_without_reinvoking_provider()
    {
        var fixture = await AdmitBaizeListFanOutAsync();
        var client = new SingleListClient("[1,2,3]");
        var inference = new BaizeInferenceExecutor([
            new BaizeInferenceBinding(
                fixture.Profile,
                fixture.PromptTemplate,
                [new BaizeEndpointBinding("primary", "provider", "model", client)]),
        ]);
        var activity = new ListItemActivity();
        var registration = await new FuwenZhinuWorkflowFactory(
                new InMemoryWorkflowDefinitionStore(),
                IdentityFor(fixture.Admission),
                new FuwenZhinuExecutionPorts(activity, new UnusedContext(), inference))
            .CreateAsync("fuwen.baize-fanout", "1", fixture.Admission, TestContext.Current.CancellationToken);
        var root = Path.Combine(Path.GetTempPath(), "penghou-fuwen-zhinu", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        try
        {
            var store = new SqliteWorkflowStore(new ZhinuSqliteOptions
            {
                DatabasePath = Path.Combine(root, "workflow.db"),
                Pooling = false,
            });
            await using var engine = new WorkflowEngine(
                store,
                registration.Register(new WorkflowRegistry()),
                new ZhinuOptions { PollInterval = TimeSpan.FromMilliseconds(5) });
            using var input = JsonDocument.Parse("\"ignored\"");
            var runId = await engine.StartAsync(
                "fuwen.baize-fanout",
                "1",
                input.RootElement.Clone(),
                cancellationToken: TestContext.Current.CancellationToken);

            await engine.ExecuteAsync(runId, TestContext.Current.CancellationToken);
            (await engine.WaitForCompletionAsync<JsonElement>(
                runId,
                cancellationToken: TestContext.Current.CancellationToken))
                .EnumerateArray().Select(item => item.GetInt32()).Should().Equal(2, 4, 6);
            client.Calls.Should().Be(1);
            activity.Calls.Should().Be(3);

            // The fan-out and its descendants can be replayed from the
            // durable inference envelope. The provider result must remain
            // reusable even though Baize supplied it as JSON.
            await engine.RestartStepAsync(
                runId,
                fixture.FanOutPath,
                TestContext.Current.CancellationToken);
            await engine.ExecuteAsync(runId, TestContext.Current.CancellationToken);
            (await engine.WaitForCompletionAsync<JsonElement>(
                runId,
                cancellationToken: TestContext.Current.CancellationToken))
                .EnumerateArray().Select(item => item.GetInt32()).Should().Equal(2, 4, 6);
            client.Calls.Should().Be(1);
            activity.Calls.Should().Be(3);
        }
        finally
        {
            DeleteDirectory(root);
        }
    }

    [Fact]
    public async Task Keyed_fan_out_preserves_source_order_and_restarts_only_one_item()
    {
        var fixture = await AdmitFanOutAsync();
        var activity = new UppercaseActivity();
        var registration = await new FuwenZhinuWorkflowFactory(
                new InMemoryWorkflowDefinitionStore(),
                IdentityFor(fixture.Admission),
                new FuwenZhinuExecutionPorts(
                    activity,
                    new UnusedContext(),
                    new UnusedInference(),
                    observer: null,
                    new FuwenZhinuExecutionPorts.Options(maximumFanOutConcurrency: 2)))
            .CreateAsync("fuwen.fanout", "1", fixture.Admission, TestContext.Current.CancellationToken);
        var root = Path.Combine(Path.GetTempPath(), "penghou-fuwen-zhinu", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        try
        {
            var store = new SqliteWorkflowStore(new ZhinuSqliteOptions
            {
                DatabasePath = Path.Combine(root, "workflow.db"),
                Pooling = false,
            });
            await using var engine = new WorkflowEngine(
                store,
                registration.Register(new WorkflowRegistry()),
                new ZhinuOptions { PollInterval = TimeSpan.FromMilliseconds(5) });
            using var input = JsonDocument.Parse("[\"b\",\"a\",\"c\"]");
            var runId = await engine.StartAsync(
                "fuwen.fanout",
                "1",
                input.RootElement.Clone(),
                cancellationToken: TestContext.Current.CancellationToken);
            await engine.ExecuteAsync(runId, TestContext.Current.CancellationToken);
            var first = await engine.WaitForCompletionAsync<JsonElement>(
                runId,
                cancellationToken: TestContext.Current.CancellationToken);

            first.EnumerateArray().Select(static item => item.GetString())
                .Should().Equal("B!", "A!", "C!");
            activity.Calls.Count.Should().Be(6);
            activity.RootInputsWereWorkflowLists.Should().BeTrue();

            var itemPath = RuntimeNodeIdentity.CreateFanOutItem(
                fixture.FanOutPath,
                new StringRuntimeKey("a"));
            var restart = await engine.RestartStepAsync(
                runId,
                itemPath,
                cancellationToken: TestContext.Current.CancellationToken);
            restart.StepsToInvalidate.Select(static item => item.StepKey)
                .Should().Contain(itemPath).And.Contain(fixture.FanOutPath);

            await engine.ExecuteAsync(runId, TestContext.Current.CancellationToken);
            var second = await engine.WaitForCompletionAsync<JsonElement>(
                runId,
                cancellationToken: TestContext.Current.CancellationToken);
            second.EnumerateArray().Select(static item => item.GetString())
                .Should().Equal("B!", "A!", "C!");
            activity.Calls.Count(call => call == ("sample.uppercase", "a")).Should().Be(2);
            activity.Calls.Count(call => call == ("sample.decorate", "A")).Should().Be(2);
            activity.Calls.Count.Should().Be(8);
        }
        finally
        {
            DeleteDirectory(root);
        }
    }

    [Fact]
    public async Task Keyed_fan_out_rejects_duplicate_keys_before_child_work()
    {
        var fixture = await AdmitFanOutAsync();
        var activity = new UppercaseActivity();
        var registration = await new FuwenZhinuWorkflowFactory(
                new InMemoryWorkflowDefinitionStore(),
                IdentityFor(fixture.Admission),
                new FuwenZhinuExecutionPorts(activity, new UnusedContext(), new UnusedInference()))
            .CreateAsync("fuwen.fanout.duplicates", "1", fixture.Admission, TestContext.Current.CancellationToken);
        var root = Path.Combine(Path.GetTempPath(), "penghou-fuwen-zhinu", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        try
        {
            var store = new SqliteWorkflowStore(new ZhinuSqliteOptions
            {
                DatabasePath = Path.Combine(root, "workflow.db"),
                Pooling = false,
            });
            await using var engine = new WorkflowEngine(
                store,
                registration.Register(new WorkflowRegistry()),
                new ZhinuOptions { PollInterval = TimeSpan.FromMilliseconds(5) });
            using var input = JsonDocument.Parse("[\"same\",\"same\"]");
            var runId = await engine.StartAsync(
                "fuwen.fanout.duplicates",
                "1",
                input.RootElement.Clone(),
                cancellationToken: TestContext.Current.CancellationToken);

            await engine.ExecuteAsync(runId, TestContext.Current.CancellationToken);

            (await engine.GetRunAsync(runId, TestContext.Current.CancellationToken))!.Status
                .Should().Be(WorkflowStatus.Failed);
            activity.Calls.Should().BeEmpty();
        }
        finally
        {
            DeleteDirectory(root);
        }
    }

    private static async Task<FanOutFixture> AdmitFanOutAsync()
    {
        var text = new PrimitiveType(FuwenPrimitiveKind.String);
        var list = new ListType(text, 3);
        var activity = new DescriptorReference(
            DescriptorKind.Activity,
            "sample.uppercase",
            "1",
            new ContentDigest("sha256", "descriptor/v1", new string('e', 64)));
        var decorator = new DescriptorReference(
            DescriptorKind.Activity,
            "sample.decorate",
            "1",
            new ContentDigest("sha256", "descriptor/v1", new string('f', 64)));
        var fanOutPath = StructuralNodeIdentity.Create("batch", "process");
        var bodyPath = $"{fanOutPath}/$body/uppercase";
        var decoratePath = $"{fanOutPath}/$body/decorate";
        var returnPath = StructuralNodeIdentity.Create("batch", "return_result");
        var fanOut = new FanOutNode(
            "process",
            fanOutPath,
            new InputBinding([]),
            new FanOutItemBinding("item", text),
            new FanOutItemValueBinding([]),
            [
                new ActivityNode(
                    "decorate",
                    decoratePath,
                    decorator,
                    [new ArgumentBinding("value", new NodeOutputBinding(bodyPath, []))],
                    text),
                new ActivityNode(
                    "uppercase",
                    bodyPath,
                    activity,
                    [
                        new ArgumentBinding("root", new InputBinding([])),
                        new ArgumentBinding("value", new FanOutItemValueBinding([])),
                    ],
                    text),
            ],
            new NodeOutputBinding(decoratePath, []),
            list,
            MaximumItems: 3,
            MaximumConcurrency: 2);
        var plan = new WorkflowPlanBuilder("batch", "1", list, list, "routing/1")
            .AddFanOut(fanOut)
            .AddNode(new ReturnNode("return_result", returnPath, new NodeOutputBinding(fanOutPath, [])))
            .SetExecutionOrder(new WorkflowExecutionOrder([
                new WorkflowExecutionRegion("batch", [
                    new WorkflowExecutionPhase([fanOutPath]),
                    new WorkflowExecutionPhase([returnPath]),
                ]),
                new WorkflowExecutionRegion($"{fanOutPath}/$body", [
                    new WorkflowExecutionPhase([bodyPath]),
                    new WorkflowExecutionPhase([decoratePath]),
                ]),
            ]))
            .Build();
        var admission = await new WorkflowAdmissionService(new WorkflowCompiler(
                new InMemoryTrustedCatalogue([
                    new TrustedCatalogueDescriptor(
                        activity,
                        callableContract: new CallableContract(
                            new CallableSignature([
                                new CallableParameter("root", list),
                                new CallableParameter("value", text),
                            ], text),
                            CallableEffect.Read,
                            CallableIdempotency.Idempotent,
                            CallableRetrySafety.Safe)),
                    new TrustedCatalogueDescriptor(
                        decorator,
                        callableContract: new CallableContract(
                            new CallableSignature([new CallableParameter("value", text)], text),
                            CallableEffect.Read,
                            CallableIdempotency.Idempotent,
                            CallableRetrySafety.Safe)),
                ]),
                capabilityPolicy: new CapabilityGrantPolicy("policy/1", [])))
            .AdmitAsync(plan, cancellationToken: TestContext.Current.CancellationToken);
        admission.Succeeded.Should().BeTrue(string.Join("; ", admission.Diagnostics.Select(static item => item.Message)));
        return new FanOutFixture(admission, fanOutPath);
    }

    private static async Task<BaizeListFanOutFixture> AdmitBaizeListFanOutAsync()
    {
        static ContentDigest Digest(char value) => new("sha256", "descriptor/v1", new string(value, 64));
        var integer = new PrimitiveType(FuwenPrimitiveKind.Integer);
        var inputType = new PrimitiveType(FuwenPrimitiveKind.String);
        var list = new ListType(integer, 3);
        var profile = new DescriptorReference(DescriptorKind.InferenceProfile, "sample.profile", "1", Digest('a'));
        var prompt = new DescriptorReference(DescriptorKind.PromptTemplate, "sample.prompt", "1", Digest('b'));
        var activity = new DescriptorReference(DescriptorKind.Activity, "sample.double", "1", Digest('c'));
        var inferencePath = StructuralNodeIdentity.Create("batch", "infer");
        var fanOutPath = StructuralNodeIdentity.Create("batch", "process");
        var bodyPath = $"{fanOutPath}/$body/double";
        var returnPath = StructuralNodeIdentity.Create("batch", "return_result");
        var inference = new InferenceNode(
            "infer", inferencePath, profile, prompt, [], [], list,
            ContextRequirements: [], Protocol: CurrentInferenceFixture.OneCallProtocol);
        var fanOut = new FanOutNode(
            "process", fanOutPath,
            new NodeOutputBinding(inferencePath, []),
            new FanOutItemBinding("item", integer),
            new FanOutItemValueBinding([]),
            [new ActivityNode(
                "double", bodyPath, activity,
                [new ArgumentBinding("value", new FanOutItemValueBinding([]))], integer)],
            new NodeOutputBinding(bodyPath, []),
            list,
            MaximumItems: 3,
            MaximumConcurrency: 2);
        var plan = new WorkflowPlan(
            FuwenContracts.IrVersion,
            "fuwen-language/v1",
            FuwenContracts.CompilerSemanticVersion,
            FuwenContracts.CanonicalJsonVersion,
            FuwenContracts.ExecutionFingerprintVersion,
            "batch", "1", inputType, list, "routing/1", [],
            [profile, prompt, activity],
            new CapabilityManifest([]),
            [inference, fanOut, new ReturnNode("return_result", returnPath, new NodeOutputBinding(fanOutPath, []))],
            new WorkflowExecutionOrder([
                new WorkflowExecutionRegion("batch", [
                    new WorkflowExecutionPhase([inferencePath]),
                    new WorkflowExecutionPhase([fanOutPath]),
                    new WorkflowExecutionPhase([returnPath]),
                ]),
                new WorkflowExecutionRegion($"{fanOutPath}/$body", [
                    new WorkflowExecutionPhase([bodyPath]),
                ]),
            ]));
        var catalogue = new InMemoryTrustedCatalogue([
            new TrustedCatalogueDescriptor(
                profile,
                callableContract: new CallableContract(
                    new CallableSignature([], list),
                    CallableEffect.Read,
                    CallableIdempotency.Idempotent,
                    CallableRetrySafety.Safe)),
            new TrustedCatalogueDescriptor(prompt),
            new TrustedCatalogueDescriptor(
                activity,
                callableContract: new CallableContract(
                    new CallableSignature(
                        [new CallableParameter("value", integer)], integer),
                    CallableEffect.Read,
                    CallableIdempotency.Idempotent,
                    CallableRetrySafety.Safe)),
        ]);
        var admission = await new WorkflowAdmissionService(new WorkflowCompiler(
                catalogue,
                capabilityPolicy: new CapabilityGrantPolicy("policy/1", [])))
            .AdmitAsync(plan, cancellationToken: TestContext.Current.CancellationToken);
        admission.Succeeded.Should().BeTrue(string.Join("; ", admission.Diagnostics.Select(item => $"{item.Code}: {item.Message} path={item.Path} expected={item.Expected} actual={item.Actual}")));
        return new BaizeListFanOutFixture(admission, profile, prompt, fanOutPath);
    }

    private sealed class UppercaseActivity : IActivityExecutor
    {
        public ConcurrentBag<(string Activity, string Value)> Calls { get; } = [];
        public bool RootInputsWereWorkflowLists { get; private set; } = true;

        public ValueTask<ActivityExecutionResult> ExecuteAsync(
            ActivityExecutionRequest request,
            CancellationToken cancellationToken = default)
        {
            if (request.Activity.Name == "sample.uppercase")
                RootInputsWereWorkflowLists &= request.Arguments.Single(item => item.Name == "root").Value is ListRuntimeValue;
            var value = ((JsonRuntimeValue)request.Arguments.Single(item => item.Name == "value").Value).Value.GetString()!;
            Calls.Add((request.Activity.Name, value));
            var output = request.Activity.Name == "sample.uppercase"
                ? value.ToUpperInvariant()
                : value + "!";
            using var document = JsonDocument.Parse(JsonSerializer.Serialize(output));
            return ValueTask.FromResult(ActivityExecutionResult.Succeeded(RuntimeValue.FromJson(document.RootElement)));
        }
    }

    private sealed class ListItemActivity : IActivityExecutor
    {
        public int Calls { get; private set; }

        public ValueTask<ActivityExecutionResult> ExecuteAsync(
            ActivityExecutionRequest request,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            var value = request.Arguments.Single().Value;
            var integer = ((JsonRuntimeValue)value).Value.GetInt32();
            return ValueTask.FromResult(ActivityExecutionResult.Succeeded(
                RuntimeValue.FromJson(JsonSerializer.SerializeToElement(integer * 2))));
        }
    }

    private sealed class SingleListClient(string content) : ILlmClient, ILlmCompletionClient
    {
        public int Calls { get; private set; }

        public LlmEndpointCapabilities Capabilities { get; } = new()
        {
            NativeStructuredOutput = true,
            StructuredOutputViaTool = true,
            NativeToolCalling = true,
            ToolsWithStructuredOutput = true,
            StrictToolArguments = true,
        };

        public Task<LlmResponse> CompleteAsync(
            LlmRequest request,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new LlmResponse(content));
        }

        public async IAsyncEnumerable<LlmStreamEvent> StreamAsync(
            LlmRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new LlmStreamEvent(string.Empty);
            await Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Fanout_body_with_context_and_inference_executes_durably_per_item()
    {
        // R26: per-item staged work (e.g. contract/component design) needs
        // context and inference inside fan-out bodies.
        var text = new PrimitiveType(FuwenPrimitiveKind.String);
        var list = new ListType(text, 2);
        static ContentDigest Digest(char value) => new("sha256", "descriptor/v1", new string(value, 64));
        var contextDesc = new DescriptorReference(DescriptorKind.ContextProvider, "sample.context", "1", Digest('a'));
        var profile = new DescriptorReference(DescriptorKind.InferenceProfile, "sample.profile", "1", Digest('b'));
        var template = new DescriptorReference(DescriptorKind.PromptTemplate, "sample.prompt", "1", Digest('c'));
        var fanOutPath = StructuralNodeIdentity.Create("batch", "process");
        var cxPath = $"{fanOutPath}/$body/cx";
        var inferPath = $"{fanOutPath}/$body/infer";
        var returnPath = StructuralNodeIdentity.Create("batch", "return_result");
        var plan = new WorkflowPlanBuilder("batch", "1", list, list, "routing/1")
            .AddFanOut(new FanOutNode(
                "process", fanOutPath,
                new InputBinding([]),
                new FanOutItemBinding("item", text),
                new FanOutItemValueBinding([]),
                [
                    new ContextNode("cx", cxPath, contextDesc,
                        [new ArgumentBinding("request", new FanOutItemValueBinding([]))], text),
                    new InferenceNode("infer", inferPath, profile, template,
                        [new ArgumentBinding("request", new NodeOutputBinding(cxPath, []))], [], text,
                        [new ContextRequirement("cx", new NodeOutputBinding(cxPath, []), text)],
                        Protocol: CurrentInferenceFixture.OneCallProtocol),
                ],
                new NodeOutputBinding(inferPath, []),
                list,
                MaximumItems: 2,
                MaximumConcurrency: 2))
            .AddNode(new ReturnNode("return_result", returnPath, new NodeOutputBinding(fanOutPath, [])))
            .SetExecutionOrder(new WorkflowExecutionOrder([
                new WorkflowExecutionRegion("batch", [
                    new WorkflowExecutionPhase([fanOutPath]),
                    new WorkflowExecutionPhase([returnPath]),
                ]),
                new WorkflowExecutionRegion($"{fanOutPath}/$body", [
                    new WorkflowExecutionPhase([cxPath]),
                    new WorkflowExecutionPhase([inferPath]),
                ]),
            ]))
            .Build();
        var admission = await new WorkflowAdmissionService(new WorkflowCompiler(
                new InMemoryTrustedCatalogue([
                    new TrustedCatalogueDescriptor(contextDesc, callableContract: new CallableContract(
                        new CallableSignature([new CallableParameter("request", text)], text),
                        CallableEffect.Read, CallableIdempotency.Idempotent, CallableRetrySafety.Safe)),
                    new TrustedCatalogueDescriptor(profile, callableContract: new CallableContract(
                        new CallableSignature([new CallableParameter("request", text)], text),
                        CallableEffect.Read, CallableIdempotency.Idempotent, CallableRetrySafety.Safe)),
                    new TrustedCatalogueDescriptor(template),
                ]),
                capabilityPolicy: new CapabilityGrantPolicy("policy/1", [])))
            .AdmitAsync(plan, cancellationToken: TestContext.Current.CancellationToken);
        admission.Succeeded.Should().BeTrue(string.Join("; ", admission.Diagnostics.Select(static item => item.Message)));

        var context = new EchoFanOutContext();
        var inference = new EchoFanOutInference();
        var registration = await new FuwenZhinuWorkflowFactory(
                new InMemoryWorkflowDefinitionStore(),
                IdentityFor(admission),
                new FuwenZhinuExecutionPorts(new UnusedActivity(), context, CurrentInferenceFixture.WithPreflight(inference)))
            .CreateAsync("fuwen.fanout-inference", "1", admission, TestContext.Current.CancellationToken);
        var root = Path.Combine(Path.GetTempPath(), "penghou-fuwen-zhinu", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var store = new SqliteWorkflowStore(new ZhinuSqliteOptions { DatabasePath = Path.Combine(root, "workflow.db"), Pooling = false });
            await using var engine = new WorkflowEngine(store, registration.Register(new WorkflowRegistry()), new ZhinuOptions { PollInterval = TimeSpan.FromMilliseconds(5) });
            using var input = JsonDocument.Parse("[\"b\",\"a\"]");
            var runId = await engine.StartAsync("fuwen.fanout-inference", "1", input.RootElement.Clone(), cancellationToken: TestContext.Current.CancellationToken);
            await engine.ExecuteAsync(runId, TestContext.Current.CancellationToken);
            (await engine.WaitForCompletionAsync<JsonElement>(runId, cancellationToken: TestContext.Current.CancellationToken))
                .EnumerateArray().Select(item => item.GetString()).Should().Equal("b.ctx.inf", "a.ctx.inf");
            context.Calls.Should().Be(2);
            inference.Calls.Should().Be(2);
            inference.Requests.Should().HaveCount(2)
                .And.OnlyContain(request => request.ContextInputs.Count == 1 && request.ContextInputs[0].Name == "cx");
            inference.Requests.Select(request =>
                    ((JsonRuntimeValue)request.ContextInputs[0].Value).Value.GetString())
                .Should().BeEquivalentTo(["a.ctx", "b.ctx"]);
            inference.Requests.Select(request => request.ContextInputs[0].ContextSnapshot.SnapshotId)
                .Should().OnlyHaveUniqueItems();
            inference.Requests.Select(request => request.Invocation.EffectiveRequestFingerprint)
                .Should().OnlyHaveUniqueItems();

            await engine.ExecuteAsync(runId, TestContext.Current.CancellationToken);
            context.Calls.Should().Be(2);
            inference.Calls.Should().Be(2);
        }
        finally
        {
            DeleteDirectory(root);
        }
    }

    private sealed class EchoFanOutContext : IContextProvider
    {
        public int Calls { get; private set; }

        public ValueTask<ContextExecutionResult> ExecuteAsync(ContextExecutionRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            var input = ((JsonRuntimeValue)request.Arguments.Single().Value).Value.GetString()!;
            using var document = JsonDocument.Parse(JsonSerializer.Serialize(input + ".ctx"));
            var snapshot = new ContextSnapshotReference(request.Provider, $"snap-{Calls}",
                new ContentDigest("sha256", "request/v1", new string('c', 64)),
                new ContentDigest("sha256", "content/v1", new string('d', 64)), [],
                "policy/1", new ContextSnapshotBudgetEvidence(false, null, null, null, null), DateTimeOffset.UtcNow);
            return ValueTask.FromResult(ContextExecutionResult.Succeeded(RuntimeValue.FromJson(document.RootElement), snapshot));
        }
    }

    private sealed class EchoFanOutInference : IInferenceExecutor
    {
        public int Calls { get; private set; }
        public List<InferenceExecutionRequest> Requests { get; } = [];

        public ValueTask<InferenceExecutionResult> ExecuteAsync(InferenceExecutionRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            Requests.Add(request);
            var input = ((JsonRuntimeValue)request.Arguments.Single().Value).Value.GetString()!;
            using var document = JsonDocument.Parse(JsonSerializer.Serialize(input + ".inf"));
            return ValueTask.FromResult(InferenceExecutionResult.Succeeded(RuntimeValue.FromJson(document.RootElement)));
        }
    }

    private sealed record FanOutFixture(WorkflowAdmissionResult Admission, string FanOutPath);

    private sealed record BaizeListFanOutFixture(
        WorkflowAdmissionResult Admission,
        DescriptorReference Profile,
        DescriptorReference PromptTemplate,
        string FanOutPath);
}
