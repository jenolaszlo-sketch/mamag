using System.Runtime.InteropServices;
using FluentAssertions;
using Microsoft.Win32.SafeHandles;

namespace Mamag.Language.Tests;

public sealed class WorkflowGroupDefinitionTests
{
    public static bool IsWindows => OperatingSystem.IsWindows();
    public static bool HasNonLinkableVolume => OperatingSystem.IsLinux() &&
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MAMAG_TEST_VFAT_STORE"));

    [Fact]
    public void Manifest_is_canonical_and_detached_from_input_collections()
    {
        var plan = PlanFixture.Create();
        var groups = Definitions();
        var members = Members(plan);
        var first = WorkflowGroupManifest.Create(groups, members);
        var reordered = WorkflowGroupManifest.Create(groups.AsEnumerable().Reverse(), members.AsEnumerable().Reverse());
        var expectedBytes = first.CanonicalBytes.ToArray();

        reordered.CanonicalBytes.ToArray().Should().Equal(expectedBytes);
        reordered.Fingerprint.Should().Be(first.Fingerprint);
        groups[0] = groups[0] with { DisplayName = "mutated after create" };
        members[0] = members[0] with { GroupKey = "missing" };
        first.Groups.Should().Contain(group => group.DisplayName == "Macro review");
        first.Members.Should().NotContain(member => member.GroupKey == "missing");

        var returned = first.CanonicalBytes.ToArray();
        returned[0] ^= 0xff;
        first.CanonicalBytes.ToArray().Should().Equal(expectedBytes);
        Action mutateExposedGroups = () =>
            ((IList<WorkflowGroupDefinition>)first.Groups)[0] = first.Groups[0] with { DisplayName = "changed" };
        mutateExposedGroups.Should().Throw<NotSupportedException>();
    }

    [Fact]
    public void Manifest_rejects_cycles_duplicate_members_and_invalid_hierarchy()
    {
        var cycle = new[]
        {
            new WorkflowGroupDefinition("a", "b", WorkflowGroupKind.Logical, "A", 0),
            new WorkflowGroupDefinition("b", "a", WorkflowGroupKind.Logical, "B", 0),
        };
        var cycleAct = () => WorkflowGroupManifest.Create(cycle, []);

        cycleAct.Should().Throw<ArgumentException>().WithMessage("*cyclic*");

        var duplicateMemberAct = () => WorkflowGroupManifest.Create(
            [
                new WorkflowGroupDefinition("a", null, WorkflowGroupKind.Logical, "A", 0),
                new WorkflowGroupDefinition("b", null, WorkflowGroupKind.Logical, "B", 1),
            ],
            [new WorkflowGroupMember("answer/context", "a"), new WorkflowGroupMember("answer/context", "b")]);

        duplicateMemberAct.Should().Throw<ArgumentException>().WithMessage("*duplicate group membership*");

        var missingParentAct = () => WorkflowGroupManifest.Create(
            [new WorkflowGroupDefinition("child", "absent", WorkflowGroupKind.Logical, "Child", 0)], []);
        missingParentAct.Should().Throw<ArgumentException>().WithMessage("*parent is missing*");

        var duplicateOrdinalAct = () => WorkflowGroupManifest.Create(
            [
                new WorkflowGroupDefinition("a", null, WorkflowGroupKind.Logical, "A", 0),
                new WorkflowGroupDefinition("b", null, WorkflowGroupKind.Logical, "B", 0),
            ], []);
        duplicateOrdinalAct.Should().Throw<ArgumentException>().WithMessage("*duplicate group definition*");
    }

    [Fact]
    public void Manifest_enforces_macro_provenance_and_valid_source_coordinates()
    {
        var logicalWithProvenance = () => WorkflowGroupManifest.Create(
            [new WorkflowGroupDefinition("logical", null, WorkflowGroupKind.Logical, "Logical", 0,
                Provenance("macro"))], []);
        var macroWithoutProvenance = () => WorkflowGroupManifest.Create(
            [new WorkflowGroupDefinition("macro", null, WorkflowGroupKind.Macro, "Macro", 0)], []);
        var negativeSpan = () => WorkflowGroupManifest.Create(
            [new WorkflowGroupDefinition("macro", null, WorkflowGroupKind.Macro, "Macro", 0,
                Provenance("macro") with { InvocationSource = new SourceSpan("main", -1, 1, 0, 0) })], []);

        logicalWithProvenance.Should().Throw<ArgumentException>();
        macroWithoutProvenance.Should().Throw<ArgumentException>();
        negativeSpan.Should().Throw<ArgumentException>().WithMessage("*source reference*");
    }

    [Fact]
    public void Source_span_metadata_changes_group_identity_but_not_execution_identity()
    {
        var definition = WorkflowDefinitionDocument.Create(PlanFixture.Create());
        var first = GroupedWorkflowDefinitionDocument.Create(definition,
            WorkflowGroupManifest.Create(Definitions(10), Members(PlanFixture.Create())));
        var second = GroupedWorkflowDefinitionDocument.Create(definition,
            WorkflowGroupManifest.Create(Definitions(40), Members(PlanFixture.Create())));

        first.Definition.ExecutionFingerprint.Should().Be(second.Definition.ExecutionFingerprint);
        first.Fingerprint.Should().NotBe(second.Fingerprint);
        first.Groups.Fingerprint.Should().NotBe(second.Groups.Fingerprint);
        first.Groups.Groups.Single(group => group.Kind == WorkflowGroupKind.Macro)
            .Provenance!.DefinitionSource!.StartUtf8ByteOffset.Should().Be(10);
    }

    [Fact]
    public void Grouped_definition_rejects_wrong_pin_and_tampered_bytes()
    {
        var grouped = CreateGroupedDefinition();
        var wrongPin = () => GroupedWorkflowDefinitionDocument.LoadVerified(
            "sha256:fuwen-grouped-definition/v1:" + new string('f', 64), grouped.CanonicalBytes.Span);
        var tampered = grouped.CanonicalBytes.ToArray();
        tampered[0] ^= 0xff;
        var damagedBytes = () => GroupedWorkflowDefinitionDocument.LoadVerified(grouped.Fingerprint, tampered);

        wrongPin.Should().Throw<WorkflowDefinitionIntegrityException>();
        damagedBytes.Should().Throw<WorkflowDefinitionIntegrityException>();
    }

    [Fact]
    public async Task Directory_store_reopens_and_verifies_both_ordinary_and_grouped_definitions()
    {
        var directory = NewTemporaryDirectory();
        try
        {
            var plan = WorkflowDefinitionDocument.Create(PlanFixture.Create());
            var grouped = GroupedWorkflowDefinitionDocument.Create(plan,
                WorkflowGroupManifest.Create(Definitions(), Members(PlanFixture.Create())));
            var first = new DirectoryWorkflowDefinitionStore(directory);
            (await first.StoreAsync(plan, TestContext.Current.CancellationToken)).Should().Be(WorkflowDefinitionWriteDisposition.Created);
            (await first.StoreGroupedAsync(grouped, TestContext.Current.CancellationToken)).Should().Be(WorkflowDefinitionWriteDisposition.Created);

            var reopened = new DirectoryWorkflowDefinitionStore(directory);
            var loadedPlan = await reopened.ReadAsync(plan.ExecutionFingerprint, TestContext.Current.CancellationToken);
            var loadedGrouped = await reopened.ReadGroupedAsync(grouped.Fingerprint, TestContext.Current.CancellationToken);

            loadedPlan!.CanonicalBytes.ToArray().Should().Equal(plan.CanonicalBytes.ToArray());
            loadedGrouped!.CanonicalBytes.ToArray().Should().Equal(grouped.CanonicalBytes.ToArray());
            loadedGrouped.Groups.Fingerprint.Should().Be(grouped.Groups.Fingerprint);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Directory_store_concurrent_exact_grouped_writes_are_idempotent()
    {
        var directory = NewTemporaryDirectory();
        try
        {
            var grouped = CreateGroupedDefinition();
            var stores = Enumerable.Range(0, 8).Select(_ => new DirectoryWorkflowDefinitionStore(directory)).ToArray();

            var results = await Task.WhenAll(stores.Select(store => store.StoreGroupedAsync(
                grouped, TestContext.Current.CancellationToken).AsTask()));

            results.Count(result => result == WorkflowDefinitionWriteDisposition.Created).Should().Be(1);
            results.Count(result => result == WorkflowDefinitionWriteDisposition.AlreadyExists).Should().Be(7);
            var stored = await stores[0].ReadGroupedAsync(grouped.Fingerprint, TestContext.Current.CancellationToken);
            stored.Should().NotBeNull();
            stored!.CanonicalBytes.ToArray().Should().Equal(grouped.CanonicalBytes.ToArray());
            Directory.EnumerateFiles(directory, "*.tmp").Should().BeEmpty();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Directory_store_rejects_corrupt_contents_and_untrusted_path_keys()
    {
        var directory = NewTemporaryDirectory();
        try
        {
            var grouped = CreateGroupedDefinition();
            var store = new DirectoryWorkflowDefinitionStore(directory);
            await store.StoreGroupedAsync(grouped, TestContext.Current.CancellationToken);
            var storedPath = Directory.GetFiles(directory, "group-*.json").Single();
            await File.WriteAllBytesAsync(storedPath, [0x7b, 0x7d], TestContext.Current.CancellationToken);

            var corruptRead = () => store.ReadGroupedAsync(grouped.Fingerprint, TestContext.Current.CancellationToken).AsTask();
            var badPlanKey = () => store.ReadAsync("../../outside", TestContext.Current.CancellationToken).AsTask();
            var badGroupKey = () => store.ReadGroupedAsync("../outside", TestContext.Current.CancellationToken).AsTask();

            await corruptRead.Should().ThrowAsync<WorkflowDefinitionIntegrityException>();
            await badPlanKey.Should().ThrowAsync<ArgumentException>();
            await badGroupKey.Should().ThrowAsync<ArgumentException>();
            Directory.GetFiles(directory, "*.tmp").Should().BeEmpty();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact(Skip = "Requires Windows delete-access sharing semantics.", SkipUnless = nameof(IsWindows))]
    public async Task Directory_store_reads_and_accepts_duplicate_while_a_peer_holds_delete_access()
    {
        var directory = NewTemporaryDirectory();
        var cancellationToken = TestContext.Current.CancellationToken;
        try
        {
            var grouped = CreateGroupedDefinition();
            var creator = new DirectoryWorkflowDefinitionStore(directory);
            (await creator.StoreGroupedAsync(grouped, cancellationToken)).Should().Be(WorkflowDefinitionWriteDisposition.Created);
            var path = Directory.GetFiles(directory, "group-*.json").Single();

            const uint deleteAccess = 0x00010000;
            const uint openExisting = 3;
            using var peer = OpenWindowsFile(path, deleteAccess, FileShare.Read | FileShare.Write | FileShare.Delete,
                IntPtr.Zero, openExisting, 0, IntPtr.Zero);
            Assert.False(peer.IsInvalid, $"Unable to model a Windows publisher handle (error {Marshal.GetLastPInvokeError()}).");

            var competing = new DirectoryWorkflowDefinitionStore(directory);
            var stored = await competing.ReadGroupedAsync(grouped.Fingerprint, cancellationToken);
            stored.Should().NotBeNull();
            stored!.CanonicalBytes.ToArray().Should().Equal(grouped.CanonicalBytes.ToArray());
            (await competing.StoreGroupedAsync(grouped, cancellationToken)).Should().Be(WorkflowDefinitionWriteDisposition.AlreadyExists);
            Directory.EnumerateFiles(directory, "*.tmp").Should().BeEmpty();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Cancelled_definition_write_neither_publishes_nor_changes_durable_bytes()
    {
        var directory = NewTemporaryDirectory();
        try
        {
            var grouped = CreateGroupedDefinition();
            var store = new DirectoryWorkflowDefinitionStore(directory);
            using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            await cancelled.CancelAsync();

            var write = () => store.StoreGroupedAsync(grouped, cancelled.Token).AsTask();
            await write.Should().ThrowAsync<OperationCanceledException>();
            Directory.EnumerateFileSystemEntries(directory).Should().BeEmpty();
            var validToken = TestContext.Current.CancellationToken;
            (await store.StoreGroupedAsync(grouped, validToken)).Should().Be(WorkflowDefinitionWriteDisposition.Created);
            await write.Should().ThrowAsync<OperationCanceledException>();
            var reopened = new DirectoryWorkflowDefinitionStore(directory);
            (await reopened.ReadGroupedAsync(grouped.Fingerprint, validToken))!.CanonicalBytes.ToArray()
                .Should().Equal(grouped.CanonicalBytes.ToArray());
            Directory.EnumerateFiles(directory, "*.tmp").Should().BeEmpty();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact(Skip = "Requires the isolated hosted VFAT filesystem.", SkipUnless = nameof(HasNonLinkableVolume))]
    public async Task Directory_store_refuses_publication_when_the_filesystem_rejects_hard_links()
    {
        var root = Environment.GetEnvironmentVariable("MAMAG_TEST_VFAT_STORE")!;
        var directory = Directory.CreateDirectory(Path.Combine(root, Guid.NewGuid().ToString("N"))).FullName;
        var grouped = CreateGroupedDefinition();
        var store = new DirectoryWorkflowDefinitionStore(directory);
        var token = TestContext.Current.CancellationToken;
        var marker = Path.Combine(directory, "existing.txt");
        await File.WriteAllTextAsync(marker, "preserve", token);

        var publish = () => store.StoreGroupedAsync(grouped, token).AsTask();
        await publish.Should().ThrowAsync<IOException>().WithMessage("*Could not atomically publish definition*");
        (await store.ReadGroupedAsync(grouped.Fingerprint, token)).Should().BeNull();
        Directory.GetFiles(directory).Should().Equal(marker);
        (await File.ReadAllTextAsync(marker, token)).Should().Be("preserve");
    }

    private static WorkflowGroupDefinition[] Definitions(int sourceOffset = 10) =>
    [
        new WorkflowGroupDefinition("macro/review", null, WorkflowGroupKind.Macro, "Macro review", 0,
            new WorkflowMacroProvenance("review", "sha256:macro:v1", "answer/review",
                new SourceSpan("main", sourceOffset, 12, 1, 0), new SourceSpan("main", sourceOffset + 20, 8, 2, 0))),
        new WorkflowGroupDefinition("macro/review/phase", "macro/review", WorkflowGroupKind.Logical, "Phase", 0),
    ];

    private static WorkflowGroupMember[] Members(WorkflowPlan plan) =>
    [
        new WorkflowGroupMember(plan.Nodes[0].StructuralPath, "macro/review"),
        new WorkflowGroupMember(plan.Nodes[1].StructuralPath, "macro/review/phase"),
    ];

    private static WorkflowMacroProvenance Provenance(string invocationKey) =>
        new("macro", "sha256:macro:v1", invocationKey);

    private static GroupedWorkflowDefinitionDocument CreateGroupedDefinition()
    {
        var plan = PlanFixture.Create();
        return GroupedWorkflowDefinitionDocument.Create(WorkflowDefinitionDocument.Create(plan),
            WorkflowGroupManifest.Create(Definitions(), Members(plan)));
    }

    private static string NewTemporaryDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "fuwen-group-store-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    [DllImport("kernel32", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle OpenWindowsFile(string path, uint access, FileShare sharing, IntPtr security,
        uint disposition, uint flags, IntPtr template);
}
