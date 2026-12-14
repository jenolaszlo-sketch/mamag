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
        }

        public string DirectoryPath { get; }
        public DirectoryWorkflowDefinitionStore Store { get; }
        public WorkflowDefinitionDocument Definition { get; }

        public void Dispose() => Directory.Delete(DirectoryPath, recursive: true);
    }
}
