using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Errors;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Core.Building;
using OrcaCore.Core.Compilation;
using OrcaCore.Core.Definitions;
using OrcaCore.Core.Execution;
using OrcaCore.Core.Internal;
using OrcaCore.Engine.Durable.Aggregates;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Engine.Durable.Outbox;
using OrcaCore.Engine.Durable.ResourceGovernance;

namespace OrcaCore.Engine.Durable.Driver;

internal sealed partial class DurableFiberDriverExecutor<TState> : IDurableDriverExecutor
{
    public async Task<DurableSegmentResult> RunSegmentAsync(DurableDriverContext context, CancellationToken cancellationToken)
    {
        var grants = new Dictionary<StepThrottleOwner, DurableStepThrottleLease>();
        try { return await RunSegmentCoreAsync(context, grants, cancellationToken).ConfigureAwait(false); }
        catch (SelectorStopped stop) { return stop.Result; }
        catch (SelectorObservationFailed failure)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure.InnerException!).Throw();
            throw;
        }
        finally { foreach (var grant in grants.Values) await grant.DisposeAsync().ConfigureAwait(false); }
    }

    private static ValueTask<DateTimeOffset> DecisionTimeAsync(DurableDriverContext context, CancellationToken token) =>
        context.Processor.DecisionTimeAsync(context.TimeProvider.GetUtcNow(), token);

    private async Task<DurableSegmentResult> RunSegmentCoreAsync(
        DurableDriverContext context, Dictionary<StepThrottleOwner, DurableStepThrottleLease> grantedStepThrottles,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var elapsed = Stopwatch.StartNew();
        var initialization = await InitializeAsync(context, cancellationToken).ConfigureAwait(false);
        if (initialization.Terminal is { } initializationFailure)
        {
            return initializationFailure;
        }

        var execution = initialization.Execution!;
        var state = initialization.State;
        var ownedObligations = initialization.OwnedObligations;
        await context.Processor.RecoverCommittedScopeExitsAsync(context.InstanceId, ownedObligations,
            context.TimeProvider.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        var currentVersion = context.Aggregate.StreamVersion;
        if (ownedObligations.Any(o => o.Settlement is not null))
        {
            var settled = await RecoverSettlementsAsync(context, execution, state, ownedObligations,
                currentVersion, cancellationToken).ConfigureAwait(false);
            if (settled is not null) return settled;
            if (!context.CanEnter(DurableInstanceOwner.For(context.InstanceId))) return DurableSegmentResult.Suspended;
        }

        var leaseReconciliation = await ReconcileLeaseTicketsAsync(
            context,
            execution,
            state,
            ownedObligations,
            currentVersion,
            cancellationToken).ConfigureAwait(false);
        if (leaseReconciliation is not null)
        {
            return leaseReconciliation;
        }

        foreach (var blocked in execution.Fibers.Values.Where(f =>
                     f.Blocked?.Reason == FiberBlockedReason.Predecessor))
        {
            // Recompute the full causal set. A confirmation may have arrived before
            // waiter registration, or several predecessors may share this path.
            if (!ownedObligations.Any(o => o.ObligationId == blocked.Blocked!.ObligationId &&
                    o.LeasePhase == nameof(DurableLeaseObligationPhase.Released) &&
                    o.AcceptedConfirmationId is not null)) continue;
            execution = ResumeDisposition(execution, FiberReducer.Resume(blocked));
        }

        var commands = 0;
        if (execution.WorkflowDeadline is { } workflowDeadline)
        {
            var now = await DecisionTimeAsync(context, cancellationToken).ConfigureAwait(false);
            if (workflowDeadline <= now)
            {
                QuarantineCapacityReservations(ownedObligations, now);
                return await TimeoutWorkflowAsync(
                    context, workflowDeadline, currentVersion,
                    BuildEnvelope(context, execution, state, ownedObligations),
                    HasQuarantinedCapacity(ownedObligations), now).ConfigureAwait(false);
            }

            if (execution.WorkflowDeadlineTimerId is null)
            {
                if (context.AdmissionToken.IsCancellationRequested || BudgetReached(context, commands, elapsed))
                    return new DurableSegmentResult(DurableSegmentOutcome.BudgetExhausted);
                var timerId = TimerId.New();
                execution = execution with { WorkflowDeadlineTimerId = timerId };
                var scheduled = await context.ObserveCommitAsync(context.Processor.ProcessAsync(
                    new ScheduleTimerCommand
                    {
                        CommandId = CommandId.New(),
                        InstanceId = context.InstanceId,
                        RequestedAt = now,
                        TimerId = timerId,
                        FireAt = workflowDeadline,
                        WakeupName = DurableTimerState.WorkflowDeadlineWakeup,
                        Envelope = BuildEnvelope(context, execution, state, ownedObligations),
                        ExpectedStreamVersion = currentVersion
                    },
                    cancellationToken)).ConfigureAwait(false);
                if (scheduled.Outcome != DurableCommandOutcome.Committed) return Conflict(scheduled);
                if (!context.InitialInline) return DurableSegmentResult.PolicyBoundary;

                // A new inline start has no earlier suspended position to recover.
                // Charge deadline installation to the first segment, like any other
                // timer command. Keep the same grant, elapsed budget and version fence.
                currentVersion = scheduled.StreamVersion;
                commands++;
                if (BudgetReached(context, commands, elapsed))
                    return new DurableSegmentResult(DurableSegmentOutcome.BudgetExhausted, CommittedProgress: true);
            }
        }

        var recovery = await RecoverSuspensionsAsync(
            context,
            execution,
            state,
            ownedObligations,
            currentVersion,
            commands,
            elapsed,
            cancellationToken).ConfigureAwait(false);
        if (recovery.Terminal is { } recoveryResult)
        {
            return recoveryResult;
        }

        execution = recovery.Execution;
        currentVersion = recovery.StreamVersion;
        commands = recovery.Commands;
        var immediateDispatchPending = false;
        HashSet<Guid> triedWaits = [];
        var quantumBudget = new FiberQuantumBudget(
            plan.CompilerOptions.MaxInternalInstructionsPerQuantum);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (execution.WorkflowDeadline is { } end)
            {
                var now = await DecisionTimeAsync(context, cancellationToken).ConfigureAwait(false);
                if (now >= end)
                {
                    QuarantineCapacityReservations(ownedObligations, now);
                    return await TimeoutWorkflowAsync(context, end, currentVersion,
                        BuildEnvelope(context, execution, state, ownedObligations),
                        HasQuarantinedCapacity(ownedObligations), now).ConfigureAwait(false);
                }
            }
            execution = ReconcileAdmission(execution);
            if (context.AdmissionToken.IsCancellationRequested || BudgetReached(context, commands, elapsed))
            {
                return new DurableSegmentResult(
                    DurableSegmentOutcome.BudgetExhausted,
                    CommittedProgress: commands > 0)
                {
                    ImmediateDispatchPending = immediateDispatchPending
                };
            }
            immediateDispatchPending = false;
            var selected = FiberScheduler.SelectNext(execution.Scheduler);
            Guid? resuming = null;
            if (selected is null && !execution.Scopes.Values.Any(scope =>
                scope.Phase is ExecutionScopePhase.Failed or ExecutionScopePhase.Joinable))
            {
                // Recheck each blocked occurrence at most once per visit. Keep all
                // other markers intact through sibling checkpoints and failures.
                foreach (var candidate in execution.Fibers.Values)
                {
                    if (candidate.Blocked?.Reason != FiberBlockedReason.Resource ||
                        OrdinaryWait.Parse(candidate.Blocked.ObligationId) is not { } id || triedWaits.Contains(id)) continue;
                    selected = candidate.Id;
                    resuming = id;
                    execution = execution with
                    {
                        Fibers = new Dictionary<FiberId, FiberRecord>(execution.Fibers)
                            { [candidate.Id] = FiberReducer.Resume(candidate) },
                        Scheduler = FiberScheduler.EnqueueResumed(execution.Scheduler, [candidate.Id])
                    };
                    break;
                }
            }
            if (selected is null)
            {
                var resolution = await ResolveNoRunnableFiberAsync(
                    context,
                    execution,
                    state,
                    ownedObligations,
                    currentVersion,
                    commands,
                    elapsed,
                    quantumBudget,
                    grantedStepThrottles,
                    cancellationToken).ConfigureAwait(false);
                if (resolution.Result is { } result)
                {
                    return result;
                }
                execution = resolution.Execution;
                state = resolution.State;
                currentVersion = resolution.StreamVersion;
                commands = resolution.Commands;
                continue;
            }

            var fiber = execution.Fibers[selected.Value];
            var instruction = plan.GetInstruction(fiber.InstructionId);
            if (!HasRequiredLease(instruction, fiber, ownedObligations))
            {
                return await ParkAsync(context, DurableParkReason.Poison,
                    $"Protected instruction '{instruction.Path}' has no active lease obligation for fiber '{fiber.Id}'.",
                    cancellationToken, currentVersion).ConfigureAwait(false);
            }

            if (instruction.Path.Contains("/lease/", StringComparison.Ordinal) &&
                FindActiveScopedLease(fiber, ownedObligations) is { } activeLease)
            {
                // Also covers persisted AttemptInFlight: it can bypass new attempt admission.
                var confirmation = await EnsureLeaseConfirmedAsync(context, execution, state, ownedObligations,
                    activeLease, currentVersion, cancellationToken).ConfigureAwait(false);
                if (confirmation is not null) return confirmation;
            }

            if (quantumBudget.ShouldRotate(fiber.Id, instruction.Kind))
            {
                return await CommitForcedRotationAsync(
                    context,
                    execution,
                    fiber,
                    instruction,
                    state,
                    ownedObligations,
                    currentVersion,
                    cancellationToken).ConfigureAwait(false);
            }

            quantumBudget.Record(fiber.Id, instruction.Kind);
            if (instruction.Kind is CompiledInstructionKind.Step or CompiledInstructionKind.Publish)
            {
                quantumBudget.EndTurn();
            }

            var resumedEvent = ReadResumedEvent(
                context.Processor.Definitions?.Contracts?.Set,
                plan,
                fiber,
                ownedObligations,
                context.Aggregate.WaitState.PendingResumes,
                out var consumedWaitId);
            if (resumedEvent is not null)
            {
                fiber = fiber with { CurrentCausationEventId = resumedEvent.EventId.Value };
                execution = execution with
                {
                    Fibers = new Dictionary<FiberId, FiberRecord>(execution.Fibers)
                    {
                        [fiber.Id] = fiber
                    }
                };
            }
            try
            {
                switch (instruction.Kind)
                {
                    case CompiledInstructionKind.Init:
                    {
                        var initialized = await ExecuteInitInstructionAsync(
                            context, execution, fiber, instruction, ownedObligations, currentVersion, cancellationToken)
                            .ConfigureAwait(false);
                        if (initialized.Terminal is { } failure)
                        {
                            return failure;
                        }
                        execution = initialized.Execution!;
                        state = initialized.State;
                        break;
                    }
                    case CompiledInstructionKind.Wait:
                    {
                        if ((instruction.Operation is null && instruction.Subscription is null) ||
                            instruction.EventContract is null ||
                            instruction.WaitMode is not { } waitMode)
                        {
                            throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException(
                                $"Compiled wait '{instruction.Path}' has no typed executable binding.");
                        }

                        var registration = await RegisterOwnedWaitAsync(
                            context,
                            execution,
                            fiber,
                            instruction,
                            state,
                            ownedObligations,
                            instruction.EventContract,
                            instruction.Subscription is not null ? CorrelationId.Create(context.InstanceId.Value.ToString("N")) :
                            await SelectAsync(context, execution,
                                () => ResolveWaitCorrelation(execution, fiber, state, instruction), cancellationToken)
                                .ConfigureAwait(false),
                            waitMode,
                            currentVersion,
                            consumedWaitId,
                            cancellationToken).ConfigureAwait(false);
                        if (registration.Stop is { } stop) return stop;
                        execution = registration.Execution;
                        currentVersion = registration.StreamVersion;
                        commands++;
                        if (registration.MatchedPendingEvent)
                        {
                            return new DurableSegmentResult(
                                DurableSegmentOutcome.Yielded,
                                CommittedProgress: true);
                        }

                        if (BudgetReached(context, commands, elapsed))
                        {
                            return new DurableSegmentResult(
                                DurableSegmentOutcome.BudgetExhausted,
                                CommittedProgress: true);
                        }

                        break;
                    }
                    case CompiledInstructionKind.Publish:
                    {
                        var eventContract = instruction.EventContract ??
                            throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException(
                                $"Compiled publish '{instruction.Path}' has no event contract.");
                        var definitionId = context.Aggregate.DefinitionId ??
                            throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException(
                                "A durable publish cannot execute before its definition identity is available.");
                        var definitionVersion = context.Aggregate.DefinitionVersion ??
                            throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException(
                                "A durable publish cannot execute before its definition version is available.");
                        var resolved = await SelectAsync(context, execution,
                            () => ResolvePublish(execution, fiber, state, instruction), cancellationToken).ConfigureAwait(false);
                        var now = context.TimeProvider.GetUtcNow();
                        var outboundEventId = EventId.Create(Guid.CreateVersion7().ToString());
                        var outbound = new DurableWorkflowOutboundEventData(
                            eventContract.EventName.Value,
                            eventContract.Version.Value,
                            instruction.PublishPayloadType?.AssemblyQualifiedName,
                            instruction.PublishPayloadSchemaIdentity,
                            outboundEventId.Value,
                            resolved.CorrelationId.Value,
                            fiber.CurrentCausationEventId,
                            now,
                            context.InstanceId.Value.ToString(),
                            definitionId.Value.ToString(),
                            definitionVersion.Value,
                            resolved.Payload,
                            WorkflowWireSchema.Digest(instruction.PublishPayloadType));
                        // Publication reads causation, but a later business step owns
                        // delivery. Retire the resume here only for a proven terminal tail.
                        var retire = consumedWaitId is not null && IsTerminalPublicationTail(instruction);
                        if (retire)
                        {
                            fiber = ClearResume(fiber);
                            RemoveConsumedObligation(ownedObligations, consumedWaitId);
                        }
                        execution = CompleteStepTurn(execution, fiber, instruction);
                        var published = await context.ObserveCommitAsync(context.Processor.ProcessAsync(
                            new DurableStepCompletedCommand(
                                CommandId.New(),
                                context.InstanceId,
                                now,
                                instruction.Path,
                                BuildEnvelope(context, execution, state, ownedObligations))
                            {
                                ExpectedStreamVersion = currentVersion,
                                ConsumedResumeWaitIds = retire ? ConsumedWaitIds(consumedWaitId) : [],
                                OutboxRecords =
                                [
                                    DurableWorkflowOutboundEventCodec.Publication(outbound, context.Processor.Definitions)
                                ]
                            },
                            CancellationToken.None)).ConfigureAwait(false);
                        if (published.Outcome != DurableCommandOutcome.Committed)
                        {
                            return Conflict(published);
                        }

                        currentVersion = published.StreamVersion;
                        commands++;
                        if (BudgetReached(context, commands, elapsed))
                        {
                            return new DurableSegmentResult(
                                DurableSegmentOutcome.BudgetExhausted,
                                CommittedProgress: true);
                        }

                        break;
                    }
                    case CompiledInstructionKind.Delay:
                    {
                        var duration = instruction.DelayDuration ??
                            throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException(
                                $"Compiled delay '{instruction.Path}' has no duration.");
                        var timerId = TimerId.New();
                        var blocked = FiberReducer.Block(
                            fiber,
                            FiberBlockedReason.Timer,
                            timerId.ToString());
                        execution = execution with
                        {
                            Fibers = new Dictionary<FiberId, FiberRecord>(execution.Fibers)
                            {
                                [fiber.Id] = blocked
                            },
                            Scheduler = FiberScheduler.RemoveRunnable(execution.Scheduler, [fiber.Id])
                        };
                        ownedObligations.Add(new DurableOwnedObligationState
                        {
                            Kind = DurableOwnedObligationKind.Timer,
                            ObligationId = timerId.ToString(),
                            FiberId = fiber.Id.Value,
                            ScopeId = fiber.OwningScopeId?.Value,
                            RegistrationSequence = AllocateRegistrationSequence(ref execution)
                        });
                        var now = context.TimeProvider.GetUtcNow();
                        var scheduled = await context.ObserveCommitAsync(context.Processor.ProcessAsync(
                            new ScheduleTimerCommand
                            {
                                CommandId = CommandId.New(),
                                InstanceId = context.InstanceId,
                                RequestedAt = now,
                                TimerId = timerId,
                                FireAt = now.Add(duration),
                                WakeupName = instruction.Path,
                                FiberId = fiber.Id,
                                ScopeId = fiber.OwningScopeId,
                                Envelope = BuildEnvelope(context, execution, state, ownedObligations),
                                ExpectedStreamVersion = currentVersion
                            },
                            cancellationToken)).ConfigureAwait(false);
                        if (scheduled.Outcome != DurableCommandOutcome.Committed)
                        {
                            return Conflict(scheduled);
                        }

                        currentVersion = scheduled.StreamVersion;
                        commands++;
                        if (BudgetReached(context, commands, elapsed))
                        {
                            return new DurableSegmentResult(
                                DurableSegmentOutcome.BudgetExhausted,
                                CommittedProgress: true);
                        }

                        break;
                    }
                    case CompiledInstructionKind.AcquireResources:
                    {
                        var lease = FindScopedLease(fiber, ownedObligations);
                        if (lease is null)
                        {
                            if (FindUnreleasedPredecessor(execution, fiber, ownedObligations) is { } predecessor)
                            {
                                var waiting = FiberReducer.Block(fiber, FiberBlockedReason.Predecessor,
                                    predecessor.ObligationId);
                                execution = execution with
                                {
                                    Fibers = new Dictionary<FiberId, FiberRecord>(execution.Fibers) { [fiber.Id] = waiting },
                                    Scheduler = FiberScheduler.RemoveRunnable(execution.Scheduler, [fiber.Id])
                                };
                                var parked = await context.ObserveCommitAsync(context.Processor.ProcessAsync(
                                    new DurableYieldCommand(CommandId.New(), context.InstanceId, context.TimeProvider.GetUtcNow(),
                                        $"{instruction.Path}:await-release", BuildEnvelope(context, execution, state, ownedObligations))
                                    { ExpectedStreamVersion = currentVersion }, cancellationToken)).ConfigureAwait(false);
                                return parked.Outcome == DurableCommandOutcome.Committed
                                    ? DurableSegmentResult.Yielded : Conflict(parked);
                            }
                            if (HasCapacityReservingLeaseAncestor(execution, fiber, ownedObligations))
                            {
                                var rejected = await context.ObserveCommitAsync(context.Processor.ProcessAsync(
                                    new DurableStepFailedCommand(
                                        CommandId.New(),
                                        context.InstanceId,
                                        context.TimeProvider.GetUtcNow(),
                                        instruction.Path,
                                        "SFE-RUN-002: LeaseAncestryViolation.",
                                        BuildEnvelope(context, execution, state, ownedObligations))
                                    {
                                        ExpectedStreamVersion = currentVersion,
                                        PreserveOwnership = true
                                    },
                                    CancellationToken.None)).ConfigureAwait(false);
                                return rejected.Outcome == DurableCommandOutcome.Committed
                                    ? DurableSegmentResult.Terminal
                                    : Conflict(rejected);
                            }

                            var request = await SelectAsync(context, execution, () => NormalizeLeaseRequest(
                                ResolveLeaseRequest(execution, fiber, instruction, state)), cancellationToken).ConfigureAwait(false);
                            try
                            {
                                await context.Processor.ValidateResourcePoolsAsync(request, cancellationToken)
                                    .ConfigureAwait(false);
                            }
                            catch (ResourcePoolNotConfiguredException missing)
                            {
                                throw new InstructionFault(missing);
                            }
                            var occurrenceKey = LeaseOccurrenceKey(execution, fiber, instruction);
                            var waitId = LeaseWaitId(occurrenceKey);
                            lease = new DurableOwnedObligationState
                            {
                                Kind = DurableOwnedObligationKind.Resource,
                                ObligationId = waitId.ToString(),
                                FiberId = fiber.Id.Value,
                                ScopeId = fiber.OwningScopeId?.Value,
                                InstructionId = instruction.Id.Value,
                                AuthoredPath = instruction.Path,
                                LeasePhase = nameof(DurableLeaseObligationPhase.Queued),
                                HolderKey = LeaseHolderKey(occurrenceKey),
                                ProtectionToken = LeaseProtectionKey(occurrenceKey),
                                LeaseRequirements = request,
                                RegistrationSequence = AllocateRegistrationSequence(ref execution)
                            };
                            ownedObligations.Add(lease);
                            execution = execution with
                            {
                                Scheduler = FiberScheduler.CompleteTurn(
                                    execution.Scheduler,
                                    fiber.Id,
                                    requeueSelected: true)
                            };
                            var pendingPosition = await context.Processor.ReadLeasePositionForCertificationAsync(cancellationToken).ConfigureAwait(false);
                            if (context.AdmissionToken.IsCancellationRequested || BudgetReached(context, commands, elapsed))
                                return new DurableSegmentResult(DurableSegmentOutcome.BudgetExhausted,
                                    CommittedProgress: commands > 0);
                            var admitted = await context.ObserveCommitAsync(context.Processor.ProcessAsync(
                                new DurableYieldCommand(
                                    CommandId.New(),
                                    context.InstanceId,
                                    context.TimeProvider.GetUtcNow(),
                                    $"{instruction.Path}:lease-request-committed",
                                    BuildEnvelope(context, execution, state, ownedObligations))
                                {
                                    ExpectedStreamVersion = currentVersion
                                },
                                cancellationToken)).ConfigureAwait(false);
                            if (admitted.Outcome != DurableCommandOutcome.Committed)
                            {
                                return Conflict(admitted);
                            }

                            await context.Processor.ReportLeaseBarrierAsync(
                                DurableResourceLeaseCommitBarrier.WorkflowPendingObligationCommitted,
                                context.InstanceId,
                                checked((int)execution.ContinueAsNewGeneration),
                                lease.ObligationId,
                                lease.FiberId,
                                lease.ScopeId ?? "root",
                                lease.ProtectionToken!,
                                admitted.StreamVersion.Value,
                                [],
                                cancellationToken, pendingPosition).ConfigureAwait(false);
                            currentVersion = admitted.StreamVersion;
                            commands++;
                            continue;
                        }

                        var wait = WaitId.Parse(lease.ObligationId);
                        // The resource wake belongs to the lexical lease. A preceding
                        // business resume on the same fiber still belongs to its next step.
                        var wake = context.Aggregate.WaitState.PendingResumes.Any(p => p.WaitId.Equals(wait));
                        var blocked = FiberReducer.Block(
                            consumedWaitId == wait ? ClearResume(fiber) : fiber,
                            FiberBlockedReason.Resource,
                            wait.ToString());
                        execution = execution with
                        {
                            Fibers = new Dictionary<FiberId, FiberRecord>(execution.Fibers)
                            {
                                [fiber.Id] = blocked
                            },
                            Scheduler = FiberScheduler.RemoveRunnable(execution.Scheduler, [fiber.Id])
                        };
                        var leaseIndex = ownedObligations.IndexOf(lease);
                        lease = lease with
                        {
                            LeasePhase = nameof(DurableLeaseObligationPhase.PendingCommit)
                        };
                        ownedObligations[leaseIndex] = lease;
                        var now = context.TimeProvider.GetUtcNow();
                        var acquired = await context.ObserveCommitAsync(context.Processor.ProcessAsync(
                            new AcquireResourcePoolCommand
                            {
                                CommandId = CommandId.New(),
                                InstanceId = context.InstanceId,
                                RequestedAt = now,
                                HolderKey = lease.HolderKey!,
                                Requirements = lease.LeaseRequirements,
                                ExpiresAt = null,
                                WaitId = wait,
                                WaitSequence = lease.RegistrationSequence,
                                FiberId = fiber.Id,
                                ScopeId = fiber.OwningScopeId,
                                Envelope = BuildEnvelope(context, execution, state, ownedObligations),
                                ExpectedStreamVersion = currentVersion,
                                ConsumedResumeWaitIds = wake ? [wait] : [],
                                LeaseObligationId = lease.ObligationId,
                                LeaseProtectionToken = lease.ProtectionToken,
                                LeaseGeneration = checked((int)execution.ContinueAsNewGeneration),
                                LeaseFiberOccurrence = lease.FiberId,
                                LeaseScopeOccurrence = lease.ScopeId ?? "root"
                            },
                            CancellationToken.None)).ConfigureAwait(false);
                        if (acquired.Outcome != DurableCommandOutcome.Committed)
                        {
                            return acquired.Outcome == DurableCommandOutcome.NoOp
                                ? await ParkAsync(
                                    context,
                                    DurableParkReason.Poison,
                                    $"Scoped resource acquisition for '{lease.HolderKey}' was rejected.",
                                    CancellationToken.None).ConfigureAwait(false)
                                : Conflict(acquired);
                        }

                        currentVersion = acquired.StreamVersion;
                        commands++;
                        // PendingCommit and the acquisition fact are already durable. Recovery
                        // can adopt the grant or wait for promotion without another acquire.
                        if (context.AdmissionToken.IsCancellationRequested || BudgetReached(context, commands, elapsed))
                            return new DurableSegmentResult(DurableSegmentOutcome.BudgetExhausted, CommittedProgress: true);

                        var reloaded = await ReloadAggregateAsync(context, cancellationToken)
                            .ConfigureAwait(false);
                        if (reloaded.StreamVersion != currentVersion)
                        {
                            return new DurableSegmentResult(
                                DurableSegmentOutcome.Conflict,
                                "Scoped resource acquisition stream moved before result inspection.");
                        }

                        if (context.AdmissionToken.IsCancellationRequested || BudgetReached(context, commands, elapsed))
                            return new DurableSegmentResult(DurableSegmentOutcome.BudgetExhausted, CommittedProgress: true);

                        if (reloaded.WaitState.HasWait(wait))
                        {
                            var queued = await CommitQueuedLeaseAsync(context, execution, state,
                                ownedObligations, lease, currentVersion).ConfigureAwait(false);
                            if (queued.Outcome != DurableCommandOutcome.Committed)
                            {
                                return Conflict(queued);
                            }

                            currentVersion = queued.StreamVersion;
                            commands++;
                            if (BudgetReached(context, commands, elapsed))
                            {
                                return new DurableSegmentResult(
                                    DurableSegmentOutcome.BudgetExhausted,
                                    CommittedProgress: true);
                            }

                            // A resource miss parks only its exact fiber. Other roots, branches, or
                            // items that remain runnable continue within this segment. Once none
                            // remain, ResolveNoRunnableFiberAsync returns the suspended boundary.
                            continue;
                        }

                        var acquiredLeaseTickets = CommittedLeaseTickets(reloaded, lease.HolderKey!);
                        if (!CoversLeaseRequest(lease, acquiredLeaseTickets))
                        {
                            return await ParkAsync(context with { Aggregate = reloaded }, DurableParkReason.Poison,
                                $"Scoped grant for '{lease.HolderKey}' is missing its committed tickets.",
                                cancellationToken).ConfigureAwait(false);
                        }

                        var activationProof = await context.Processor.ReadLeaseReservationAsync(
                            LeaseOwner(context.InstanceId, execution, lease), acquiredLeaseTickets, currentVersion.Value, cancellationToken).ConfigureAwait(false);
                        if (context.Processor.UsesSerializedLeaseOwnership && activationProof is null)
                            return new DurableSegmentResult(DurableSegmentOutcome.Conflict, "Reservation changed before scoped activation.");
                        if (context.AdmissionToken.IsCancellationRequested || BudgetReached(context, commands, elapsed))
                            return new DurableSegmentResult(DurableSegmentOutcome.BudgetExhausted, CommittedProgress: true);
                        ownedObligations[leaseIndex] = ActivateLease(lease, acquiredLeaseTickets);
                        var advanced = FiberReducer.Resume(blocked) with
                        {
                            InstructionId = RequiredNext(instruction)
                        };
                        execution = execution with
                        {
                            Fibers = new Dictionary<FiberId, FiberRecord>(execution.Fibers)
                            {
                                [fiber.Id] = advanced
                            },
                            Scheduler = FiberScheduler.EnqueueResumed(execution.Scheduler, [fiber.Id])
                        };
                        var activated = await context.ObserveCommitAsync(context.Processor.ProcessAsync(
                            new DurableStepCompletedCommand(
                                CommandId.New(),
                                context.InstanceId,
                                context.TimeProvider.GetUtcNow(),
                                $"{instruction.Path}:lease-activated",
                                BuildEnvelope(context, execution, state, ownedObligations))
                            {
                                ExpectedStreamVersion = currentVersion
                            },
                            CancellationToken.None)).ConfigureAwait(false);
                        if (activated.Outcome != DurableCommandOutcome.Committed)
                        {
                            return Conflict(activated);
                        }

                        currentVersion = activated.StreamVersion;
                        commands++;
                        await ReportActivationAsync(context, execution, lease, activated.StreamVersion, activationProof,
                            acquiredLeaseTickets, cancellationToken).ConfigureAwait(false);
                        var confirmation = await EnsureLeaseConfirmedAsync(context, execution, state, ownedObligations,
                            lease, currentVersion, cancellationToken).ConfigureAwait(false);
                        if (confirmation is not null) return confirmation;
                        break;
                    }
                    case CompiledInstructionKind.ReleaseResources:
                    {
                        var lease = FindScopedLease(fiber, ownedObligations);
                        if (lease is null ||
                            lease.LeasePhase is not (
                                nameof(DurableLeaseObligationPhase.Held) or
                                nameof(DurableLeaseObligationPhase.ReviewMarked) or
                                nameof(DurableLeaseObligationPhase.AmbiguousHeld)) ||
                            string.IsNullOrWhiteSpace(lease.HolderKey))
                        {
                            var rejected = await context.ObserveCommitAsync(context.Processor.ProcessAsync(
                                new DurableStepFailedCommand(
                                    CommandId.New(),
                                    context.InstanceId,
                                    context.TimeProvider.GetUtcNow(),
                                    instruction.Path,
                                    "SFE-RUN-002: LeaseAncestryViolation.",
                                    BuildEnvelope(context, execution, state, ownedObligations))
                                {
                                    ExpectedStreamVersion = currentVersion,
                                    PreserveOwnership = true
                                },
                                CancellationToken.None)).ConfigureAwait(false);
                            return rejected.Outcome == DurableCommandOutcome.Committed
                                ? DurableSegmentResult.Terminal
                                : Conflict(rejected);
                        }

                        if (!NeedsQuarantine(lease) && context.Processor.UsesSerializedLeaseOwnership)
                            return await BeginSettlementAsync(context, execution, fiber, state, ownedObligations,
                                lease, currentVersion, consumedWaitId, null, null, null,
                                cancellationToken).ConfigureAwait(false);

                        if (!NeedsQuarantine(lease))
                            ownedObligations[ownedObligations.IndexOf(lease)] = lease with { LeasePhase = "Released" };
                        return await PublishLeaseExitAsync(context, execution, fiber, state, ownedObligations,
                            lease, currentVersion, cancellationToken).ConfigureAwait(false);
                    }
                    case CompiledInstructionKind.If:
                    case CompiledInstructionKind.LoopCheck:
                        execution = await SelectAsync(context, execution,
                            () => ExecuteConditionInstruction(execution, fiber, instruction, state), cancellationToken).ConfigureAwait(false);
                        break;
                    case CompiledInstructionKind.IfJoin:
                    case CompiledInstructionKind.LoopBack:
                    case CompiledInstructionKind.LoopExit:
                        execution = AdvanceStructuralInstruction(execution, fiber, instruction);
                        break;
                    case CompiledInstructionKind.Step:
                    {
                        var dispatchLease = fiber.AttemptInFlight ? FindActiveScopedLease(fiber, ownedObligations) : null;
                        DurableAdmissionWitnesses.Coordinate? dispatchCoordinate = dispatchLease is null ? null
                            : AdmissionCoordinate(execution, fiber, instruction, dispatchLease);
                        // Inspection grants no ownership. Recheck by claiming after taking
                        // both execution scopes, before the author can run.
                        var observedAdmission = dispatchCoordinate is { } coordinate
                            ? context.Processor.Admissions.Inspect(coordinate, currentVersion)
                            : (DurableAdmissionWitnesses.Observation?)null;
                        if (observedAdmission == DurableAdmissionWitnesses.Observation.Busy) return LocalAdmissionBusy();
                        // A pending retry has an ordinal and eligibility instant, but no
                        // attempt budget until capacity is available. Recovered admissions
                        // retain their original deadline and can expire without taking a slot.
                        var expiredBeforeDispatch = fiber.TimeoutDeadline is { } originalDeadline &&
                            originalDeadline <= await DecisionTimeAsync(context, cancellationToken).ConfigureAwait(false);
                        // Reading the persisted deadline can spend the remaining admission window.
                        // An expired attempt still settles without entering user code.
                        if (!expiredBeforeDispatch && BudgetReached(context, commands, elapsed))
                            return new DurableSegmentResult(DurableSegmentOutcome.BudgetExhausted,
                                CommittedProgress: commands > 0);
                        var stepThrottleOwner = new StepThrottleOwner(context.InstanceId, fiber.Id);
                        if (!expiredBeforeDispatch &&
                            !ReserveStepThrottle(instruction, stepThrottleOwner, grantedStepThrottles))
                        {
                            // The retry checkpoint already records an eligible, unentered
                            // attempt. With no other runnable branch, wait on that durable
                            // position instead of spending two follow-ups parking and waking.
                            if (context.SingleCommand && fiber is { RetryAttempt: > 1, AttemptInFlight: false } &&
                                execution.Scheduler.RunnableFiberIds.Count == 1)
                            {
                                var (lease, stopped) = await WaitForThrottleAsync(context, execution, fiber,
                                    instruction, cancellationToken).ConfigureAwait(false);
                                if (stopped is not null) return stopped;
                                if (lease is not null) grantedStepThrottles.Add(stepThrottleOwner, lease);
                                continue;
                            }

                            var obligation = StepThrottleObligation(fiber, instruction);
                            var blockedFiber = FiberReducer.Block(
                                fiber,
                                FiberBlockedReason.Resource,
                                obligation);
                            execution = execution with
                            {
                                Fibers = new Dictionary<FiberId, FiberRecord>(execution.Fibers)
                                {
                                    [fiber.Id] = blockedFiber
                                },
                                Scheduler = FiberScheduler.CompleteTurn(
                                    execution.Scheduler,
                                    fiber.Id,
                                    requeueSelected: false)
                            };
                            var blocked = await context.ObserveCommitAsync(context.Processor.ProcessAsync(
                                new DurableYieldCommand(
                                    CommandId.New(),
                                    context.InstanceId,
                                    context.TimeProvider.GetUtcNow(),
                                    $"{instruction.Path}:step-throttle-wait",
                                    BuildEnvelope(context, execution, state, ownedObligations))
                                {
                                    ExpectedStreamVersion = currentVersion
                                },
                                cancellationToken)).ConfigureAwait(false);
                            if (blocked.Outcome != DurableCommandOutcome.Committed)
                            {
                                return Conflict(blocked);
                            }

                            currentVersion = blocked.StreamVersion;
                            commands++;
                            continue;
                        }

                        PhysicalDispatch? authorized = null;
                        var resourceBinding = instruction.Policy.Resource;
                        using var local = resourceBinding is not null && !expiredBeforeDispatch &&
                            context.Processor.Definitions is { } catalog ? context.Processor.Runtime.LocalAdmission(
                                catalog.ExecutionResources, resourceBinding.Resource, context.TimeProvider) : null;
                        if (!fiber.AttemptInFlight || resourceBinding is not null && !expiredBeforeDispatch)
                        {
                            var admissionLease = FindActiveScopedLease(fiber, ownedObligations);
                            var admissionOwner = admissionLease is null ? null : DurableInstanceOwner.For(context.InstanceId);
                            if (fiber.RetryAttempt > 1 && admissionOwner is not null &&
                                !await admissionOwner.CanAdmitRetryAsync(checked((long)execution.ContinueAsNewGeneration),
                                    fiber.LogicalOperationKey!, fiber.RetryAttempt, cancellationToken).ConfigureAwait(false))
                                return LocalAdmissionBusy();
                            var now = await DecisionTimeAsync(context, cancellationToken).ConfigureAwait(false);
                            if (execution.WorkflowDeadline <= now) continue;
                            if (fiber.RetryNotBefore > now)
                                return new DurableSegmentResult(DurableSegmentOutcome.BudgetExhausted,
                                    "Retry eligibility is still pending.", CommittedProgress: commands != 0);
                            var beforeAdmission = execution;
                            var admittedFiber = fiber with
                            {
                                RetryAttempt = fiber.RetryAttempt > 0 ? fiber.RetryAttempt : 1,
                                RetryNotBefore = null,
                                TimeoutDeadline = fiber.AttemptInFlight ? fiber.TimeoutDeadline :
                                    instruction.Policy.Timeout is { } stepTimeout
                                    ? now.Add(stepTimeout)
                                    : null,
                                LogicalOperationKey = fiber.LogicalOperationKey ??
                                    LogicalOperationKey(execution, fiber, instruction),
                                AttemptInFlight = true
                            };
                            execution = execution with
                            {
                                Fibers = new Dictionary<FiberId, FiberRecord>(execution.Fibers)
                                {
                                    [fiber.Id] = admittedFiber
                                },
                                // A timed admission and its first dispatch share a scheduler turn.
                                // Rotating here spends a sibling's budget before any author can run.
                                Scheduler = resourceBinding is not null || instruction.Policy.Timeout is not null ? execution.Scheduler : FiberScheduler.CompleteTurn(
                                    execution.Scheduler,
                                    fiber.Id,
                                    requeueSelected: true)
                            };
                            // The fenced retry decision already carries certainty. A local claim
                            // can defer competing work but cannot change that classification.
                            if (fiber.RetryAttempt > 1 && admissionLease?.LeasePhase is "Held" or "ReviewMarked")
                            {
                                var prior = context.Processor.Admissions.Inspect(
                                    AdmissionCoordinate(execution, fiber, instruction, admissionLease), currentVersion);
                                if (prior == DurableAdmissionWitnesses.Observation.Busy) return LocalAdmissionBusy();
                            }
                            if (context.AdmissionToken.IsCancellationRequested || BudgetReached(context, commands, elapsed))
                                return new DurableSegmentResult(DurableSegmentOutcome.BudgetExhausted,
                                    CommittedProgress: commands > 0);
                            using var freshAdmission = admissionLease?.LeasePhase is "Held" or "ReviewMarked"
                                ? context.Processor.Admissions.Begin(AdmissionCoordinate(execution, admittedFiber, instruction, admissionLease), currentVersion)
                                : null;
                            if ((admissionLease?.LeasePhase is "Held" or "ReviewMarked") && freshAdmission is null) return LocalAdmissionBusy();
                            OrdinaryAdmission? ordinary = null;
                            StructuredExecutionState? parking = null;
                            var waitId = Guid.Empty;
                            if (resourceBinding is not null)
                            {
                                if (admissionLease is not null || context.Processor.EventStore is not IOrdinaryAdmissionStore ||
                                    context.Processor.Definitions is not { } definitions ||
                                    DurableInstanceOwner.For(context.InstanceId) is not { } owner ||
                                    context.Processor.Runtime.Partition is not { } partition)
                                    throw new NotSupportedException("Atomic ordinary dispatch requires a capable store and owner.");
                                authorized = new PhysicalDispatch(Guid.CreateVersion7(), owner.Grant,
                                    checked((long)execution.ContinueAsNewGeneration), admittedFiber.LogicalOperationKey!,
                                    admittedFiber.RetryAttempt, false, admittedFiber.TimeoutDeadline);
                                ordinary = new(definitions.AdmissionPolicy(resourceBinding), partition, fiber.Id.Value,
                                    instruction.Path, authorized);
                                waitId = resuming ?? authorized.Id;
                                local?.Select(waitId, authorized, resourceBinding.WorkloadClass);
                                parking = ReconcileAdmission(beforeAdmission with
                                {
                                    Fibers = new Dictionary<FiberId, FiberRecord>(beforeAdmission.Fibers)
                                    {
                                        [fiber.Id] = FiberReducer.Block(fiber, FiberBlockedReason.Resource,
                                            OrdinaryWait.Prefix + waitId.ToString("N"))
                                    },
                                    Scheduler = FiberScheduler.CompleteTurn(beforeAdmission.Scheduler, fiber.Id, false)
                                });
                            }
                            using var protectedAdmission = admissionOwner?.AdmittingProtected(admittedFiber.LogicalOperationKey!);
                            var admitted = await context.ObserveCommitAsync(context.Processor.ProcessAsync(
                                new DurableYieldCommand(
                                    CommandId.New(),
                                    context.InstanceId,
                                    now,
                                    $"{instruction.Path}:attempt-admission",
                                    BuildEnvelope(context, execution, state, ownedObligations))
                                {
                                    Ordinary = ordinary,
                                    Local = local,
                                    Parking = parking is null ? null :
                                        (waitId, BuildEnvelope(context, parking, state, ownedObligations),
                                            new OrdinaryVisitBudget(elapsed, context.Budget.MaxSegmentDuration)
                                                { Local = local?.Decision }),
                                    ExpectedStreamVersion = currentVersion
                                },
                                cancellationToken)).ConfigureAwait(false);
                            if (admitted.Outcome != DurableCommandOutcome.Committed)
                            {
                                return Conflict(admitted);
                            }

                            if (admitted.Parked is not null)
                            {
                                triedWaits.Add(waitId);
                                execution = parking!;
                                currentVersion = admitted.StreamVersion;
                                commands++;
                                if (FiberScheduler.SelectNext(execution.Scheduler) is null &&
                                    execution.Fibers.Values.All(f => OrdinaryWait.Parse(f.Blocked?.ObligationId) is not { } id ||
                                        triedWaits.Contains(id)))
                                    return DurableSegmentResult.Suspended;
                                continue;
                            }
                            freshAdmission?.Acknowledge(admitted.StreamVersion);
                            immediateDispatchPending = freshAdmission is not null;
                            if (ordinary is null && (context.SingleCommand || (instruction.Policy.Timeout is not null &&
                                (!stepThrottles.IsConfigured(instruction.StepType) || BudgetReached(context, commands + 1, elapsed)))))
                            {
                                return DurableSegmentResult.PolicyBoundary with { ImmediateDispatchPending = true };
                            }

                            currentVersion = admitted.StreamVersion;
                            commands++;
                            if (ordinary is null) continue;
                            // Keep the exact committed dispatch in this turn only. Recovery
                            // always proposes a fresh id against the same absolute deadline.
                            fiber = admittedFiber;
                        }

                        // Acquire before dispatch and hold through outcome commit.
                        // A second local driver observes a busy instance, never a failed continuation.
                        using var stepCancellation = context.Processor.TryEnterStep(context.InstanceId, cancellationToken);
                        if (stepCancellation is null) return LocalAdmissionBusy();
                        stepCancellation.Dispatch = authorized;
                        stepCancellation.Local = local;
                        var register = context.Processor.Runtime.Authority is null
                            ? context.Processor.TryEnterActivity : null;
                        await using var activity = register is null ? null :
                            await register(context.InstanceId, stepCancellation.SignalActivity, cancellationToken).ConfigureAwait(false);
                        if (register is not null && activity is null) return LocalAdmissionBusy();
                        var excludesEntry = dispatchLease?.LeasePhase is "Held" or "ReviewMarked" &&
                            DurableInstanceOwner.For(context.InstanceId) is { } activeOwner &&
                            await activeOwner.ExcludesEntryAsync(checked((long)execution.ContinueAsNewGeneration),
                                fiber.LogicalOperationKey!, Math.Max(1, fiber.RetryAttempt), fiber.TimeoutDeadline,
                                cancellationToken).ConfigureAwait(false);
                        if (dispatchLease?.LeasePhase is "Held" or "ReviewMarked" && !excludesEntry &&
                            (context.Processor.Runtime.Authority is not null ||
                             observedAdmission == DurableAdmissionWitnesses.Observation.Missing))
                            return await CommitRecoveredAmbiguityAsync(context, execution, fiber, instruction, state,
                                ownedObligations, dispatchLease, currentVersion, cancellationToken).ConfigureAwait(false);
                        grantedStepThrottles.Remove(stepThrottleOwner, out var stepThrottleLease);
                        await using var ownedStepThrottleLease = stepThrottleLease;
                        DurableAdmissionWitnesses.Claim? dispatchClaim = null;
                        if (dispatchCoordinate is { } claimedCoordinate)
                        {
                            var claimResult = context.Processor.Admissions.TryClaim(claimedCoordinate, currentVersion,
                                dispatchLease!.LeasePhase == "AmbiguousHeld" || excludesEntry, out dispatchClaim);
                            if (claimResult == DurableAdmissionWitnesses.Observation.Busy) return LocalAdmissionBusy();
                            if (claimResult == DurableAdmissionWitnesses.Observation.Missing)
                                return await CommitRecoveredAmbiguityAsync(context, execution, fiber, instruction, state,
                                    ownedObligations, dispatchLease, currentVersion, cancellationToken).ConfigureAwait(false);
                        }
                        using var ownedDispatchClaim = dispatchClaim;
                        DurableSegmentResult? rejectedEntry = null;
                        bool WithinAdmissionBudget()
                        {
                            if (!BudgetReached(context, authorized is null ? commands : commands - 1, elapsed)) return true;
                            rejectedEntry = new DurableSegmentResult(DurableSegmentOutcome.BudgetExhausted,
                                CommittedProgress: commands > 0);
                            return false;
                        }
                        async ValueTask<bool> AuthorizePreparedEntryAsync()
                        {
                            if (ownedDispatchClaim is null || activity is not null)
                            {
                                // Cancellation or settlement may precede the activity registration.
                                var tail = await context.Processor.EventStore.LoadTailAsync(
                                    new WorkflowStreamId(context.InstanceId), currentVersion, cancellationToken).ConfigureAwait(false);
                                if (tail.Count != 0) return false;
                                if (ownedDispatchClaim is null) return WithinAdmissionBudget();
                            }
                            if (!ownedDispatchClaim.IsCurrent) return false;
                            rejectedEntry = await EnsureLeaseConfirmedAsync(context, execution, state, ownedObligations,
                                dispatchLease!, currentVersion, cancellationToken).ConfigureAwait(false);
                            return rejectedEntry is null && !context.AdmissionToken.IsCancellationRequested &&
                                WithinAdmissionBudget() && ownedDispatchClaim.AuthorizeEntry();
                        }
                        var executed = expiredBeforeDispatch ? TimedOutPolicyStep(context, execution, fiber,
                            new SerializedPayload(CoreWorkflowValueCodec.Format, CoreWorkflowValueCodec.Serialize(state, typeof(TState), out _)), instruction)
                            : await ExecutePolicyStepAsync(
                            context,
                            execution,
                            fiber,
                            instruction,
                            state,
                            resumedEvent,
                            ownedObligations,
                            ownedStepThrottleLease!,
                            cancellationToken,
                            AuthorizePreparedEntryAsync,
                            stepCancellation).ConfigureAwait(false);
                        stepCancellation.RequireActivity();
                        if (executed.AdmissionRetired && (context.AdmissionToken.IsCancellationRequested ||
                            rejectedEntry?.Outcome == DurableSegmentOutcome.BudgetExhausted))
                            ownedDispatchClaim?.ReturnBeforeEntry();
                        if (executed.AdmissionRetired && authorized is not null &&
                            (local is not null || rejectedEntry?.Outcome == DurableSegmentOutcome.BudgetExhausted) &&
                            DurableInstanceOwner.For(context.InstanceId) is { } currentOwner)
                            await currentOwner.WithdrawUnenteredAsync(authorized).ConfigureAwait(false);
                        if (executed.AdmissionRetired)
                            return rejectedEntry ?? new DurableSegmentResult(DurableSegmentOutcome.Conflict, "Local physical-entry authority was retired.");
                        execution = executed.Execution;
                        fiber = executed.Fiber;
                        state = executed.State;
                        if (executed.WorkflowExpired)
                        {
                            var expiredAt = context.TimeProvider.GetUtcNow();
                            QuarantineCapacityReservations(ownedObligations, expiredAt);
                            return await TimeoutWorkflowAsync(context, execution.WorkflowDeadline!.Value, currentVersion,
                                BuildEnvelope(context, execution, state, ownedObligations),
                                HasQuarantinedCapacity(ownedObligations), expiredAt).ConfigureAwait(false);
                        }
                        if (executed.OperatorCancelled)
                        {
                            var cancelled = await context.ObserveCommitAsync(context.Processor.FinalizeCancellationAsync(
                                context.InstanceId,
                                context.TimeProvider.GetUtcNow(),
                                CancellationToken.None)).ConfigureAwait(false);
                            return cancelled.Outcome is DurableCommandOutcome.Committed or DurableCommandOutcome.NoOp
                                ? DurableSegmentResult.Terminal
                                : Conflict(cancelled);
                        }

                        using var decisionScope = DurableInstanceOwner.For(context.InstanceId)?
                            .Deciding(stepCancellation.Dispatch, executed.StepExpired);
                        var result = executed.Result;
                        if (dispatchLease is not null)
                            await RecordProtectedEffectAsync(context, execution, fiber, instruction, ownedObligations,
                                dispatchLease, stepCancellation.Dispatch, result, executed.StepExpired, resumedEvent is not null)
                                .ConfigureAwait(false);
                        var stepOperationId = StepOperationId.Parse(
                            fiber.LogicalOperationKey ?? LogicalOperationKey(execution, fiber, instruction));
                        var stepAttemptNumber = fiber.RetryAttempt > 0 ? fiber.RetryAttempt : 1;
                        // Shutdown may cancel the step body, but once it returns a result the current
                        // mutation must finish so a surviving host can resume from committed state.
                        var commitCancellationToken = CancellationToken.None;
                        switch (result)
                        {
                            case StepResult.Completed:
                                fiber = ClearStepPolicyState(ClearResume(fiber));
                                execution = CompleteStepTurn(
                                    execution,
                                    fiber,
                                    instruction);
                                RemoveConsumedObligation(ownedObligations, consumedWaitId);
                                var completedEnvelope = BuildEnvelope(
                                    context,
                                    execution,
                                    state,
                                    ownedObligations,
                                    completionState: executed.CompletionState);
                                var completed = await context.ObserveCommitAsync(context.Processor.ProcessAsync(
                                    new DurableStepCompletedCommand(
                                        CommandId.New(),
                                        context.InstanceId,
                                        context.TimeProvider.GetUtcNow(),
                                        instruction.Path,
                                        completedEnvelope)
                                    {
                                        ExpectedStreamVersion = currentVersion,
                                        ConsumedResumeWaitIds = ConsumedWaitIds(consumedWaitId),
                                        StepOperationId = stepOperationId,
                                        StepAttemptNumber = stepAttemptNumber
                                    },
                                    commitCancellationToken)).ConfigureAwait(false);
                                if (completed.Outcome != DurableCommandOutcome.Committed)
                                {
                                    return Conflict(completed);
                                }

                                currentVersion = completed.StreamVersion;
                                commands++;
                                if (context.SingleCommand) return DurableSegmentResult.PolicyBoundary;
                                if (BudgetReached(context, commands, elapsed))
                                {
                                    return new DurableSegmentResult(
                                        DurableSegmentOutcome.BudgetExhausted,
                                        CommittedProgress: true);
                                }

                                break;
                            case StepResult.Failed failed:
                            {
                                var attempt = fiber.RetryAttempt > 0 ? fiber.RetryAttempt : 1;
                                if (instruction.Policy.Retry is { } retry &&
                                    attempt < retry.MaxAttempts &&
                                    IsRetryEligible(failed.Error))
                                {
                                    var nextAttempt = checked(attempt + 1);
                                    var failedAt = await DecisionTimeAsync(context, commitCancellationToken).ConfigureAwait(false);
                                    var retryAdmissionAt = failedAt.Add(retry.Backoff);
                                    // Even a zero-backoff retry may have to wait for the previous
                                    // physical invocation to release its throttle slot.
                                    var retryFiber = ClearResume(fiber) with
                                    {
                                        RetryAttempt = nextAttempt,
                                        RetryNotBefore = retryAdmissionAt,
                                        LogicalOperationKey = fiber.LogicalOperationKey ??
                                            LogicalOperationKey(execution, fiber, instruction),
                                        AttemptInFlight = false,
                                        TimeoutDeadline = null
                                    };
                                    RemoveConsumedObligation(ownedObligations, consumedWaitId);
                                    var retryLease = FindActiveScopedLease(retryFiber, ownedObligations);
                                    using var retryAdmission = retryLease?.LeasePhase is "Held" or "ReviewMarked"
                                        ? context.Processor.Admissions.Begin(AdmissionCoordinate(execution, retryFiber, instruction, retryLease), currentVersion) : null;
                                    if ((retryLease?.LeasePhase is "Held" or "ReviewMarked") && retryAdmission is null) return LocalAdmissionBusy();
                                    if (retry.Backoff > TimeSpan.Zero)
                                    {
                                        var timerId = TimerId.New();
                                        retryFiber = FiberReducer.Block(
                                            retryFiber,
                                            FiberBlockedReason.Retry,
                                            timerId.ToString());
                                        execution = execution with
                                        {
                                            Fibers = new Dictionary<FiberId, FiberRecord>(execution.Fibers)
                                            {
                                                [fiber.Id] = retryFiber
                                            },
                                            Scheduler = FiberScheduler.RemoveRunnable(
                                                execution.Scheduler,
                                                [fiber.Id])
                                        };
                                        ownedObligations.Add(new DurableOwnedObligationState
                                        {
                                            Kind = DurableOwnedObligationKind.Timer,
                                            ObligationId = timerId.ToString(),
                                            FiberId = fiber.Id.Value,
                                            ScopeId = fiber.OwningScopeId?.Value,
                                            RegistrationSequence = AllocateRegistrationSequence(ref execution)
                                        });
                                        var retryAt = retryFiber.RetryNotBefore!.Value;
                                        var scheduled = await context.ObserveCommitAsync(context.Processor.ProcessAsync(
                                            new ScheduleTimerCommand
                                            {
                                                CommandId = CommandId.New(),
                                                InstanceId = context.InstanceId,
                                                RequestedAt = context.TimeProvider.GetUtcNow(),
                                                TimerId = timerId,
                                                FireAt = retryAt,
                                                WakeupName = $"{instruction.Path}:retry:{nextAttempt}",
                                                ConsumedResumeWaitIds = ConsumedWaitIds(consumedWaitId),
                                                FiberId = fiber.Id,
                                                ScopeId = fiber.OwningScopeId,
                                                Envelope = BuildEnvelope(
                                                    context,
                                                    execution,
                                                    state,
                                                    ownedObligations),
                                                ExpectedStreamVersion = currentVersion
                                            },
                                            commitCancellationToken)).ConfigureAwait(false);
                                        if (scheduled.Outcome == DurableCommandOutcome.Committed) retryAdmission?.Acknowledge(scheduled.StreamVersion);
                                        return scheduled.Outcome == DurableCommandOutcome.Committed
                                            ? DurableSegmentResult.Suspended
                                            : Conflict(scheduled);
                                    }

                                    execution = execution with
                                    {
                                        Fibers = new Dictionary<FiberId, FiberRecord>(execution.Fibers)
                                        {
                                            [fiber.Id] = retryFiber
                                        },
                                        Scheduler = instruction.Policy.Timeout is not null ? execution.Scheduler : FiberScheduler.CompleteTurn(
                                            execution.Scheduler,
                                            fiber.Id,
                                            requeueSelected: true)
                                    };
                                    var retryCommitted = await context.ObserveCommitAsync(context.Processor.ProcessAsync(
                                        new DurableYieldCommand(
                                            CommandId.New(),
                                            context.InstanceId,
                                            context.TimeProvider.GetUtcNow(),
                                            $"{instruction.Path}:retry:{nextAttempt}",
                                            BuildEnvelope(context, execution, state, ownedObligations))
                                        {
                                            ExpectedStreamVersion = currentVersion,
                                            ConsumedResumeWaitIds = ConsumedWaitIds(consumedWaitId)
                                        },
                                        commitCancellationToken)).ConfigureAwait(false);
                                    if (retryCommitted.Outcome == DurableCommandOutcome.Committed) retryAdmission?.Acknowledge(retryCommitted.StreamVersion);
                                    return retryCommitted.Outcome == DurableCommandOutcome.Committed
                                        ? DurableSegmentResult.PolicyBoundary with { RetryReady = true }
                                        : Conflict(retryCommitted);
                                }

                                return await CommitInstructionFailureAsync(
                                    context, execution, fiber, instruction, state, ownedObligations, currentVersion,
                                    consumedWaitId, failed.Error.Code, failed.Error.Message, commitCancellationToken,
                                    stepOperationId, stepAttemptNumber,
                                    unhandledRootType: (failed.Error as UnhandledStepException)?.TypeName).ConfigureAwait(false);
                            }
                            case var waitResult when StepResultWaitAccessor.TryGetWait(
                                waitResult,
                                out var waitEventContract,
                                out var waitCorrelationId):
                            {
                                fiber = ClearStepPolicyState(ClearResume(fiber));
                                execution = execution with
                                {
                                    Fibers = new Dictionary<FiberId, FiberRecord>(execution.Fibers)
                                    {
                                        [fiber.Id] = fiber
                                    }
                                };
                                var registration = await RegisterOwnedWaitAsync(
                                    context,
                                    execution,
                                    fiber,
                                    instruction,
                                    state,
                                    ownedObligations,
                                    waitEventContract,
                                    waitCorrelationId,
                                    WaitMode.Resident,
                                    currentVersion,
                                    consumedWaitId,
                                    commitCancellationToken).ConfigureAwait(false);
                                if (registration.Stop is { } stop) return stop;
                                execution = registration.Execution;
                                currentVersion = registration.StreamVersion;
                                commands++;
                                if (registration.MatchedPendingEvent)
                                {
                                    return new DurableSegmentResult(
                                        DurableSegmentOutcome.Yielded,
                                        CommittedProgress: true);
                                }

                                if (BudgetReached(context, commands, elapsed))
                                {
                                    return new DurableSegmentResult(
                                        DurableSegmentOutcome.BudgetExhausted,
                                        CommittedProgress: true);
                                }

                                break;
                            }
                            default:
                                throw new NotSupportedException(
                                    $"Step result '{result.GetType().Name}' is not yet supported by the fiber driver.");
                        }

                        break;
                    }
                    case CompiledInstructionKind.StartScope:
                    {
                        execution = await SelectAsync(context, execution,
                            () => StartScope(execution, fiber, instruction, state), cancellationToken).ConfigureAwait(false);
                        var started = await CommitScopeStartAsync(
                            context, execution, state, ownedObligations, instruction, currentVersion, cancellationToken)
                            .ConfigureAwait(false);
                        if (started.Outcome != DurableCommandOutcome.Committed)
                        {
                            return Conflict(started);
                        }

                        currentVersion = started.StreamVersion;
                        commands++;
                        if (BudgetReached(context, commands, elapsed))
                        {
                            return new DurableSegmentResult(
                                DurableSegmentOutcome.BudgetExhausted,
                                CommittedProgress: true);
                        }

                        break;
                    }
                    case CompiledInstructionKind.BranchReturn:
                    {
                        var branchReturn = await CommitBranchReturnAsync(
                            context,
                            execution,
                            state,
                            fiber,
                            instruction,
                            ownedObligations,
                            consumedWaitId,
                            currentVersion,
                            cancellationToken).ConfigureAwait(false);
                        if (branchReturn.Terminal is { } terminal)
                        {
                            return terminal;
                        }

                        execution = branchReturn.Execution;
                        currentVersion = branchReturn.StreamVersion;
                        commands++;
                        if (BudgetReached(context, commands, elapsed))
                        {
                            return new DurableSegmentResult(
                                DurableSegmentOutcome.BudgetExhausted,
                                CommittedProgress: true);
                        }

                        break;
                    }
                    case CompiledInstructionKind.ContinueAsNew:
                        return await ContinueAsNewAsync(
                            context,
                            execution,
                            state,
                            fiber,
                            instruction,
                            ownedObligations,
                            consumedWaitId,
                            currentVersion,
                            cancellationToken).ConfigureAwait(false);
                    case CompiledInstructionKind.End:
                        return await CompleteAsync(
                            context,
                            execution,
                            state,
                            fiber,
                            instruction,
                            ownedObligations,
                            consumedWaitId,
                            currentVersion,
                            cancellationToken).ConfigureAwait(false);
                    default:
                        throw new NotSupportedException(
                            $"Compiled instruction '{instruction.Kind}' is not yet supported by the fiber driver.");
                }
            }
            catch (InstructionFault fault)
            {
                var cause = fault.InnerException!;
                // Initial root pool rejection preserves the typed start error and commits
                // a terminal history without creating a speculative lease checkpoint.
                var rootRejection = fiber.OwningScopeId is null ? cause as ResourcePoolNotConfiguredException : null;
                var failed = await CommitInstructionFailureAsync(
                    context, execution, fiber, instruction, state, ownedObligations, currentVersion,
                    consumedWaitId, cause is OrcaCoreException known ? known.Code : "WF-STEP-UNHANDLED",
                    cause.Message, cancellationToken,
                    beforeFirstCheckpoint: rootRejection is not null && commands == 0 && context.FiberEnvelope is null)
                    .ConfigureAwait(false);
                return failed.Outcome == DurableSegmentOutcome.Terminal && rootRejection is not null
                    ? failed with { StartRejection = rootRejection } : failed;
            }
        }
    }

    // Mark only errors from authored delegates or a rejected request. Store, replay and
    // interpreter faults must still escape to the driver's retry and recovery policy.
    private sealed class InstructionFault(Exception cause) : Exception(cause.Message, cause);

    private static object? InvokeSelector(Delegate selector, object? argument)
    {
        try { return StructuredInvocationCache.Invoke(selector, argument); }
        catch (TargetInvocationException error) when (error.InnerException is { } cause)
        {
            throw new InstructionFault(cause);
        }
    }
}
