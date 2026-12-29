using System.Diagnostics.CodeAnalysis;
using JasperFx;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Wolverine.Persistence.EventSourcing;
using Wolverine.Runtime.Handlers;

namespace Wolverine.Persistence.Sagas;

// GH-5415: the code an event-sourced saga's chain generates
public partial class SagaChain
{
    /// <summary>GH-5415. Is this chain's saga an <see cref="EventSourcedSaga" />?</summary>
    public bool IsEventSourced => SagaType.CanBeCastTo<EventSourcedSaga>();

    [UnconditionalSuppressMessage("Trimming", "IL2072",
        Justification = "SagaType originates from a HandlerCall's HandlerType, which is application-rooted via HandlerDiscovery. Codegen-time only.")]
    private List<Frame> determineEventSourcedFrames(JasperFx.CodeGeneration.GenerationRules rules,
        IServiceContainer container, IPersistenceFrameProvider frameProvider)
    {
        if (frameProvider is not IEventSourcingFrameProvider eventSourcing)
        {
            throw new InvalidSagaException(
                $"{SagaType.FullNameInCode()} is an event-sourced saga, but its storage ({frameProvider.GetType().FullNameInCode()}) is not an event store. " +
                "Event-sourced sagas are kept by Marten, Polecat or Fisher: integrate one with IntegrateWithWolverine().");
        }

        if (IdNotProvidedCalls.Length != 0)
        {
            throw new InvalidSagaException(
                $"{SagaType.FullNameInCode()} declares {IdNotProvided}(), which event-sourced sagas do not support yet.");
        }

        var sagaCreator = StartingCalls.Concat(ExistingCalls).Concat(NotFoundCalls).Concat(CompensateCalls)
            .FirstOrDefault(x => x.Creates.Any(v => v.VariableType == SagaType));
        if (sagaCreator != null)
        {
            throw new InvalidSagaException(
                $"{SagaType.FullNameInCode()}.{sagaCreator.Method.Name}() returns the saga itself. An event-sourced saga's methods return events and messages, never the saga: its state comes only from its events.");
        }

        IsTransactional = true;
        ReturnVariableActionSource = new EventSourcedSagaReturnActionSource(SagaType, eventSourcing.StoreName);

        var findSagaId = SagaIdMember == null
            ? (Frame)new PullSagaIdFromEnvelopeFrame(SagaType, frameProvider.DetermineSagaIdType(SagaType, this, container))
            : new PullSagaIdFromMessageFrame(MessageType, SagaType, SagaIdMember);
        var sagaId = findSagaId.Creates.First();

        var load = eventSourcing.BuildLoadAggregateFrame(new AggregateLoadRequest(SagaType, sagaId,
            ModelConcurrencyStyle.Optimistic, null, false, false));
        var stream = AggregateHandling.FindEventStreamVariable(load, SagaType, eventSourcing);

        var guard = new EventSourcedSagaGuardFrame(SagaType, stream);
        var saga = guard.Saga;
        var archiveWhenCompleted = SagaType.HasAttribute<ArchiveWhenCompletedAttribute>();

        // Messages a NotFound method returns are sent: there is no stream to append them to
        foreach (var call in NotFoundCalls)
        {
            foreach (var created in call.Creates) created.UseReturnAction(new CascadeMessage(created));
        }

        // GH-7022. A before method that needs the saga runs once it is loaded and before the saga's handler
        var middlewareOnTheSaga = middlewareThatNeedsTheSaga();

        var nullPath = eventSourcedNullPath(container, frameProvider, sagaId, saga, stream, archiveWhenCompleted).ToArray();
        var completedPath = eventSourcedCompletedPath(sagaId, saga).ToArray();
        var existsPath = eventSourcedExistsPath(container, frameProvider, sagaId, saga, stream, archiveWhenCompleted,
            middlewareOnTheSaga).ToArray();

        guard.UsePaths(nullPath, completedPath, existsPath);

        var list = new List<Frame> { findSagaId, load, guard };

        // GH-6258 / C4: an event-sourced actor's fetch is served from its slot's memory through the store's write cache
        if (IsActor) list.Insert(1, actorsFeature.EnterEventSourcedFrame(SagaType, sagaId));

        var frames = Middleware.Except(middlewareOnTheSaga).Concat(container.TryCreateConstructorFrames(Handlers)).Concat(list)
            // GH-6898
            .Concat(Wolverine.Middleware.CommitFailureFrame.Wrap(this, Postprocessors, rules,
                Wolverine.Middleware.CommitFailureStyle.MessageHandler))
            .Concat(PostCommitPostprocessors)
            .ToList();

        // GH-6258: an event-sourced actor's registry row and reminders are kept up to date once its message succeeded
        if (IsActor) frames.Add(actorsFeature.RetainEventSourcedFrame(SagaType, stream, saga, sagaId));

        return frames;
    }

    private IEnumerable<Frame> eventSourcedNullPath(IServiceContainer container, IPersistenceFrameProvider frameProvider,
        Variable sagaId, Variable saga, Variable stream, bool archiveWhenCompleted)
    {
        if (MessageType.CanBeCastTo<TimeoutMessage>())
        {
            yield return new ReturnFrame();
            yield break;
        }

        if (StartingCalls.Length != 0)
        {
            // StartOrHandle, or an instance Start, works on a new saga with nothing applied to it yet
            if (StartingCalls.Any(x => !x.Method.IsStatic))
            {
                yield return new CreateMissingSagaFrame(saga, this);
            }

            yield return new SetSagaIdFrame(sagaId, SagaType);

            foreach (var call in StartingCalls)
            {
                yield return call;
                foreach (var frame in call.Creates.SelectMany(x => x.ReturnAction(this).Frames())) yield return frame;
            }

            if (tracksUndoSteps) yield return SagaUndoFrame.AfterEventSourced(stream);
            if (usesReplacingTimeouts) yield return new RecordSagaTimeoutsFrame(stream, true);

            // GH-6731
            foreach (var frame in eventSourcedLinkFramesBeforeCompletion(stream, saga, sagaId, true)) yield return frame;

            yield return new AfterEventSourcedSagaHandlingFrame(stream, saga, archiveWhenCompleted);

            // GH-6731: after Wolverine's own SagaCompleted, which the child's report carries
            foreach (var frame in eventSourcedLinkFramesAfterCompletion(stream, saga, sagaId)) yield return frame;

            // GH-6258: a new event-sourced actor's declared reminders, and any it scheduled, are written with its events
            if (IsActor) yield return actorsFeature.FlushEventSourcedRemindersFrame(SagaType, stream, saga, sagaId, true);

            // GH-6898. Under the saga's OnCommitFailed methods. A stream that already exists is translated first, so
            // an OnCommitFailed method for it sees what the saga's own Start would have thrown
            foreach (var frame in wrapCommit(new TranslateStreamCollisionFrame(
                         frameProvider.CommitUnitOfWorkFrame(saga, container), SagaType, sagaId)))
            {
                yield return frame;
            }
        }
        else if (NotFoundCalls.Length != 0)
        {
            foreach (var call in NotFoundCalls)
            {
                call.TrySetArgument(sagaId);
                yield return call;
                foreach (var frame in call.Creates.SelectMany(x => x.ReturnAction(this).Frames())) yield return frame;
            }
        }
        else
        {
            yield return whenTheSagaIsMissing(saga, sagaId);
        }
    }

    // GH-6731: what an event-sourced child and parent saga append to their streams before Wolverine's SagaCompleted
    private IEnumerable<Frame> eventSourcedLinkFramesBeforeCompletion(Variable stream, Variable saga, Variable sagaId,
        bool starting)
    {
        if (starting && childSagas.ChildTypes.Contains(SagaType))
        {
            yield return Children.EventSourcedSagaLinksFrame.CaptureParent(stream, saga, sagaId);
        }

        if (childSagas.ParentTypes.Contains(SagaType))
        {
            yield return Children.EventSourcedSagaLinksFrame.RecordChildren(stream, saga, sagaId);
        }
    }

    // GH-6731: a completed event-sourced child reports to its parent, unless the parent cancelled it
    private IEnumerable<Frame> eventSourcedLinkFramesAfterCompletion(Variable stream, Variable saga, Variable sagaId)
    {
        if (childSagas.ChildTypes.Contains(SagaType) && !IsChildCancellationChain)
        {
            yield return Children.EventSourcedSagaLinksFrame.ReportToParent(stream, saga, sagaId);
        }
    }

    // As DetermineRetainedSagaCompletedSteps, except that the messages the copied NotFound methods return are sent: the
    // saga's own return value source would append them to its stream
    private IEnumerable<Frame> eventSourcedCompletedPath(Variable sagaId, Variable saga)
    {
        if (MessageType.CanBeCastTo<TimeoutMessage>())
        {
            yield return new ReturnFrame();
            yield break;
        }

        if (NotFoundCalls.Length != 0)
        {
            foreach (var original in NotFoundCalls)
            {
                var call = new MethodCall(original.HandlerType, original.Method) { CommentText = original.CommentText };
                foreach (var alias in original.Aliases) call.Aliases[alias.Key] = alias.Value;

                call.TrySetArgument(sagaId);
                yield return call;
                foreach (var created in call.Creates)
                {
                    foreach (var frame in new CascadeMessage(created).Frames()) yield return frame;
                }
            }
        }
        else if (StartingCalls.Length != 0)
        {
            yield return new SkipStartOfCompletedSagaFrame(SagaType, sagaId);
            yield return new ReturnFrame();
        }
        else
        {
            yield return whenTheSagaIsMissing(saga, sagaId);
        }
    }

    /// <summary>
    ///     GH-7022. The middleware an event-sourced saga's chain can only run once the saga is loaded: a before method
    ///     (<c>Validate</c>, <c>Before</c>, <c>Load</c> and the like) declared on the saga as an instance method, or one
    ///     that takes the saga as an argument, together with the frames that act on what it returns, such as the
    ///     <see cref="HandlerContinuation" /> check. The saga is the aggregate of its stream, and the frame that reads it
    ///     also holds the handler and the commit, so these go at the top of the branch for a saga that exists. A saga
    ///     that does not exist yet, or has completed, has nothing to call them on, and they are skipped
    /// </summary>
    private Frame[] middlewareThatNeedsTheSaga()
    {
        var moved = new List<Frame>();
        var results = new HashSet<Variable>(ReferenceEqualityComparer.Instance);

        foreach (var frame in Middleware)
        {
            if (!callsTheSaga(frame) && !inputsOf(frame).Any(results.Contains)) continue;

            moved.Add(frame);
            results.UnionWith(frame.Creates);
        }

        return moved.ToArray();
    }

    private bool callsTheSaga(Frame frame)
    {
        if (frame is not MethodCall call) return false;

        if (!call.Method.IsStatic && call.HandlerType != typeof(object) && SagaType.CanBeCastTo(call.HandlerType) &&
            call.HandlerType.CanBeCastTo<Saga>())
        {
            return true;
        }

        return call.Method.GetParameters().Any(x => x.ParameterType == SagaType);
    }

    // What a frame takes, as far as it is known before the frames are arranged
    private static IEnumerable<Variable> inputsOf(Frame frame)
    {
        foreach (var variable in frame.Uses) yield return variable;

        if (frame is MethodCall call)
        {
            foreach (var argument in call.Arguments)
            {
                if (argument != null) yield return argument;
            }
        }
    }

    private IEnumerable<Frame> eventSourcedExistsPath(IServiceContainer container, IPersistenceFrameProvider frameProvider,
        Variable sagaId, Variable saga, Variable stream, bool archiveWhenCompleted, Frame[] middlewareOnTheSaga)
    {
        // A message that only starts the saga, for a saga that already exists, is refused as a duplicate start
        if (ExistingCalls.Length == 0 && CompensateCalls.Length == 0 && StartingCalls.Length != 0)
        {
            yield return new RefuseStartOfExistingSagaFrame(SagaType, sagaId);
            yield break;
        }

        yield return new SetSagaIdFrame(sagaId, SagaType);

        var body = new List<Frame>();

        // GH-6957: an actor's OnActivated method runs on a copy that has just come into memory, before anything else
        // is called on it
        if (IsActor && actorsFeature.ActivationFrame(SagaType, saga) is { } activate) body.Add(activate);

        // GH-7022: the saga's own before methods, and their stop checks, ahead of its handler
        body.AddRange(middlewareOnTheSaga);

        // GH-5673: a step's reply confirms the undo entries pushed before the step
        if (tracksUndoSteps) body.Add(SagaUndoFrame.Before(saga));

        foreach (var call in ExistingCalls)
        {
            body.Add(call);
            body.AddRange(call.Creates.SelectMany(x => x.ReturnAction(this).Frames()));
        }

        if (CompensateCalls.Length != 0)
        {
            body.Add(new CompensateEventSourcedSagaFrame(stream, MessageType));
        }

        // GH-5673: a reply about an undo message of the saga's sequential unwind
        if (IsUndoReplyChain) body.Add(new ContinueUnwindFrame(stream, MessageType, true));

        // GH-5673: the undo entries the handler pushed are tied to the steps it sent, and Wolverine's own events for
        // them are appended
        if (tracksUndoSteps) body.Add(SagaUndoFrame.AfterEventSourced(stream));

        // GH-5674: a SagaTimeoutScheduled event for each replacing timeout the handler scheduled
        if (usesReplacingTimeouts) body.Add(new RecordSagaTimeoutsFrame(stream, true));

        // GH-6731
        body.AddRange(eventSourcedLinkFramesBeforeCompletion(stream, saga, sagaId, false));

        body.Add(new AfterEventSourcedSagaHandlingFrame(stream, saga, archiveWhenCompleted));

        // GH-6731: after Wolverine's own SagaCompleted, which the child's report carries
        body.AddRange(eventSourcedLinkFramesAfterCompletion(stream, saga, sagaId));

        // GH-6258: the actor's reminder changes are written with its events
        if (IsActor) body.Add(actorsFeature.FlushEventSourcedRemindersFrame(SagaType, stream, saga, sagaId, false));

        // GH-6898
        body.AddRange(wrapCommit(frameProvider.CommitUnitOfWorkFrame(saga, container)));

        // GH-6731: a parent hears from each child once, and records it in its stream
        if (IsChildReportChain)
        {
            body = [new Children.ChildReportGuardFrame(saga, MessageType, body.ToArray(), stream)];
        }

        // GH-5674: a timeout a later one replaced is discarded before the saga's methods run
        if (SagaTimeouts.Replaces(MessageType))
        {
            yield return new SupersededTimeoutGuardFrame(saga, body.ToArray());
        }
        else
        {
            foreach (var frame in body) yield return frame;
        }

        if (usesReplacingTimeouts) yield return new CancelSupersededTimeoutsFrame();
    }
}
