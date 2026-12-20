using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Errors;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Core.Compilation;
using OrcaCore.Core.Definitions;
using OrcaCore.Core.Execution;
using OrcaCore.Core.Internal;
using OrcaCore.Engine.Durable.Aggregates;
using OrcaCore.Engine.Durable.Execution;

namespace OrcaCore.Engine.Durable.Driver;

internal sealed partial class DurableFiberDriverExecutor<TState>
{
    private async ValueTask<InitializationResult> ExecuteInitInstructionAsync(
        DurableDriverContext context,
        StructuredExecutionState execution,
        FiberRecord fiber,
        CompiledInstruction instruction,
        List<DurableOwnedObligationState> ownedObligations,
        StreamVersion currentVersion,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (await DeadlineExpiredAsync().ConfigureAwait(false))
        {
            return await TimeoutBeforeStateAsync().ConfigureAwait(false);
        }

        object? input = null;
        if (context.Aggregate.StartInputPayload is { } payload &&
            context.Aggregate.StartInputContentType is { } contentType)
        {
            var inputType = instruction.InputType ??
                throw new InvalidOperationException($"Init at '{instruction.Path}' has no input type.");
            if (context.Aggregate.StartInputSchemaDigest != WorkflowWireSchema.Digest(inputType))
            {
                throw new WorkflowVersionException("The persisted start input schema does not match the initializer.");
            }
            input = context.Serializer.Deserialize(new SerializedPayload(contentType, payload), inputType);
            cancellationToken.ThrowIfCancellationRequested();
            if (await DeadlineExpiredAsync().ConfigureAwait(false))
            {
                return await TimeoutBeforeStateAsync().ConfigureAwait(false);
            }
        }

        TState state = default!;
        DurableSubscription[]? resolved = null;
        Exception? failure = null;
        try
        {
            state = await SelectAsync(context, execution,
                () => (TState)CoreWorkflowValueCodec.Detach(instruction.CreateInitialState<TState>(input), typeof(TState))!,
                cancellationToken).ConfigureAwait(false);
            if (plan.Subscriptions.Count != 0)
            {
                resolved = await SelectAsync(context, execution, () => plan.Subscriptions.Select(s =>
                    new DurableSubscription(s.Name.Value, s.Resolve(state)?.Value, s.BindingDigest,
                        s.Contracts.Select(member => new DurableSubscriptionMember(
                            member.EventName.Value, member.Version.Value, WorkflowWireSchema.Digest(member.BoundPayloadType),
                            global::OrcaCore.Internal.ResumedPayloadBinding.For(member))).ToArray())).ToArray(),
                    cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException or AccessViolationException
            or SelectorStopped or SelectorObservationFailed) && !cancellationToken.IsCancellationRequested)
        {
            failure = error;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var now = await DecisionTimeAsync(context, cancellationToken).ConfigureAwait(false);
        if (execution.WorkflowDeadline <= now)
        {
            return await TimeoutBeforeStateAsync().ConfigureAwait(false);
        }
        if (failure is null)
        {
            var initialized = MoveTo(execution, fiber, RequiredNext(instruction));
            if (resolved is not null)
            {
                // Commit selector output before any authored work. A crash after
                // this point reloads these keys, including across ContinueAsNew.
                var committed = await context.ObserveCommitAsync(context.Processor.ProcessAsync(
                    new DurableYieldCommand(CommandId.New(), context.InstanceId, now,
                        $"{instruction.Path}:subscriptions", BuildEnvelope(context, initialized, state, ownedObligations,
                            activation: resolved)) { ExpectedStreamVersion = currentVersion },
                    cancellationToken)).ConfigureAwait(false);
                return new InitializationResult(null, default!, ownedObligations,
                    committed.Outcome == DurableCommandOutcome.Committed ? DurableSegmentResult.PolicyBoundary : Conflict(committed));
            }
            return new InitializationResult(initialized, state, ownedObligations, null);
        }

        var failed = await context.ObserveCommitAsync(context.Processor.ProcessAsync(
            new DurableFailCommand(CommandId.New(), context.InstanceId, now,
                $"WF-RUNTIME-FAILED: Init at '{instruction.Path}' failed: {failure.Message}")
            {
                ExpectedStreamVersion = currentVersion
            }, cancellationToken)).ConfigureAwait(false);
        return new InitializationResult(null, default!, ownedObligations,
            failed.Outcome == DurableCommandOutcome.Committed ? DurableSegmentResult.Terminal : Conflict(failed));

        async ValueTask<bool> DeadlineExpiredAsync() => execution.WorkflowDeadline is { } deadline &&
            deadline <= await DecisionTimeAsync(context, cancellationToken).ConfigureAwait(false);

        async ValueTask<InitializationResult> TimeoutBeforeStateAsync()
        {
            var timedOut = await TimeoutWorkflowAsync(context, execution.WorkflowDeadline!.Value, currentVersion, envelope: null,
                preserveOwnership: false).ConfigureAwait(false);
            return new InitializationResult(null, default!, ownedObligations, timedOut);
        }
    }

    private StructuredExecutionState ExecuteConditionInstruction(
        StructuredExecutionState execution,
        FiberRecord fiber,
        CompiledInstruction instruction,
        TState state)
    {
        if (instruction.Operation is not { } condition)
        {
            throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException(
                $"Compiled condition '{instruction.Path}' has no typed binding.");
        }

        var conditionState = ResolveFiberState(execution, fiber, state);
        var matched = InvokeSelector(condition, conditionState) as bool? ??
            throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException(
                $"Compiled condition '{instruction.Path}' did not return a Boolean value.");
        return MoveTo(
            execution,
            fiber,
            matched
                ? RequiredNext(instruction)
                : instruction.AlternateInstructionId ??
                    throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException(
                        $"Condition '{instruction.Path}' has no alternate target."));
    }

    private static StructuredExecutionState AdvanceStructuralInstruction(
        StructuredExecutionState execution,
        FiberRecord fiber,
        CompiledInstruction instruction)
    {
        if (instruction.Kind == CompiledInstructionKind.LoopBack)
        {
            fiber = fiber with { LoopIteration = checked(fiber.LoopIteration + 1) };
        }

        return MoveTo(execution, fiber, RequiredNext(instruction));
    }
}
