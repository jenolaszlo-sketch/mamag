namespace Mamag.Runtime.Testing;

/// <summary>
/// A reusable, store-agnostic certification suite for <see cref="IWorkflowStore"/>
/// implementations. Each capability group is checked against the fixture's
/// primary store and, where it matters, a second independent instance over the
/// same backing store, approximating separate hosts. A future PostgreSQL- or
/// Redis-backed store can run the same suite without modification.
/// </summary>
public static class WorkflowStoreConformanceSuite
{
    /// <summary>Runs every capability group and returns a per-group report.</summary>
    public static async Task<WorkflowStoreConformanceReport> VerifyAsync(
        IWorkflowStoreFixture fixture,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        var groups = new List<WorkflowConformanceGroupResult>();
        var checks = new (WorkflowConformanceCapability Capability, Func<CancellationToken, Task> Check)[]
        {
            (WorkflowConformanceCapability.Core, ct => VerifyCoreAsync(fixture, ct)),
            (WorkflowConformanceCapability.Concurrency, ct => VerifyConcurrencyAsync(fixture, ct)),
            (WorkflowConformanceCapability.Fencing, ct => VerifyFencingAsync(fixture, ct)),
            (WorkflowConformanceCapability.Recovery, ct => VerifyRecoveryAsync(fixture, ct)),
            (WorkflowConformanceCapability.Signals, ct => VerifySignalsAsync(fixture, ct)),
            (WorkflowConformanceCapability.Artifacts, ct => VerifyArtifactsAsync(fixture, ct)),
            (WorkflowConformanceCapability.Children, ct => VerifyChildrenAsync(fixture, ct)),
            (WorkflowConformanceCapability.Transactions, ct => VerifyTransactionsAsync(fixture, ct)),
            (WorkflowConformanceCapability.IdempotentAdministration,
                ct => VerifyIdempotentAdministrationAsync(fixture, ct)),
            (WorkflowConformanceCapability.Loops,
                ct => VerifyLoopsAsync(fixture, ct))
        };
        foreach (var (capability, check) in checks)
        {
            try
            {
                await check(cancellationToken).ConfigureAwait(false);
                groups.Add(new WorkflowConformanceGroupResult(capability, true, null));
            }
            catch (Exception exception)
            {
                groups.Add(new WorkflowConformanceGroupResult(capability, false, exception));
            }
        }
        return new WorkflowStoreConformanceReport { Groups = groups };
    }

    private static WorkflowEngine CreateEngine(
        IWorkflowStore store,
        WorkflowRegistry registry,
        TimeProvider timeProvider,
        ZhinuOptions options)
    {
        options.Validate();
        return new WorkflowEngine(
            store,
            registry,
            options,
            serializerOptions: null,
            timeProvider: timeProvider);
    }

    private static WorkflowRegistry Registry(params (string Name, string Version, IWorkflow<string, string> Workflow)[] registrations)
    {
        var registry = new WorkflowRegistry();
        foreach (var (name, version, workflow) in registrations)
            registry.Register(name, version, workflow);
        return registry;
    }

    private static ZhinuOptions FastOptions() => new()
    {
        PollInterval = TimeSpan.FromMilliseconds(10),
        LeaseDuration = TimeSpan.FromSeconds(2),
        LeaseRenewalInterval = TimeSpan.FromMilliseconds(600)
    };

    private static async Task VerifyCoreAsync(IWorkflowStoreFixture fixture, CancellationToken ct)
    {
        var engine = CreateEngine(fixture.Store, Registry(("core", "1", new TwoStep())), fixture.TimeProvider, FastOptions());
        var runId = await engine.StartAsync("core", "1", "x", cancellationToken: ct);
        await engine.ExecuteAsync(runId, ct);
        var result = await engine.WaitForCompletionAsync<string>(runId, cancellationToken: ct);
        if (result != "Hello, x!")
            throw new InvalidOperationException($"Unexpected core result '{result}'.");
        var run = await engine.GetRunAsync(runId, ct);
        if (run is null || run.Status != WorkflowStatus.Completed)
            throw new InvalidOperationException("Core run did not complete.");
        var steps = await engine.GetStepsAsync(runId, ct);
        if (steps.Count != 2 || steps.All(s => s.Status != StepStatus.Completed))
            throw new InvalidOperationException("Core steps did not all complete.");
    }

    private static async Task VerifyConcurrencyAsync(IWorkflowStoreFixture fixture, CancellationToken ct)
    {
        var engineA = CreateEngine(fixture.Store, Registry(("conc", "1", new TwoStep())), fixture.TimeProvider, FastOptions());
        var engineB = CreateEngine(fixture.CreatePeerStore(), Registry(("conc", "1", new TwoStep())), fixture.TimeProvider, FastOptions());
        var runId = await engineA.StartAsync("conc", "1", "x", cancellationToken: ct);
        await Task.WhenAll(
            engineA.ExecuteAsync(runId, ct),
            engineB.ExecuteAsync(runId, ct));
        var result = await engineA.WaitForCompletionAsync<string>(runId, cancellationToken: ct);
        if (result != "Hello, x!")
            throw new InvalidOperationException($"Concurrent execution produced '{result}'.");
    }

    private static async Task VerifyFencingAsync(IWorkflowStoreFixture fixture, CancellationToken ct)
    {
        var engine = CreateEngine(fixture.Store, Registry(("fence", "1", new TwoStep())), fixture.TimeProvider, FastOptions());
        var runId = await engine.StartAsync("fence", "1", "x", cancellationToken: ct);
        await engine.ExecuteAsync(runId, ct);
        await engine.WaitForCompletionAsync<string>(runId, cancellationToken: ct);
        var staleStep = (await engine.GetStepsAsync(runId, ct))
            .Single(s => s.StepKey == "first" && s.Status == StepStatus.Completed);
        await engine.RestartStepAsync(runId, "first", cancellationToken: ct);
        var after = await engine.GetStepsAsync(runId, ct);
        if (!after.Any(s => s.StepKey == "first" && s.Status == StepStatus.Pending))
            throw new InvalidOperationException("Restart did not reset the target step to a fresh Pending revision.");
        var runAfterRestart = await engine.GetRunAsync(runId, ct);
        if (runAfterRestart is null || runAfterRestart.Status != WorkflowStatus.Pending)
            throw new InvalidOperationException("Restart did not reset the run to Pending.");
        // A stale write to the previous revision must be rejected: the step is no
        // longer Running and the run generation has moved on.
        try
        {
            await fixture.Store.CompleteStepAsync(staleStep.Id, "stale-owner", "x", DateTimeOffset.UtcNow, ct);
            throw new InvalidOperationException("A stale generation completed a fenced-out step.");
        }
        catch (WorkflowStateException)
        {
            // Expected: fencing rejected the stale write.
        }
    }

    private static async Task VerifyIdempotentAdministrationAsync(
        IWorkflowStoreFixture fixture,
        CancellationToken ct)
    {
        if (fixture.Store is not IIdempotentWorkflowRestartRepository first)
        {
            throw new NotSupportedException(
                "The store does not implement idempotent administrative restarts.");
        }
        var peerStore = fixture.CreatePeerStore();
        if (peerStore is not IIdempotentWorkflowRestartRepository second)
        {
            throw new NotSupportedException(
                "The peer store does not implement idempotent administrative restarts.");
        }

        var engine = CreateEngine(
            fixture.Store,
            Registry(("idempotent-administration", "1", new TwoStep())),
            fixture.TimeProvider,
            FastOptions());
        var runId = await engine.StartAsync(
            "idempotent-administration",
            "1",
            "x",
            cancellationToken: ct).ConfigureAwait(false);
        await engine.ExecuteAsync(runId, ct).ConfigureAwait(false);
        await engine.WaitForCompletionAsync<string>(
            runId,
            cancellationToken: ct).ConfigureAwait(false);
        var before = await fixture.Store.GetRunAsync(runId, ct).ConfigureAwait(false) ??
            throw new InvalidOperationException("The conformance run disappeared.");
        var operationId = Guid.NewGuid();
        var now = fixture.TimeProvider.GetUtcNow();
        var calls = new[]
        {
            first.RestartStepIdempotentlyAsync(
                runId,
                "first",
                StepRestartMode.Dependents,
                operationId,
                "conformance",
                "retry proof",
                now,
                ct).AsTask(),
            second.RestartStepIdempotentlyAsync(
                runId,
                "first",
                StepRestartMode.Dependents,
                operationId,
                "conformance",
                "retry proof",
                now,
                ct).AsTask()
        };
        var receipts = await Task.WhenAll(calls).ConfigureAwait(false);
        if (receipts.Count(item => item.WasApplied) != 1 ||
            receipts.Select(item => item.Event.Sequence).Distinct().Count() != 1)
        {
            throw new InvalidOperationException(
                "Concurrent restart retries did not converge on one receipt.");
        }
        var after = await fixture.Store.GetRunAsync(runId, ct).ConfigureAwait(false) ??
            throw new InvalidOperationException("The restarted run disappeared.");
        if (after.LeaseGeneration != before.LeaseGeneration + 1)
        {
            throw new InvalidOperationException(
                "An idempotent restart retry advanced the generation more than once.");
        }
        var restartEvents = (await fixture.Store.GetEventsAsync(
                runId,
                0,
                1000,
                ct).ConfigureAwait(false))
            .Where(item => item.EventType == WorkflowEventTypes.StepRestarted)
            .ToList();
        if (restartEvents.Count != 1)
            throw new InvalidOperationException("The retry emitted more than one restart event.");

        try
        {
            await first.RestartStepIdempotentlyAsync(
                runId,
                "second",
                StepRestartMode.Dependents,
                operationId,
                "conformance",
                "retry proof",
                now,
                ct).ConfigureAwait(false);
            throw new InvalidOperationException(
                "Conflicting reuse of a restart operation ID was accepted.");
        }
        catch (WorkflowOperationConflictException)
        {
            // Expected: the operation identity is permanently bound to intent.
        }
    }

    private static async Task VerifyLoopsAsync(
        IWorkflowStoreFixture fixture,
        CancellationToken ct)
    {
        var workflow = new ComposedLoopWorkflow();
        var engine = CreateEngine(
            fixture.Store,
            Registry(("loops", "1", workflow)),
            fixture.TimeProvider,
            FastOptions());
        var runId = await engine.StartAsync("loops", "1", "x", cancellationToken: ct)
            .ConfigureAwait(false);
        await engine.ExecuteAsync(runId, ct).ConfigureAwait(false);
        var result = await engine.WaitForCompletionAsync<string>(runId, cancellationToken: ct)
            .ConfigureAwait(false);

        if (result != "2" || workflow.OuterBodyCalls != 2 || workflow.InnerBodyCalls != 4)
        {
            throw new InvalidOperationException(
                $"Composed loop returned {result} with {workflow.OuterBodyCalls} outer and " +
                $"{workflow.InnerBodyCalls} inner body calls; expected 2, 2, and 4.");
        }

        var steps = await engine.GetStepsAsync(runId, ct).ConfigureAwait(false);
        if (!steps.Any(step => step.StepKey == "$loop/outer/1/body/seed") ||
            !steps.Any(step => step.StepKey == "$loop/outer/1/loop/inner/1/commit") ||
            !steps.Any(step => step.StepKey == "$loop/outer/2/loop/inner/2/body/increment") ||
            steps.Any(step => step.Status != StepStatus.Completed))
        {
            throw new InvalidOperationException(
                "The provider did not durably compose outer and nested loop steps.");
        }

        var events = await engine.GetEventsAsync(runId, cancellationToken: ct)
            .ConfigureAwait(false);
        if (events.Count(item => item.EventType == WorkflowEventTypes.LoopIterationCommitted) != 6 ||
            events.Count(item => item.EventType == WorkflowEventTypes.LoopCompleted) != 3)
        {
            throw new InvalidOperationException(
                "The provider did not persist one boundary event per composed loop transition.");
        }
    }

    private static async Task VerifyRecoveryAsync(IWorkflowStoreFixture fixture, CancellationToken ct)
    {
        var registry = Registry(("recover", "1", new SlowStep()));
        var options = new ZhinuOptions
        {
            PollInterval = TimeSpan.FromMilliseconds(10),
            LeaseDuration = TimeSpan.FromMilliseconds(150),
            LeaseRenewalInterval = TimeSpan.FromMilliseconds(40)
        };
        var engineA = CreateEngine(fixture.Store, registry, fixture.TimeProvider, options);
        var runId = await engineA.StartAsync("recover", "1", "x", cancellationToken: ct);
        using var interruption = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var execution = engineA.ExecuteAsync(runId, interruption.Token);
        await Task.Delay(400, ct);
        // Simulate process death: stop the worker so it stops renewing leases.
        await interruption.CancelAsync();
        try { await execution; } catch { }

        // Let the step lease expire, then a fresh instance recovers and completes.
        await Task.Delay(300, ct);
        var engineB = CreateEngine(fixture.CreatePeerStore(), registry, fixture.TimeProvider, FastOptions());
        await engineB.RunAvailableAsync(ct);
        var result = await engineB.WaitForCompletionAsync<string>(runId, cancellationToken: ct);
        if (result != "recovered")
            throw new InvalidOperationException($"Recovery produced '{result}'.");
    }

    private static async Task VerifySignalsAsync(IWorkflowStoreFixture fixture, CancellationToken ct)
    {
        var engine = CreateEngine(fixture.Store, Registry(("signal", "1", new SignalWait())), fixture.TimeProvider, FastOptions());
        var runId = await engine.StartAsync("signal", "1", "x", cancellationToken: ct);
        // Buffer two signals before the wait exists.
        await engine.SendSignalAsync(runId, "approve", "first", ct);
        await engine.SendSignalAsync(runId, "approve", "second", ct);
        await engine.ExecuteAsync(runId, ct);
        var result = await engine.WaitForCompletionAsync<string>(runId, cancellationToken: ct);
        var events = await engine.GetEventsAsync(runId, cancellationToken: ct);
        var delivered = events.Count(e => e.EventType == WorkflowEventTypes.SignalDelivered);
        if (delivered != 1)
            throw new InvalidOperationException($"Signal delivered {delivered} times (expected exactly once).");
        if (fixture.Store is IIdempotentWorkflowSignalRepository idempotent)
        {
            if (fixture.CreatePeerStore() is not IIdempotentWorkflowSignalRepository peer)
            {
                throw new NotSupportedException(
                    "The peer store does not implement idempotent signal sends.");
            }
            var signalId = Guid.NewGuid();
            var now = fixture.TimeProvider.GetUtcNow();
            var concurrent = await Task.WhenAll(
                idempotent.SendSignalIdempotentlyAsync(
                    runId, "audit", "\"same\"", signalId, now, ct).AsTask(),
                peer.SendSignalIdempotentlyAsync(
                    runId, "audit", "\"same\"", signalId, now, ct).AsTask())
                .ConfigureAwait(false);
            if (concurrent.Count(item => item.WasBuffered) != 1 ||
                concurrent.Select(item => item.Event.Sequence).Distinct().Count() != 1)
            {
                throw new InvalidOperationException(
                    "Concurrent signal retries did not converge on one receipt.");
            }
            var reopened = fixture.CreatePeerStore();
            if (reopened is not IIdempotentWorkflowSignalRepository afterReopen)
                throw new NotSupportedException("The reopened store lost signal receipt support.");
            var replay = await afterReopen.SendSignalIdempotentlyAsync(
                runId, "audit", "\"same\"", signalId, now.AddMinutes(1), ct)
                .ConfigureAwait(false);
            if (replay.WasBuffered ||
                replay.Event.Sequence != concurrent[0].Event.Sequence)
            {
                throw new InvalidOperationException(
                    "Signal receipt was not reusable after reopening the provider.");
            }
            try
            {
                await idempotent.SendSignalIdempotentlyAsync(
                    runId, "audit", "\"different\"", signalId, now, ct);
                throw new InvalidOperationException(
                    "Conflicting signal identity reuse was accepted.");
            }
            catch (WorkflowOperationConflictException)
            {
            }
        }
    }

    private static async Task VerifyArtifactsAsync(IWorkflowStoreFixture fixture, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var run = new WorkflowRun
        {
            Id = Guid.NewGuid(),
            WorkflowName = "artifact-conformance",
            WorkflowVersion = "1",
            Status = WorkflowStatus.Pending,
            CreatedAt = now,
            UpdatedAt = now
        };
        await fixture.Store.InitializeAsync(ct);
        await fixture.Store.CreateRunAsync(run, ct);
        var request = new ArtifactPublicationRequest
        {
            WorkflowRunId = run.Id,
            Now = now,
            Artifact = new WorkflowArtifactDescriptor
            {
                Name = "result",
                ArtifactType = "application/octet-stream",
                Location = "conformance://artifact/result",
                ContentHash = "sha256:conformance"
            }
        };
        var first = await fixture.Store.PublishArtifactAsync(request, ct);
        var repeated = await fixture.Store.PublishArtifactAsync(request, ct);
        var latest = await fixture.Store.GetLatestArtifactAsync(run.Id, "result", ct);
        if (!first.Created || repeated.Created || latest?.Id != first.Artifact.Id)
            throw new InvalidOperationException("Artifact publish was not idempotent.");
        var listed = await fixture.Store.GetArtifactsAsync(run.Id, ct);
        if (listed.Count != 1)
            throw new InvalidOperationException("Artifact list did not round-trip.");
    }

    private static async Task VerifyChildrenAsync(IWorkflowStoreFixture fixture, CancellationToken ct)
    {
        var registry = Registry(
            ("parent", "1", new Parent()),
            ("child", "1", new Child()));
        var engine = CreateEngine(fixture.Store, registry, fixture.TimeProvider, FastOptions());
        var runId = await engine.StartAsync("parent", "1", "x", cancellationToken: ct);
        await engine.ExecuteAsync(runId, ct);
        await engine.WaitForCompletionAsync<string>(runId, cancellationToken: ct);
        var subtree = await fixture.Store.GetRunSubtreeAsync(runId, 5, ct);
        var children = subtree.Where(r => r.ParentRunId == runId).ToList();
        if (children.Count != 1)
            throw new InvalidOperationException($"Expected one child, found {children.Count}.");
        var childId = children[0].Id;
        await engine.RestartStepAsync(runId, "child:start", cancellationToken: ct);
        await engine.ExecuteAsync(runId, ct);
        await engine.WaitForCompletionAsync<string>(runId, cancellationToken: ct);
        var subtree2 = await fixture.Store.GetRunSubtreeAsync(runId, 5, ct);
        var children2 = subtree2.Where(r => r.ParentRunId == runId).ToList();
        if (children2.Count != 2 || !children2.Any(r => r.Id == childId))
            throw new InvalidOperationException("Child identity was not deterministic or restart did not fork a new child.");
    }

    private static async Task VerifyTransactionsAsync(IWorkflowStoreFixture fixture, CancellationToken ct)
    {
        var engine = CreateEngine(fixture.Store, Registry(("tx", "1", new RollbackWorkflow())), fixture.TimeProvider, FastOptions());
        var runId = await engine.StartAsync("tx", "1", "x", cancellationToken: ct);
        await engine.ExecuteAsync(runId, ct);
        await engine.WaitForCompletionAsync<string>(runId, cancellationToken: ct);
        var plan1 = await engine.PlanRollbackAsync(runId, cancellationToken: ct);
        var plan2 = await engine.PlanRollbackAsync(runId, cancellationToken: ct);
        if (!plan1.Steps.Select(s => s.StepKey).SequenceEqual(plan2.Steps.Select(s => s.StepKey)))
            throw new InvalidOperationException("Rollback planning was not deterministic.");
        await engine.RollbackAsync(runId, cancellationToken: ct);
        var run = await engine.GetRunAsync(runId, ct);
        if (run is null || run.Status != WorkflowStatus.Compensated)
            throw new InvalidOperationException("Rollback did not reach Compensated.");
    }

    private sealed class TwoStep : IWorkflow<string, string>
    {
        public async Task<string> RunAsync(WorkflowContext context, string input, CancellationToken ct)
        {
            var first = await context.StepAsync("first", input, (v, _) => Task.FromResult($"Hello, {v}"), cancellationToken: ct);
            return await context.StepAsync("second", first, (v, _) => Task.FromResult($"{v}!"), cancellationToken: ct);
        }
    }

    private sealed class SlowStep : IWorkflow<string, string>
    {
        public async Task<string> RunAsync(WorkflowContext context, string input, CancellationToken ct)
        {
            return await context.StepAsync(
                "slow",
                async (_, innerCt) =>
                {
                    await Task.Delay(1500, innerCt);
                    return "recovered";
                },
                cancellationToken: ct);
        }
    }

    private sealed class SignalWait : IWorkflow<string, string>
    {
        public async Task<string> RunAsync(WorkflowContext context, string input, CancellationToken ct) =>
            await context.WaitForSignalAsync<string>("approval", "approve", cancellationToken: ct);
    }

    private sealed class Parent : IWorkflow<string, string>
    {
        public async Task<string> RunAsync(WorkflowContext context, string input, CancellationToken ct) =>
            await context.StartChildAsync<string, string>("child", "child", "1", input, ct);
    }

    private sealed class Child : IWorkflow<string, string>
    {
        public async Task<string> RunAsync(WorkflowContext context, string input, CancellationToken ct) =>
            await context.StepAsync("child-step", input, (v, _) => Task.FromResult($"child:{v}"), cancellationToken: ct);
    }

    private sealed class ComposedLoopWorkflow : IWorkflow<string, string>
    {
        public int OuterBodyCalls;
        public int InnerBodyCalls;

        public async Task<string> RunAsync(
            WorkflowContext context,
            string input,
            CancellationToken ct)
        {
            var result = await context.LoopAsync(
                "outer",
                0,
                state => state < 2,
                async (outer, token) =>
                {
                    Interlocked.Increment(ref OuterBodyCalls);
                    var next = await outer.StepAsync(
                        "seed",
                        outer.State,
                        (state, _, _) => Task.FromResult(state + 1),
                        cancellationToken: token).ConfigureAwait(false);
                    var inner = await outer.LoopAsync(
                        "inner",
                        0,
                        state => state < 2,
                        async (iteration, innerToken) =>
                        {
                            Interlocked.Increment(ref InnerBodyCalls);
                            var incremented = await iteration.StepAsync(
                                "increment",
                                iteration.State,
                                (state, _, _) => Task.FromResult(state + 1),
                                cancellationToken: innerToken).ConfigureAwait(false);
                            return iteration.Continue(incremented);
                        },
                        new LoopOptions(maxIterations: 2),
                        token).ConfigureAwait(false);
                    return outer.Continue(inner == 2 ? next : outer.State);
                },
                new LoopOptions(maxIterations: 2),
                ct).ConfigureAwait(false);
            return result.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    private sealed class RollbackWorkflow : IWorkflow<string, string>
    {
        public async Task<string> RunAsync(WorkflowContext context, string input, CancellationToken ct)
        {
            var plan = await context.StepAsync("plan", input, (v, _) => Task.FromResult($"plan:{v}"), cancellationToken: ct);
            return await context.StepAsync(
                "deploy",
                plan,
                (v, _) => Task.FromResult($"deployed:{v}"),
                compensation: (result, step, innerCt) => Task.CompletedTask,
                cancellationToken: ct);
        }
    }
}
