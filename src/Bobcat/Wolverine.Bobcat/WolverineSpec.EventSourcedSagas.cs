using Bobcat;
using JasperFx.Events.Projections;

namespace Wolverine.Bobcat;

// GH-5415: the vocabulary of WolverineScenario.EventSourcedSagas.cs, as members of the spec base class.
public abstract partial class WolverineSpec
{
    // GH-6720: an awaitable step with no Event Model role of its own carries [EventModelRole(SliceRole.Document, ...)].
    // A Document role reaches only the specification's resolved types (no slot on a slice, nothing on its body), and
    // it is what makes BOBCAT043 report a forgotten await on Bobcat 1.5.0, which does not read [StepText] as a step
    // yet (bobcat#973). The run-time rendering is [StepText]'s and is unchanged; a [Then] would record every call twice.

    // ---- history ------------------------------------------------------------------------------------------------

    /// <inheritdoc cref="WolverineScenario.WhenTheSagaHistoryIsRead{TSaga}" />
    [EventModelRole(SliceRole.Document, nameof(TSaga))]
    [StepText("page {page} of the {TSaga} saga {sagaId}'s history is read, {pageSize} events to a page")]
    public Task WhenTheSagaHistoryIsRead<TSaga>(object sagaId, int page = 1, int pageSize = 50) where TSaga : Saga
        => Scenario.WhenTheSagaHistoryIsRead<TSaga>(sagaId, page, pageSize);

    /// <inheritdoc cref="WolverineScenario.WhenTheSagaIsReadAtVersion{TSaga}" />
    [EventModelRole(SliceRole.Document, nameof(TSaga))]
    [StepText("the {TSaga} saga {sagaId} is read as it was at version {version}")]
    public Task WhenTheSagaIsReadAtVersion<TSaga>(object sagaId, long version) where TSaga : Saga
        => Scenario.WhenTheSagaIsReadAtVersion<TSaga>(sagaId, version);

    /// <inheritdoc cref="WolverineScenario.WhenTheSagaIsReadAsOf{TSaga}" />
    [EventModelRole(SliceRole.Document, nameof(TSaga))]
    [StepText("the {TSaga} saga {sagaId} is read as it was {described}")]
    public Task WhenTheSagaIsReadAsOf<TSaga>(object sagaId, DateTimeOffset timestamp, string described) where TSaga : Saga
        => Scenario.WhenTheSagaIsReadAsOf<TSaga>(sagaId, timestamp, described);

    /// <inheritdoc cref="WolverineScenario.ThenTheSagaHistoryIs" />
    [StepText("the history page holds {eventTypes}")]
    public void ThenTheSagaHistoryIs(params Type[] eventTypes) => Scenario.ThenTheSagaHistoryIs(eventTypes);

    /// <inheritdoc cref="WolverineScenario.ThenTheSagaHistoryHasInAll" />
    [StepText("the whole history has {count} events")]
    public void ThenTheSagaHistoryHasInAll(long count) => Scenario.ThenTheSagaHistoryHasInAll(count);

    /// <inheritdoc cref="WolverineScenario.ThenTheSagaHistoryOutcomesAre" />
    [StepText("the history page's outcomes are {outcomes}")]
    public void ThenTheSagaHistoryOutcomesAre(params Wolverine.Persistence.Sagas.SagaHistoryOutcome[] outcomes)
        => Scenario.ThenTheSagaHistoryOutcomesAre(outcomes);

    /// <inheritdoc cref="WolverineScenario.ThenTheSagaWas" />
    [StepText("the saga was then {expected}")]
    public void ThenTheSagaWas(object expected) => Scenario.ThenTheSagaWas(expected);

    /// <inheritdoc cref="WolverineScenario.ThenTheSagaSupportsHistory{TSaga}" />
    [EventModelRole(SliceRole.Document, nameof(TSaga))]
    [StepText("the {TSaga} saga's history can be read")]
    public Task ThenTheSagaSupportsHistory<TSaga>() where TSaga : Saga => Scenario.ThenTheSagaSupportsHistory<TSaga>();

    // ---- completion, the snapshot and the saga explorer --------------------------------------------------------------

    /// <inheritdoc cref="WolverineScenario.ThenTheSagaIsCompleted{TSaga}" />
    [EventModelRole(SliceRole.Document, nameof(TSaga))]
    [StepText("the {TSaga} saga {sagaId} is completed")]
    public Task ThenTheSagaIsCompleted<TSaga>(object sagaId) where TSaga : Saga => Scenario.ThenTheSagaIsCompleted<TSaga>(sagaId);

    /// <inheritdoc cref="WolverineScenario.ThenTheSagaIsStillOpen{TSaga}" />
    [EventModelRole(SliceRole.Document, nameof(TSaga))]
    [StepText("the {TSaga} saga {sagaId} is still open")]
    public Task ThenTheSagaIsStillOpen<TSaga>(object sagaId) where TSaga : Saga => Scenario.ThenTheSagaIsStillOpen<TSaga>(sagaId);

    /// <inheritdoc cref="WolverineScenario.ThenTheSagaSnapshot{TSaga}" />
    [EventModelRole(SliceRole.Document, nameof(TSaga))]
    [StepText("the {TSaga} saga {sagaId}'s snapshot matches {expected}")]
    public Task ThenTheSagaSnapshot<TSaga>(object sagaId, object expected) where TSaga : Saga
        => Scenario.ThenTheSagaSnapshot<TSaga>(sagaId, expected);

    /// <inheritdoc cref="WolverineScenario.ThenTheSagaIsKeptAs{TSaga}" />
    [EventModelRole(SliceRole.Document, nameof(TSaga))]
    [StepText("the {TSaga} saga is kept as an {lifecycle} snapshot")]
    public Task ThenTheSagaIsKeptAs<TSaga>(ProjectionLifecycle lifecycle) where TSaga : Saga
        => Scenario.ThenTheSagaIsKeptAs<TSaga>(lifecycle);

    /// <inheritdoc cref="WolverineScenario.ThenTheSagaExplorerShows{TSaga}" />
    [EventModelRole(SliceRole.Document, nameof(TSaga))]
    [StepText("the saga explorer shows the {TSaga} saga {sagaId} with {expected}")]
    public Task ThenTheSagaExplorerShows<TSaga>(object sagaId, object expected) where TSaga : Saga
        => Scenario.ThenTheSagaExplorerShows<TSaga>(sagaId, expected);

    /// <inheritdoc cref="WolverineScenario.ThenTheSagaExplorerCanSearch{TSaga}" />
    [StepText("the saga explorer can search the {TSaga} sagas")]
    public void ThenTheSagaExplorerCanSearch<TSaga>(bool can = true) where TSaga : Saga
        => Scenario.ThenTheSagaExplorerCanSearch<TSaga>(can);

    // ---- retention ----------------------------------------------------------------------------------------------

    /// <inheritdoc cref="WolverineScenario.WhenCompletedSagasAreSwept{TSaga}" />
    [EventModelRole(SliceRole.Document, nameof(TSaga))]
    [StepText("the completed {TSaga} sagas are swept {later} later")]
    public Task WhenCompletedSagasAreSwept<TSaga>(TimeSpan later) where TSaga : Saga
        => Scenario.WhenCompletedSagasAreSwept<TSaga>(later);

    /// <inheritdoc cref="WolverineScenario.ThenTheSagaStreamIsArchived{TSaga}" />
    [EventModelRole(SliceRole.Document, nameof(TSaga))]
    [StepText("the {TSaga} saga {sagaId}'s stream is archived")]
    public Task ThenTheSagaStreamIsArchived<TSaga>(object sagaId) where TSaga : Saga
        => Scenario.ThenTheSagaStreamIsArchived<TSaga>(sagaId);

    /// <inheritdoc cref="WolverineScenario.ThenTheSagaStreamIsNotArchived{TSaga}" />
    [EventModelRole(SliceRole.Document, nameof(TSaga))]
    [StepText("the {TSaga} saga {sagaId}'s stream is not archived")]
    public Task ThenTheSagaStreamIsNotArchived<TSaga>(object sagaId) where TSaga : Saga
        => Scenario.ThenTheSagaStreamIsNotArchived<TSaga>(sagaId);

    // ---- a service that refuses to start ------------------------------------------------------------------------

    /// <inheritdoc cref="WolverineScenario.WhenAServiceStarts" />
    [EventModelRole(SliceRole.Document, nameof(description))]
    [StepText("a service starts {description}")]
    public Task WhenAServiceStarts(string description, Action<WolverineOptions> configure)
        => Scenario.WhenAServiceStarts(description, configure);

    /// <inheritdoc cref="WolverineScenario.ThenTheServiceStarted" />
    [StepText("the service starts")]
    public void ThenTheServiceStarted() => Scenario.ThenTheServiceStarted();

    /// <inheritdoc cref="WolverineScenario.ThenTheServiceRefusedToStart" />
    [StepText("the service refuses to start: {reason}")]
    public void ThenTheServiceRefusedToStart(string reason, params object[] mentioning)
        => Scenario.ThenTheServiceRefusedToStart(reason, mentioning);

    // ---- concurrency seams ---------------------------------------------------------------------------------------

    /// <inheritdoc cref="WolverineScenario.WhileActingOn{TAggregate}" />
    [global::Bobcat.EventModelRole(global::Bobcat.SliceRole.ArrangedEvent, nameof(concurrently))]
    [StepText("while the act runs, a concurrent writer appends {concurrently} to {TAggregate} {id}", Keyword = "Given")]
    public void WhileActingOn<TAggregate>(object id, params object[] concurrently) where TAggregate : class
        => Scenario.WhileActingOn<TAggregate>(id, concurrently);

    /// <inheritdoc cref="WolverineScenario.WhileCompensatingAnotherMessageAppends{TSaga}" />
    [StepText("another message appends {event} to the {TSaga} saga {sagaId}'s stream while it is being compensated, once", Keyword = "Given")]
    public void WhileCompensatingAnotherMessageAppends<TSaga>(object sagaId, object @event, bool onEveryAttempt = false)
        where TSaga : EventSourcedSaga
        => Scenario.WhileCompensatingAnotherMessageAppends<TSaga>(sagaId, @event, onEveryAttempt);

    // ---- dead letters -------------------------------------------------------------------------------------------

    /// <inheritdoc cref="WolverineScenario.ThenDeadLettered{T, TException}" />
    [StepText("{T} is dead-lettered for {TException}")]
    public void ThenDeadLettered<T, TException>(string? by = null) where TException : Exception
        => Scenario.ThenDeadLettered<T, TException>(by);
}
