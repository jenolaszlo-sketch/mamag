using System.Text.Json;
using FluentAssertions;
using Mamag.Language;
using Mamag.Language.Compiler;

namespace Mamag.Language.Compiler.Tests;

public sealed class WorkflowCompilerTests
{
    [Fact]
    public void Builder_RequiresExplicitExecutionOrder()
    {
        var builder = new WorkflowPlanBuilder(
            "answer",
            "1",
            new PrimitiveType(FuwenPrimitiveKind.String),
            new PrimitiveType(FuwenPrimitiveKind.String),
            "routing/1");

        var act = () => builder.Build();

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*explicit execution order*");
    }

    [Fact]
    public void Builder_authors_typed_context_requirements_without_duplicating_provider_arguments()
    {
        var source = Fixture.CreatePlan();
        var context = source.Nodes.OfType<ContextNode>().Single();
        var inference = source.Nodes.OfType<InferenceNode>().Single();
        var nodes = source.Nodes.Select(node => node == inference
            ? inference with
            {
                ContextSnapshots = [],
                ContextRequirements = [new ContextRequirement("context", new NodeOutputBinding(context.StructuralPath, []), context.OutputType)],
            }
            : node).ToArray();
        var builder = new WorkflowPlanBuilder(
            source.Name,
            source.Revision,
            source.InputType,
            source.OutputType,
            source.RoutingPolicyRevision)
            .SetExecutionOrder(source.ExecutionOrder!);
        foreach (var schema in source.Schemas)
            builder.AddSchema(schema);
        foreach (var node in nodes)
            builder.AddNode(node);

        var plan = builder.Build();

        plan.IrVersion.Should().Be(FuwenContracts.IrVersion);
        plan.Nodes.OfType<InferenceNode>().Single().ContextRequirements.Should().ContainSingle();
        WorkflowPlanIdentity.GetCanonicalBytes(plan).Should().NotBeEmpty();
    }

    [Fact]
    public void Compiler_accepts_typed_context_requirement()
    {
        var source = Fixture.CreatePlan();
        var context = source.Nodes.OfType<ContextNode>().Single();
        var inference = source.Nodes.OfType<InferenceNode>().Single();
        var plan = source with
        {
            Nodes = source.Nodes.Select(node => node == inference
                ? inference with
                {
                    ContextSnapshots = [],
                    ContextRequirements = [new ContextRequirement("context", new NodeOutputBinding(context.StructuralPath, []), context.OutputType)],
                }
                : node).ToArray(),
        };

        var result = new WorkflowCompiler(Fixture.CreateCatalogue(plan), capabilityPolicy: CapabilityGrantPolicy.AllowAll)
            .Compile(plan, cancellationToken: TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeTrue();
        result.Definition.Should().NotBeNull();
    }

    [Fact]
    public void Binding_validator_reports_context_requirement_duplicate_diagnostic()
    {
        var plan = CreateBindingPlan(requirements => [requirements[0], requirements[0] with { Source = new NodeOutputBinding("answer/context", []) }]);
        var diagnostics = ValidateBindings(plan);

        diagnostics.Should().Contain(d => d.Code == CompilerDiagnosticCodes.ContextRequirementInvalid);
    }

    [Fact]
    public void Binding_validator_reports_context_requirement_source_diagnostic()
    {
        var plan = CreateBindingPlan(requirements => [requirements[0] with { Source = new NodeOutputBinding("answer/validate", []) }]);
        var diagnostics = ValidateBindings(plan);

        diagnostics.Should().Contain(d => d.Code == CompilerDiagnosticCodes.ContextRequirementSourceInvalid);
    }

    [Fact]
    public void Binding_validator_reports_context_requirement_type_diagnostic()
    {
        var plan = CreateBindingPlan(requirements => [requirements[0] with { ExpectedType = new PrimitiveType(FuwenPrimitiveKind.Boolean) }]);
        var diagnostics = ValidateBindings(plan);

        diagnostics.Should().Contain(d => d.Code == CompilerDiagnosticCodes.ContextRequirementTypeMismatch);
    }

    private static IReadOnlyList<CompilerDiagnostic> ValidateBindings(WorkflowPlan plan)
    {
        var catalogue = Fixture.CreateCatalogue(plan);
        var descriptors = catalogue.Descriptors.ToDictionary(static descriptor => descriptor.Descriptor);
        return WorkflowBindingValidator.Validate(plan, descriptors);
    }

    private static WorkflowPlan CreateBindingPlan(Func<IReadOnlyList<ContextRequirement>, IReadOnlyList<ContextRequirement>> transform)
    {
        var source = Fixture.CreatePlan();
        var context = source.Nodes.OfType<ContextNode>().Single();
        var inference = source.Nodes.OfType<InferenceNode>().Single();
        var requirements = new[] { new ContextRequirement("context", new NodeOutputBinding(context.StructuralPath, []), context.OutputType) };
        return source with
        {
            Nodes = source.Nodes.Select(node => node == inference
                ? inference with { ContextSnapshots = [], ContextRequirements = transform(requirements) }
                : node).ToArray(),
        };
    }

    [Fact]
    public void CoreValidation_RejectsUndefinedPrimitiveKind()
    {
        var plan = Fixture.CreatePlan() with
        {
            InputType = new PrimitiveType((FuwenPrimitiveKind)999),
            OutputType = new PrimitiveType((FuwenPrimitiveKind)999),
        };

        var act = () => WorkflowPlanValidator.Validate(plan);

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void Compiler_RejectsUndefinedPrimitiveKindAtSnapshotBoundary()
    {
        var plan = Fixture.CreatePlan() with
        {
            InputType = new PrimitiveType((FuwenPrimitiveKind)999),
            OutputType = new PrimitiveType((FuwenPrimitiveKind)999),
        };

        var result = new WorkflowCompiler(Fixture.CreateCatalogue(), capabilityPolicy: CapabilityGrantPolicy.AllowAll)
            .Compile(plan, cancellationToken: TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeFalse();
        result.Definition.Should().BeNull();
        result.Diagnostics.Should().Contain(d => d.Code == CompilerDiagnosticCodes.SemanticValidationFailed);
    }

    [Fact]
    public void Compiler_ValidatesIso8601DurationLiteralsConsistently()
    {
        using var validDocument = JsonDocument.Parse("\"PT1H\"");
        var source = Fixture.CreatePlan();
        var valid = source with
        {
            OutputType = new PrimitiveType(FuwenPrimitiveKind.Duration),
            Nodes = source.Nodes.Select(node => node is ReturnNode value
                ? value with { Value = new LiteralBinding(validDocument.RootElement.Clone()) }
                : node).ToArray(),
        };

        new WorkflowCompiler(Fixture.CreateCatalogue(), capabilityPolicy: CapabilityGrantPolicy.AllowAll)
            .Compile(valid, cancellationToken: TestContext.Current.CancellationToken)
            .Succeeded.Should().BeTrue();

        using var invalidDocument = JsonDocument.Parse("\"not-a-duration\"");
        var invalid = valid with
        {
            Nodes = valid.Nodes.Select(node => node is ReturnNode value
                ? value with { Value = new LiteralBinding(invalidDocument.RootElement.Clone()) }
                : node).ToArray(),
        };

        var result = new WorkflowCompiler(Fixture.CreateCatalogue(), capabilityPolicy: CapabilityGrantPolicy.AllowAll)
            .Compile(invalid, cancellationToken: TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeFalse();
        result.Diagnostics.Should().Contain(d => d.Code == CompilerDiagnosticCodes.SemanticValidationFailed);
    }

    [Theory]
    [InlineData("high", true)]
    [InlineData("unknown", false)]
    public void Compiler_ValidatesEnumLiteralValuesAgainstTrustedSchema(string value, bool valid)
    {
        var source = Fixture.CreatePlan();
        var severity = Fixture.Descriptor(DescriptorKind.Schema, "sample.severity");
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(value));
        var activity = source.Nodes.OfType<ActivityNode>().Single();
        var plan = source with
        {
            Schemas = [
                .. source.Schemas,
                new EnumSchemaDefinition(severity, [new EnumMember("High", "high"), new EnumMember("Low", "low")]),
            ],
            CatalogueBindings = [.. source.CatalogueBindings, severity],
            Nodes = source.Nodes.Select(node => node is ActivityNode activityNode
                ? activityNode with { Arguments = [new ArgumentBinding("answer", new LiteralBinding(document.RootElement.Clone()))] }
                : node).ToArray(),
        };

        var result = new WorkflowCompiler(
            Fixture.CreateCatalogue(
                plan,
                transformCallable: (descriptor, contract) => descriptor.Equals(activity.Activity)
                    ? new CallableContract(
                        new CallableSignature(
                            [new CallableParameter("answer", new NamedTypeReference(severity))],
                            contract!.Signature.OutputType),
                        contract.Effect,
                        contract.Idempotency,
                        contract.RetrySafety)
                    : contract),
            capabilityPolicy: CapabilityGrantPolicy.AllowAll)
            .Compile(plan, cancellationToken: TestContext.Current.CancellationToken);

        result.Succeeded.Should().Be(valid);
        if (!valid)
            result.Diagnostics.Should().Contain(d => d.Code == CompilerDiagnosticCodes.CallableArgumentTypeMismatch);
    }

    [Fact]
    public void Compiler_AccountsForLiteralStringBytesBeforeCatalogueResolution()
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(new string('x', 1_200_000)));
        var source = Fixture.CreatePlan();
        var plan = source with
        {
            Nodes = source.Nodes.Select(node => node is InferenceNode value
                ? value with { Arguments = [new ArgumentBinding("request", new LiteralBinding(document.RootElement.Clone()))] }
                : node).ToArray(),
        };

        var result = new WorkflowCompiler(Fixture.CreateCatalogue(), capabilityPolicy: CapabilityGrantPolicy.AllowAll)
            .Compile(plan, cancellationToken: TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeFalse();
        result.Usage.StringBytes.Should().BeGreaterThan(1_048_576);
        result.Diagnostics.Should().Contain(d => d.Code == CompilerDiagnosticCodes.BudgetStringBytesExceeded);
    }

    [Fact]
    public void Compiler_NormalizesOversizedCanonicalDefinitionToDiagnostic()
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(new string('x', 4_500_000)));
        var source = Fixture.CreatePlan();
        var plan = source with
        {
            Nodes = source.Nodes.Select(node => node is InferenceNode value
                ? value with { Arguments = [new ArgumentBinding("request", new LiteralBinding(document.RootElement.Clone()))] }
                : node).ToArray(),
        };
        var budget = new CompilationBudget(maxStringBytes: 8_000_000);

        var result = new WorkflowCompiler(Fixture.CreateCatalogue(), budget, CapabilityGrantPolicy.AllowAll)
            .Compile(plan, cancellationToken: TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeFalse();
        result.Definition.Should().BeNull();
        result.Diagnostics.Should().Contain(d => d.Code == CompilerDiagnosticCodes.CanonicalDefinitionTooLarge);
    }

    [Fact]
    public void Compiler_NormalizesCatalogueProviderFaults()
    {
        var result = new WorkflowCompiler(new FaultingCatalogue(), capabilityPolicy: CapabilityGrantPolicy.AllowAll)
            .Compile(Fixture.CreatePlan(), cancellationToken: TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeFalse();
        result.Diagnostics.Should().Contain(d => d.Code == CompilerDiagnosticCodes.CatalogueResolutionInvalidResult);
    }

    [Fact]
    public void Compiler_CompilesCanonicalDefinition()
    {
        var plan = Fixture.CreatePlan();
        var compiler = new WorkflowCompiler(
            Fixture.CreateCatalogue(),
            capabilityPolicy: CapabilityGrantPolicy.AllowAll);

        var result = compiler.Compile(plan, cancellationToken: TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeTrue();
        result.Definition.Should().NotBeNull();
        result.Definition!.ExecutionFingerprint.Should().Be(WorkflowPlanIdentity.ComputeExecutionFingerprint(plan));
        result.Plan.Should().NotBeSameAs(plan);
    }

    [Fact]
    public void Builder_CompilesSuccessfullyAndFreezesCallerOwnedCollections()
    {
        var source = Fixture.CreatePlan();
        var requestSchema = (ObjectSchemaDefinition)source.Schemas[0];
        var fields = requestSchema.Fields.ToList();
        var schemas = new List<ResolvedSchemaDefinition>
        {
            new ObjectSchemaDefinition(requestSchema.Descriptor, fields),
            source.Schemas[1],
        };
        var nodes = source.Nodes.ToList();
        using var document = JsonDocument.Parse("\"caller-owned\"");
        var inference = (InferenceNode)nodes.Single(node => node is InferenceNode);
        nodes[nodes.IndexOf(inference)] = inference with
        {
            Arguments = [new ArgumentBinding("request", new LiteralBinding(document.RootElement))],
        };
        var phasePaths = new List<string> { source.Nodes[0].StructuralPath };
        var order = new WorkflowExecutionOrder([
            new WorkflowExecutionRegion("answer", [
                new WorkflowExecutionPhase(phasePaths),
                new WorkflowExecutionPhase([source.Nodes[1].StructuralPath]),
                new WorkflowExecutionPhase([source.Nodes[2].StructuralPath]),
                new WorkflowExecutionPhase([source.Nodes[3].StructuralPath]),
            ]),
        ]);
        var builder = new WorkflowPlanBuilder(
            source.Name,
            source.Revision,
            source.InputType,
            source.OutputType,
            source.RoutingPolicyRevision);
        foreach (var schema in schemas)
            builder.AddSchema(schema);
        foreach (var node in nodes)
            builder.AddNode(node);
        builder.SetExecutionOrder(order);

        var built = builder.Build();
        var fingerprint = WorkflowPlanIdentity.ComputeExecutionFingerprint(built);

        fields[0] = new SchemaField("mutated", new PrimitiveType(FuwenPrimitiveKind.Boolean));
        nodes.Clear();
        phasePaths[0] = "answer/mutated";
        document.Dispose();

        WorkflowPlanIdentity.ComputeExecutionFingerprint(built).Should().Be(fingerprint);
        built.Schemas[0].Should().BeOfType<ObjectSchemaDefinition>()
            .Which.Fields.Should().ContainSingle(field => field.Name == "question");
        ((InferenceNode)built.Nodes[1]).Arguments[0].Value.Should().BeOfType<LiteralBinding>();
        new WorkflowCompiler(Fixture.CreateCatalogue(), capabilityPolicy: CapabilityGrantPolicy.AllowAll)
            .Compile(built, cancellationToken: TestContext.Current.CancellationToken)
            .Succeeded.Should().BeTrue();
    }

    [Fact]
    public void Builder_RejectsConflictingDescriptorPins()
    {
        var source = Fixture.CreatePlan();
        var conflict = source.CatalogueBindings[0] with
        {
            ContentDigest = new ContentDigest("sha256", "descriptor/v1", new string('b', 64)),
        };
        var builder = new WorkflowPlanBuilder(
            source.Name,
            source.Revision,
            source.InputType,
            source.OutputType,
            source.RoutingPolicyRevision)
            .AddCatalogueBinding(source.CatalogueBindings[0])
            .AddCatalogueBinding(conflict);

        var act = () => builder.Build();

        act.Should().Throw<ArgumentException>().WithMessage("*conflicting digests*");
    }

    [Fact]
    public void Compiler_RejectsUnknownBindingWithoutCreatingDefinition()
    {
        var plan = Fixture.CreatePlan() with
        {
            Nodes = Fixture.CreatePlan().Nodes.Select(node => node is ReturnNode @return
                ? @return with { Value = new NodeOutputBinding("answer/missing", []) }
                : node).ToArray(),
        };
        var compiler = new WorkflowCompiler(Fixture.CreateCatalogue());

        var result = compiler.Compile(plan, cancellationToken: TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeFalse();
        result.Definition.Should().BeNull();
        result.Diagnostics.Should().Contain(d => d.Code == CompilerDiagnosticCodes.BindingReferenceInvalid);
    }

    [Fact]
    public void Compiler_RejectsForgedCapabilityAndMissingGrant()
    {
        var descriptor = Fixture.Descriptor(DescriptorKind.Activity, "sample.validate");
        var catalogue = Fixture.CreateCatalogue(required: new CapabilityRequirement("write"));
        var forged = Fixture.CreatePlan() with
        {
            CapabilityManifest = new CapabilityManifest([new CapabilityRequirement("forged")]),
        };

        var forgedResult = new WorkflowCompiler(catalogue, capabilityPolicy: CapabilityGrantPolicy.AllowAll).Compile(forged, cancellationToken: TestContext.Current.CancellationToken);
        forgedResult.Diagnostics.Should().Contain(d => d.Code == CompilerDiagnosticCodes.CapabilityManifestMismatch);

        var declared = Fixture.CreatePlan() with { CapabilityManifest = new CapabilityManifest([new CapabilityRequirement("write")]) };
        var missingGrant = new WorkflowCompiler(catalogue).Compile(declared, cancellationToken: TestContext.Current.CancellationToken);
        missingGrant.Diagnostics.Should().Contain(d => d.Code == CompilerDiagnosticCodes.CapabilityNotGranted);
        descriptor.Should().NotBeNull();
    }

    [Fact]
    public void Compiler_RejectsCallerSchemaThatDiffersFromTrustedPayload()
    {
        var trustedPlan = Fixture.CreatePlan();
        var falsified = trustedPlan with
        {
            Schemas = [
                new ObjectSchemaDefinition(
                    trustedPlan.Schemas[0].Descriptor,
                    [new SchemaField("forged", new PrimitiveType(FuwenPrimitiveKind.String))]),
                trustedPlan.Schemas[1],
            ],
        };

        var result = new WorkflowCompiler(
            Fixture.CreateCatalogue(trustedPlan),
            capabilityPolicy: CapabilityGrantPolicy.AllowAll)
            .Compile(falsified, cancellationToken: TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeFalse();
        result.Definition.Should().BeNull();
        result.Diagnostics.Should().Contain(d => d.Code == CompilerDiagnosticCodes.CatalogueSchemaMismatch);
    }

    [Fact]
    public void Compiler_RejectsSchemaDescriptorWithoutTrustedPayload()
    {
        var plan = Fixture.CreatePlan();

        var result = new WorkflowCompiler(
            Fixture.CreateCatalogue(plan, omitSchemaPayload: true),
            capabilityPolicy: CapabilityGrantPolicy.AllowAll)
            .Compile(plan, cancellationToken: TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeFalse();
        result.Diagnostics.Should().Contain(d => d.Code == CompilerDiagnosticCodes.CatalogueSchemaPayloadMissing);
    }

    [Fact]
    public void Compiler_RequiresExactCapabilityAssertionSet()
    {
        var plan = Fixture.CreatePlan() with
        {
            CapabilityManifest = new CapabilityManifest([]),
        };
        var catalogue = Fixture.CreateCatalogue(plan, required: new CapabilityRequirement("read"));

        var missing = new WorkflowCompiler(catalogue, capabilityPolicy: CapabilityGrantPolicy.AllowAll)
            .Compile(plan, cancellationToken: TestContext.Current.CancellationToken);
        missing.Diagnostics.Should().Contain(d => d.Code == CompilerDiagnosticCodes.CapabilityManifestMismatch);

        var extra = plan with
        {
            CapabilityManifest = new CapabilityManifest([new CapabilityRequirement("extra")]),
        };
        var extraResult = new WorkflowCompiler(catalogue, capabilityPolicy: CapabilityGrantPolicy.AllowAll)
            .Compile(extra, cancellationToken: TestContext.Current.CancellationToken);
        extraResult.Diagnostics.Should().Contain(d => d.Code == CompilerDiagnosticCodes.CapabilityManifestMismatch);
    }

    [Fact]
    public void Compiler_RejectsBudgetBeforeCatalogueResolution()
    {
        var compiler = new WorkflowCompiler(
            Fixture.CreateCatalogue(),
            new CompilationBudget(maxWorkflowNodes: 1),
            CapabilityGrantPolicy.AllowAll);

        var result = compiler.Compile(Fixture.CreatePlan(), cancellationToken: TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeFalse();
        result.Diagnostics.Should().Contain(d => d.Code == CompilerDiagnosticCodes.BudgetWorkflowNodesExceeded);
        result.Usage.CatalogueLookups.Should().Be(0);
    }

    [Fact]
    public void Compiler_BoundsSchemaReferenceTraversalBeforeCatalogueResolution()
    {
        var source = Fixture.CreatePlan();
        var descriptors = Enumerable.Range(0, CatalogueContractValidation.MaximumSchemaDepth + 2)
            .Select(index => Fixture.Descriptor(DescriptorKind.Schema, $"sample.chain.{index:D3}"))
            .ToArray();
        var schemas = descriptors.Select((descriptor, index) =>
            new ObjectSchemaDefinition(
                descriptor,
                index == descriptors.Length - 1
                    ? [new SchemaField("value", new PrimitiveType(FuwenPrimitiveKind.String))]
                    : [new SchemaField("next", new NamedTypeReference(descriptors[index + 1]))]))
            .ToArray();
        var plan = source with
        {
            Schemas = [.. source.Schemas, .. schemas],
            CatalogueBindings = [.. source.CatalogueBindings, .. descriptors],
        };

        var result = new WorkflowCompiler(Fixture.CreateCatalogue(), capabilityPolicy: CapabilityGrantPolicy.AllowAll)
            .Compile(plan, cancellationToken: TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeFalse();
        result.Diagnostics.Should().Contain(d => d.Code == CompilerDiagnosticCodes.BudgetSchemaDepthExceeded);
        result.Usage.SchemaDepth.Should().Be(CatalogueContractValidation.MaximumSchemaDepth + 1);
        result.Usage.CatalogueLookups.Should().Be(0);
    }

    [Fact]
    public void Compiler_RejectsCombinedPlanAndTrustedMetadataBudgetBeforeDefinitionCreation()
    {
        var plan = Fixture.CreatePlan();
        var catalogue = Fixture.CreateCatalogue(plan);
        var baseline = new WorkflowCompiler(catalogue, capabilityPolicy: CapabilityGrantPolicy.AllowAll)
            .Compile(plan, cancellationToken: TestContext.Current.CancellationToken);
        var localUsage = PlanUsage.Count(plan);
        var metadataBytes = baseline.Usage.StringBytes - localUsage.StringBytes;
        metadataBytes.Should().BePositive();
        var budget = new CompilationBudget(
            maxStringBytes: checked(localUsage.StringBytes + metadataBytes - 1));

        var result = new WorkflowCompiler(catalogue, budget, CapabilityGrantPolicy.AllowAll)
            .Compile(plan, cancellationToken: TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeFalse();
        result.Definition.Should().BeNull();
        result.Usage.CatalogueLookups.Should().BePositive();
        result.Diagnostics.Should().Contain(d => d.Code == CompilerDiagnosticCodes.BudgetStringBytesExceeded);
    }

    [Fact]
    public void Compiler_RequiresTrustedCallableMetadata()
    {
        var plan = Fixture.CreatePlan();
        var activity = plan.Nodes.OfType<ActivityNode>().Single();
        var catalogue = Fixture.CreateCatalogue(
            omitCallable: activity.Activity);

        var result = new WorkflowCompiler(catalogue, capabilityPolicy: CapabilityGrantPolicy.AllowAll)
            .Compile(plan, cancellationToken: TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeFalse();
        result.Diagnostics.Should().Contain(d => d.Code == CompilerDiagnosticCodes.CatalogueCallableContractMissing);
    }

    [Fact]
    public void Compiler_RequiresExactCallableArgumentNamesAndTypes()
    {
        var plan = Fixture.CreatePlan();
        var activity = plan.Nodes.OfType<ActivityNode>().Single();
        using var number = JsonDocument.Parse("1");
        var changed = plan with
        {
            Nodes = plan.Nodes.Select(node => node == activity
                ? activity with
                {
                    Arguments =
                    [
                        new ArgumentBinding("other", new LiteralBinding(number.RootElement.Clone())),
                    ],
                }
                : node).ToArray(),
        };

        var result = new WorkflowCompiler(Fixture.CreateCatalogue(), capabilityPolicy: CapabilityGrantPolicy.AllowAll)
            .Compile(changed, cancellationToken: TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeFalse();
        result.Diagnostics.Should().Contain(d => d.Code == CompilerDiagnosticCodes.CallableArgumentMissing);
        result.Diagnostics.Should().Contain(d => d.Code == CompilerDiagnosticCodes.CallableArgumentUnknown);
    }

    [Fact]
    public void Compiler_RejectsCallableOutputTypeMismatch()
    {
        var plan = Fixture.CreatePlan();
        var activity = plan.Nodes.OfType<ActivityNode>().Single();
        var changed = plan with
        {
            Nodes = plan.Nodes.Select(node => node == activity
                ? activity with { OutputType = new PrimitiveType(FuwenPrimitiveKind.String) }
                : node).ToArray(),
        };

        var result = new WorkflowCompiler(Fixture.CreateCatalogue(), capabilityPolicy: CapabilityGrantPolicy.AllowAll)
            .Compile(changed, cancellationToken: TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeFalse();
        result.Diagnostics.Should().Contain(d => d.Code == CompilerDiagnosticCodes.CallableOutputTypeMismatch);
    }

    [Fact]
    public void Compiler_RejectsCallableArgumentTypeMismatch()
    {
        var plan = Fixture.CreatePlan();
        var activity = plan.Nodes.OfType<ActivityNode>().Single();
        using var text = JsonDocument.Parse("\"not-an-answer\"");
        var changed = plan with
        {
            Nodes = plan.Nodes.Select(node => node == activity
                ? activity with
                {
                    Arguments =
                    [
                        new ArgumentBinding("answer", new LiteralBinding(text.RootElement.Clone())),
                    ],
                }
                : node).ToArray(),
        };

        var result = new WorkflowCompiler(Fixture.CreateCatalogue(), capabilityPolicy: CapabilityGrantPolicy.AllowAll)
            .Compile(changed, cancellationToken: TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeFalse();
        result.Diagnostics.Should().Contain(d => d.Code == CompilerDiagnosticCodes.CallableArgumentTypeMismatch);
    }

    [Theory]
    [InlineData("""{"question":"why?"}""", true)]
    [InlineData("""{"question":"why?","extra":1}""", false)]
    [InlineData("""{"question":42}""", false)]
    [InlineData("""{}""", false)]
    [InlineData("""["question"]""", false)]
    public void Compiler_MatchesObjectLiteralsAgainstNamedObjectSchemas(string literal, bool valid)
    {
        // R24: inline object literals must satisfy named object schemas
        // field-wise (required presence, recursive matching, no unknown fields).
        var plan = Fixture.CreatePlan();
        var context = plan.Nodes.OfType<ContextNode>().Single();
        using var document = JsonDocument.Parse(literal);
        var changed = plan with
        {
            Nodes = plan.Nodes.Select(node => node == context
                ? context with
                {
                    Arguments = [new ArgumentBinding("request", new LiteralBinding(document.RootElement.Clone()))],
                }
                : node).ToArray(),
        };

        var result = new WorkflowCompiler(Fixture.CreateCatalogue(), capabilityPolicy: CapabilityGrantPolicy.AllowAll)
            .Compile(changed, cancellationToken: TestContext.Current.CancellationToken);

        result.Succeeded.Should().Be(valid);
        if (!valid)
            result.Diagnostics.Should().Contain(d => d.Code == CompilerDiagnosticCodes.CallableArgumentTypeMismatch);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Compiler_AcceptsOmittedOrExplicitNullOptionalCallableParameter(bool supply)
    {
        // R25: OptionalType-typed signature parameters may be omitted at
        // call sites; required parameters still must be supplied.
        var plan = Fixture.CreatePlan();
        var inference = plan.Nodes.OfType<InferenceNode>().Single();
        var changed = plan with
        {
            Nodes = plan.Nodes.Select(node => node == inference
                ? inference with
                {
                    Arguments = supply
                        ? [
                            new ArgumentBinding("request", new LiteralBinding(JsonDocument.Parse("\"hello\"").RootElement.Clone())),
                            new ArgumentBinding("previousFailure", new LiteralBinding(JsonDocument.Parse("null").RootElement.Clone())),
                        ]
                        : [new ArgumentBinding("request", new LiteralBinding(JsonDocument.Parse("\"hello\"").RootElement.Clone()))],
                }
                : node).ToArray(),
        };
        var catalogue = Fixture.CreateCatalogue(
            transformCallable: (descriptor, contract) => descriptor.Equals(inference.Profile)
                ? contract! with
                {
                    Signature = contract.Signature with
                    {
                        Parameters =
                        [
                            new CallableParameter("request", new PrimitiveType(FuwenPrimitiveKind.String)),
                            new CallableParameter("previousFailure", new OptionalType(new PrimitiveType(FuwenPrimitiveKind.String))),
                        ],
                    },
                }
                : contract);

        var result = new WorkflowCompiler(catalogue, capabilityPolicy: CapabilityGrantPolicy.AllowAll)
            .Compile(changed, cancellationToken: TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeTrue(
            string.Join("; ", result.Diagnostics.Select(d => $"{d.Code}:{d.Message}")));
    }

    [Fact]
    public void Compiler_RejectsOmittedRequiredCallableParameter()
    {
        var plan = Fixture.CreatePlan();
        var inference = plan.Nodes.OfType<InferenceNode>().Single();
        var catalogue = Fixture.CreateCatalogue(
            transformCallable: (descriptor, contract) => descriptor.Equals(inference.Profile)
                ? contract! with
                {
                    Signature = contract.Signature with
                    {
                        Parameters =
                        [
                            new CallableParameter("request", new PrimitiveType(FuwenPrimitiveKind.String)),
                            new CallableParameter("extra", new PrimitiveType(FuwenPrimitiveKind.String)),
                        ],
                    },
                }
                : contract);

        var result = new WorkflowCompiler(catalogue, capabilityPolicy: CapabilityGrantPolicy.AllowAll)
            .Compile(plan, cancellationToken: TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeFalse();
        result.Diagnostics.Should().Contain(d => d.Code == CompilerDiagnosticCodes.CallableArgumentMissing);
    }

    [Fact]
    public void Compiler_RejectsLoopStateBinding_in_repeat_initial_state()
    {
        // R27: the initial state is evaluated before the first iteration,
        // so loop-state bindings stay body-only even though outer outputs
        // are now accepted as seeds.
        var str = new PrimitiveType(FuwenPrimitiveKind.String);
        var activity = Fixture.Descriptor(DescriptorKind.Activity, "sample.step");
        var loopPath = StructuralNodeIdentity.Create("demo", "loop1");
        var stepPath = loopPath + "/$body/step";
        var returnPath = StructuralNodeIdentity.Create("demo", "return_result");
        var plan = new WorkflowPlanBuilder("demo", "1", str, str, "routing/1")
            .AddNode(new RepeatNode(
                "loop1", loopPath, 3, str,
                new LoopStateBinding([]),
                [new ActivityNode("step", stepPath, activity, [new ArgumentBinding("value", new LoopStateBinding([]))], str)],
                new NodeOutputBinding(stepPath, []),
                new ConditionExpression(ConditionOperator.Equal,
                    new LoopIterationBinding([]),
                    new LiteralBinding(JsonDocument.Parse("3").RootElement.Clone())),
                str))
            .AddNode(new ReturnNode("return_result", returnPath, new NodeOutputBinding(loopPath, [])))
            .SetExecutionOrder(new WorkflowExecutionOrder([
                new WorkflowExecutionRegion("demo", [new WorkflowExecutionPhase([loopPath]), new WorkflowExecutionPhase([returnPath])]),
                new WorkflowExecutionRegion("demo/loop1/$body", [new WorkflowExecutionPhase([stepPath])]),
            ]))
            .Build();

        var result = new WorkflowCompiler(
                new InMemoryTrustedCatalogue([
                    new TrustedCatalogueDescriptor(activity, callableContract: new CallableContract(
                        new CallableSignature([new CallableParameter("value", str)], str),
                        CallableEffect.Read, CallableIdempotency.Idempotent, CallableRetrySafety.Safe)),
                ]),
                capabilityPolicy: CapabilityGrantPolicy.AllowAll)
            .Compile(plan, cancellationToken: TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeFalse();
        result.Diagnostics.Should().Contain(d => d.Code == CompilerDiagnosticCodes.BindingReferenceInvalid);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Compiler_RejectsStructuralContainerForScalarCallableParameter(bool useList)
    {
        var plan = Fixture.CreatePlan();
        var inference = plan.Nodes.OfType<InferenceNode>().Single();
        Binding invalid = useList
            ? new ListBinding([])
            : new ObjectBinding(new Dictionary<string, Binding>());
        var changed = plan with
        {
            Nodes = plan.Nodes.Select(node => node == inference
                ? inference with { Arguments = [new ArgumentBinding("request", invalid)] }
                : node).ToArray(),
        };

        var result = new WorkflowCompiler(Fixture.CreateCatalogue(), capabilityPolicy: CapabilityGrantPolicy.AllowAll)
            .Compile(changed, cancellationToken: TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeFalse();
        result.Diagnostics.Should().Contain(d => d.Code == CompilerDiagnosticCodes.CallableArgumentTypeMismatch);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Compiler_AcceptsStructuralContainerForJsonCallableParameter(bool useList)
    {
        var plan = Fixture.CreatePlan();
        var inference = plan.Nodes.OfType<InferenceNode>().Single();
        Binding value = useList
            ? new ListBinding([])
            : new ObjectBinding(new Dictionary<string, Binding>());
        var changed = plan with
        {
            Nodes = plan.Nodes.Select(node => node == inference
                ? inference with { Arguments = [new ArgumentBinding("request", value)] }
                : node).ToArray(),
        };
        var catalogue = Fixture.CreateCatalogue(
            transformCallable: (descriptor, contract) => descriptor.Equals(inference.Profile)
                ? contract! with
                {
                    Signature = contract.Signature with
                    {
                        Parameters = [new CallableParameter("request", new PrimitiveType(FuwenPrimitiveKind.Json))],
                    },
                }
                : contract);

        var result = new WorkflowCompiler(catalogue, capabilityPolicy: CapabilityGrantPolicy.AllowAll)
            .Compile(changed, cancellationToken: TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeTrue();
    }

    [Theory]
    [InlineData(CallableEffect.None)]
    [InlineData(CallableEffect.Read)]
    [InlineData(CallableEffect.Write)]
    public void Compiler_AcceptsConservativeCallableEffects(CallableEffect effect)
    {
        var plan = Fixture.CreatePlan();
        var activity = plan.Nodes.OfType<ActivityNode>().Single();
        var catalogue = Fixture.CreateCatalogue(
            transformCallable: (descriptor, contract) => descriptor.Equals(activity.Activity)
                ? contract! with { Effect = effect }
                : contract);

        var result = new WorkflowCompiler(catalogue, capabilityPolicy: CapabilityGrantPolicy.AllowAll)
            .Compile(plan, cancellationToken: TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeTrue();
    }

    [Fact]
    public void Compiler_AcceptsIntegralJsonForNumberParameter()
    {
        var plan = Fixture.CreatePlan();
        var inference = plan.Nodes.OfType<InferenceNode>().Single();
        using var number = JsonDocument.Parse("1");
        var changed = plan with
        {
            Nodes = plan.Nodes.Select(node => node == inference
                ? inference with
                {
                    Arguments =
                    [
                        new ArgumentBinding("request", new LiteralBinding(number.RootElement.Clone())),
                    ],
                }
                : node).ToArray(),
        };
        var catalogue = Fixture.CreateCatalogue(
            transformCallable: (descriptor, contract) => descriptor.Equals(inference.Profile)
                ? contract! with
                {
                    Signature = contract.Signature with
                    {
                        Parameters =
                        [
                            new CallableParameter("request", new PrimitiveType(FuwenPrimitiveKind.Number)),
                        ],
                    },
                }
                : contract);

        var result = new WorkflowCompiler(catalogue, capabilityPolicy: CapabilityGrantPolicy.AllowAll)
            .Compile(changed, cancellationToken: TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeTrue();
    }

    [Theory]
    [InlineData(CallableEffect.External, CallableIdempotency.Idempotent, CallableRetrySafety.Safe, CompilerDiagnosticCodes.CallableEffectRejected)]
    [InlineData(CallableEffect.Destructive, CallableIdempotency.Idempotent, CallableRetrySafety.Safe, CompilerDiagnosticCodes.CallableEffectRejected)]
    [InlineData(CallableEffect.Read, CallableIdempotency.IdempotentWithKey, CallableRetrySafety.Safe, CompilerDiagnosticCodes.CallableRetryRejected)]
    [InlineData(CallableEffect.Read, CallableIdempotency.NonIdempotent, CallableRetrySafety.Safe, CompilerDiagnosticCodes.CallableRetryRejected)]
    [InlineData(CallableEffect.Read, CallableIdempotency.Unknown, CallableRetrySafety.Safe, CompilerDiagnosticCodes.CallableRetryRejected)]
    [InlineData(CallableEffect.Read, CallableIdempotency.Idempotent, CallableRetrySafety.Unsafe, CompilerDiagnosticCodes.CallableRetryRejected)]
    [InlineData(CallableEffect.Read, CallableIdempotency.Idempotent, CallableRetrySafety.HostControlled, CompilerDiagnosticCodes.CallableRetryRejected)]
    [InlineData(CallableEffect.Read, CallableIdempotency.Idempotent, CallableRetrySafety.Unknown, CompilerDiagnosticCodes.CallableRetryRejected)]
    public void Compiler_RejectsUnsafeCallableContracts(
        CallableEffect effect,
        CallableIdempotency idempotency,
        CallableRetrySafety retrySafety,
        string expectedCode)
    {
        var plan = Fixture.CreatePlan();
        var activity = plan.Nodes.OfType<ActivityNode>().Single();
        var catalogue = Fixture.CreateCatalogue(
            transformCallable: (descriptor, contract) => descriptor.Equals(activity.Activity)
                ? contract! with { Effect = effect, Idempotency = idempotency, RetrySafety = retrySafety }
                : contract);

        var result = new WorkflowCompiler(catalogue, capabilityPolicy: CapabilityGrantPolicy.AllowAll)
            .Compile(plan, cancellationToken: TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeFalse();
        result.Diagnostics.Should().Contain(d => d.Code == expectedCode);
    }

    [Fact]
    public void Compiler_RejectsCallableTypeReferencesOutsideDeclaredClosure()
    {
        var plan = Fixture.CreatePlan();
        var activity = plan.Nodes.OfType<ActivityNode>().Single();
        var hiddenSchema = Fixture.Descriptor(DescriptorKind.Schema, "sample.hidden");
        var catalogue = Fixture.CreateCatalogue(
            transformCallable: (descriptor, contract) => descriptor.Equals(activity.Activity)
                ? new CallableContract(
                    new CallableSignature(
                        [new CallableParameter("answer", new NamedTypeReference(hiddenSchema))],
                        contract!.Signature.OutputType),
                    contract.Effect,
                    contract.Idempotency,
                    contract.RetrySafety)
                : contract);

        var result = new WorkflowCompiler(catalogue, capabilityPolicy: CapabilityGrantPolicy.AllowAll)
            .Compile(plan, cancellationToken: TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeFalse();
        result.Diagnostics.Should().Contain(d => d.Code == CompilerDiagnosticCodes.CatalogueCallableContractReferenceMissing);
    }

    internal static class Fixture
    {
        internal static WorkflowPlan CreatePlan()
        {
            var answer = Descriptor(DescriptorKind.Schema, "sample.answer");
            var request = Descriptor(DescriptorKind.Schema, "sample.request");
            var contextPath = StructuralNodeIdentity.Create("answer", "context");
            var inferencePath = StructuralNodeIdentity.Create("answer", "infer");
            var validatePath = StructuralNodeIdentity.Create("answer", "validate");
            var returnPath = StructuralNodeIdentity.Create("answer", "return_result");
            var nodes = new WorkflowNode[]
            {
                new ContextNode("context", contextPath, Descriptor(DescriptorKind.ContextProvider, "sample.context"), [new ArgumentBinding("request", new InputBinding([]))], new PrimitiveType(FuwenPrimitiveKind.String)),
                new InferenceNode("infer", inferencePath, Descriptor(DescriptorKind.InferenceProfile, "sample.reasoning"), Descriptor(DescriptorKind.PromptTemplate, "sample.answer-template"), [new ArgumentBinding("request", new LiteralBinding(JsonDocument.Parse("\"hello\"").RootElement.Clone()))], [], new NamedTypeReference(answer), [new ContextRequirement("context", new NodeOutputBinding(contextPath, []), new PrimitiveType(FuwenPrimitiveKind.String))]),
                new ActivityNode("validate", validatePath, Descriptor(DescriptorKind.Activity, "sample.validate"), [new ArgumentBinding("answer", new NodeOutputBinding(inferencePath, []))], new PrimitiveType(FuwenPrimitiveKind.Boolean)),
                new ReturnNode("return_result", returnPath, new NodeOutputBinding(inferencePath, [])),
            };
            return new WorkflowPlan(
                FuwenContracts.IrVersion,
                "fuwen-language/v1",
                FuwenContracts.CompilerSemanticVersion,
                FuwenContracts.CanonicalJsonVersion,
                FuwenContracts.ExecutionFingerprintVersion,
                "answer",
                "1",
                new NamedTypeReference(request),
                new NamedTypeReference(answer),
                "routing/1",
                [
                    new ObjectSchemaDefinition(request, [new SchemaField("question", new PrimitiveType(FuwenPrimitiveKind.String))]),
                    new ObjectSchemaDefinition(answer, [new SchemaField("text", new PrimitiveType(FuwenPrimitiveKind.String))]),
                ],
                [
                    request,
                    answer,
                    Descriptor(DescriptorKind.ContextProvider, "sample.context"),
                    Descriptor(DescriptorKind.InferenceProfile, "sample.reasoning"),
                    Descriptor(DescriptorKind.PromptTemplate, "sample.answer-template"),
                    Descriptor(DescriptorKind.Activity, "sample.validate"),
                ],
                new CapabilityManifest([]),
                nodes,
                new WorkflowExecutionOrder([
                    new WorkflowExecutionRegion("answer", [
                        new WorkflowExecutionPhase([contextPath]),
                        new WorkflowExecutionPhase([inferencePath]),
                        new WorkflowExecutionPhase([validatePath]),
                        new WorkflowExecutionPhase([returnPath]),
                    ]),
                ]));
        }

        internal static InMemoryTrustedCatalogue CreateCatalogue(
            WorkflowPlan? source = null,
            CapabilityRequirement? required = null,
            bool omitSchemaPayload = false,
            DescriptorReference? omitCallable = null,
            Func<DescriptorReference, CallableContract?, CallableContract?>? transformCallable = null)
        {
            var plan = source ?? CreatePlan();
            var descriptors = plan.Schemas.Select(schema => new TrustedCatalogueDescriptor(schema.Descriptor, omitSchemaPayload ? null : schema))
                .Concat(plan.CatalogueBindings.Select(descriptor =>
                {
                    var callable = descriptor.Equals(omitCallable) ? null : CallableFor(descriptor, plan);
                    if (transformCallable is not null)
                        callable = transformCallable(descriptor, callable);
                    return new TrustedCatalogueDescriptor(
                        descriptor,
                        requiredCapabilities: required is null ? [] : [required],
                        callableContract: callable);
                }))
                .GroupBy(descriptor => descriptor.Descriptor)
                .Select(group => group.First())
                .ToArray();
            return new InMemoryTrustedCatalogue(descriptors);
        }

        private static CallableContract? CallableFor(DescriptorReference descriptor, WorkflowPlan plan)
        {
            CallableSignature? signature = descriptor.Kind switch
            {
                DescriptorKind.ContextProvider => plan.Nodes.OfType<ContextNode>()
                    .Where(node => node.Provider.Equals(descriptor))
                    .Select(node => new CallableSignature(
                        [new CallableParameter("request", plan.InputType)],
                        node.OutputType))
                    .SingleOrDefault(),
                DescriptorKind.InferenceProfile => plan.Nodes.OfType<InferenceNode>()
                    .Where(node => node.Profile.Equals(descriptor))
                    .Select(node => new CallableSignature(
                        [new CallableParameter("request", new PrimitiveType(FuwenPrimitiveKind.String))],
                        node.OutputType))
                    .SingleOrDefault(),
                DescriptorKind.Activity => plan.Nodes.OfType<ActivityNode>()
                    .Where(node => node.Activity.Equals(descriptor))
                    .Select(node => new CallableSignature(
                        [new CallableParameter("answer", plan.Nodes.OfType<InferenceNode>().Single().OutputType)],
                        node.OutputType))
                    .SingleOrDefault(),
                _ => null,
            };

            return signature is null
                ? null
                : new CallableContract(
                    signature,
                    CallableEffect.Read,
                    CallableIdempotency.Idempotent,
                    CallableRetrySafety.Safe);
        }

        internal static DescriptorReference Descriptor(DescriptorKind kind, string name) =>
            new(kind, name, "1", new ContentDigest("sha256", "descriptor/v1", new string('a', 64)));
    }

    private sealed class FaultingCatalogue : ITrustedCatalogue
    {
        public ValueTask<DescriptorResolutionResult> ResolveAsync(
            DescriptorReference descriptor,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromException<DescriptorResolutionResult>(new InvalidOperationException("catalogue fault"));
    }
}
