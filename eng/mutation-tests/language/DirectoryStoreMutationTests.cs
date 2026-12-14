using Mamag.Language.Tests;

namespace Mamag.Language.Mutation.Tests;

public sealed class DirectoryStoreMutationTests
{
    [Fact]
    public async Task Store_is_idempotent_and_reopened_reader_returns_verified_bytes()
    {
        using var fixture = new StoreFixture();
        var first = await fixture.Store.StoreAsync(fixture.Definition);
        var second = await fixture.Store.StoreAsync(fixture.Definition);

        Assert.Equal(WorkflowDefinitionWriteDisposition.Created, first);
        Assert.Equal(WorkflowDefinitionWriteDisposition.AlreadyExists, second);
        var reopened = new DirectoryWorkflowDefinitionStore(fixture.DirectoryPath);
        var stored = await reopened.ReadAsync(fixture.Definition.ExecutionFingerprint);
        Assert.NotNull(stored);
        Assert.Equal(fixture.Definition.CanonicalBytes.ToArray(), stored!.CanonicalBytes.ToArray());
        Assert.Empty(Directory.GetFiles(fixture.DirectoryPath, "*.tmp"));
    }

    [Fact]
    public async Task A_cancelled_write_cannot_create_a_definition()
    {
        using var fixture = new StoreFixture();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Store.StoreAsync(fixture.Definition, cancellation.Token).AsTask());
        Assert.Null(await fixture.Store.ReadAsync(fixture.Definition.ExecutionFingerprint));
        Assert.Empty(Directory.GetFileSystemEntries(fixture.DirectoryPath));
    }

    [Fact]
    public async Task Conflicting_bytes_are_never_replaced_by_a_duplicate_writer()
    {
        using var fixture = new StoreFixture();
        Assert.Equal(WorkflowDefinitionWriteDisposition.Created, await fixture.Store.StoreAsync(fixture.Definition));
        var file = Assert.Single(Directory.GetFiles(fixture.DirectoryPath));
        var corrupted = new byte[fixture.Definition.CanonicalBytes.Length];
        await File.WriteAllBytesAsync(file, corrupted);

        await Assert.ThrowsAsync<WorkflowDefinitionConflictException>(() => fixture.Store.StoreAsync(fixture.Definition).AsTask());
        await Assert.ThrowsAsync<WorkflowDefinitionIntegrityException>(() => fixture.Store.ReadAsync(fixture.Definition.ExecutionFingerprint).AsTask());
        Assert.Equal(corrupted, await File.ReadAllBytesAsync(file));
        Assert.Equal(file, Assert.Single(Directory.GetFiles(fixture.DirectoryPath)));
    }

    [Fact]
    public async Task Grouped_publications_are_idempotent_and_reject_invalid_fingerprints()
    {
        using var fixture = new StoreFixture();
        var definition = fixture.Grouped;
        Assert.Null(await fixture.Store.ReadGroupedAsync(definition.Fingerprint));
        Assert.Equal(WorkflowDefinitionWriteDisposition.Created, await fixture.Store.StoreGroupedAsync(definition));
        Assert.Equal(WorkflowDefinitionWriteDisposition.AlreadyExists, await fixture.Store.StoreGroupedAsync(definition));
        var reopened = new DirectoryWorkflowDefinitionStore(fixture.DirectoryPath);
        var stored = await reopened.ReadGroupedAsync(definition.Fingerprint);
        Assert.NotNull(stored);
        Assert.Equal(definition.CanonicalBytes.ToArray(), stored!.CanonicalBytes.ToArray());

        await Assert.ThrowsAsync<ArgumentException>(() => reopened.ReadGroupedAsync("../foreign.json").AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() => reopened.ReadGroupedAsync(definition.Fingerprint[..^1] + "G").AsTask());
        Assert.Single(Directory.GetFiles(fixture.DirectoryPath));
    }

    [Fact]
    public async Task Grouped_definition_reads_and_duplicate_validation_allow_peer_delete_access()
    {
        Assert.True(OperatingSystem.IsWindows());
        using var fixture = new StoreFixture();
        var definition = fixture.Grouped;
        Assert.Equal(WorkflowDefinitionWriteDisposition.Created, await fixture.Store.StoreGroupedAsync(definition));
        var path = Assert.Single(Directory.GetFiles(fixture.DirectoryPath));
        using var peer = WindowsDeleteAccessProbe.Open(path);

        var reopened = new DirectoryWorkflowDefinitionStore(fixture.DirectoryPath);
        var stored = await reopened.ReadGroupedAsync(definition.Fingerprint);
        Assert.NotNull(stored);
        Assert.Equal(definition.CanonicalBytes.ToArray(), stored!.CanonicalBytes.ToArray());
        Assert.Equal(WorkflowDefinitionWriteDisposition.AlreadyExists, await reopened.StoreGroupedAsync(definition));
        Assert.Equal(path, Assert.Single(Directory.GetFiles(fixture.DirectoryPath)));
    }

    private sealed class StoreFixture : IDisposable
    {
        public StoreFixture()
        {
            DirectoryPath = Directory.CreateTempSubdirectory("mamag-mutation-").FullName;
            Store = new DirectoryWorkflowDefinitionStore(DirectoryPath);
            var text = new PrimitiveType(FuwenPrimitiveKind.String);
            var step = StructuralNodeIdentity.Create("echo", "return_result");
            var plan = new WorkflowPlan(FuwenContracts.IrVersion, "fuwen-language/v1", FuwenContracts.CompilerSemanticVersion,
                FuwenContracts.CanonicalJsonVersion, FuwenContracts.ExecutionFingerprintVersion, "echo", "1", text, text,
                "routing/1", [], [], new CapabilityManifest([]), [new ReturnNode("return_result", step, new InputBinding([]))],
                new WorkflowExecutionOrder([new WorkflowExecutionRegion("echo", [new WorkflowExecutionPhase([step])])]));
            Definition = WorkflowDefinitionDocument.Create(plan);
            Grouped = GroupedWorkflowDefinitionDocument.Create(Definition, WorkflowGroupManifest.Create(
                [new WorkflowGroupDefinition("phase", null, WorkflowGroupKind.Logical, "Phase", 0)],
                [new WorkflowGroupMember(step, "phase")]));
        }

        public string DirectoryPath { get; }
        public DirectoryWorkflowDefinitionStore Store { get; }
        public WorkflowDefinitionDocument Definition { get; }
        public GroupedWorkflowDefinitionDocument Grouped { get; }

        public void Dispose() => Directory.Delete(DirectoryPath, recursive: true);
    }
}
