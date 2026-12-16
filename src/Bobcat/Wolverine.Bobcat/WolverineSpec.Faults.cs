using Bobcat;
using Microsoft.Extensions.Hosting;

namespace Wolverine.Bobcat;

// GH-5553 / GH-5554 / GH-5556: the vocabulary of WolverineScenario.Faults.cs and WolverineScenario.Sagas.cs, as members of
// the spec base class.
public abstract partial class WolverineSpec
{
    // GH-6720: an awaitable step with no Event Model role of its own carries [EventModelRole(SliceRole.Document, ...)].
    // A Document role reaches only the specification's resolved types (no slot on a slice, nothing on its body), and
    // it is what makes BOBCAT043 report a forgotten await on Bobcat 1.5.0, which does not read [StepText] as a step
    // yet (bobcat#973). The run-time rendering is [StepText]'s and is unchanged; a [Then] would record every call twice.

    // ---- several services -------------------------------------------------------------------------

    /// <inheritdoc cref="WolverineScenario.AlsoTrack" />
    public void AlsoTrack(IHost service) => Scenario.AlsoTrack(service);

    /// <inheritdoc cref="WolverineScenario.DeadLettersFailTheAct" />
    public bool DeadLettersFailTheAct
    {
        get => Scenario.DeadLettersFailTheAct;
        set => Scenario.DeadLettersFailTheAct = value;
    }

    // ---- dead letters and handling by service -----------------------------------------------------

    /// <inheritdoc cref="WolverineScenario.ThenDeadLettered{T}(string?)" />
    [StepText("{T} is dead-lettered")]
    public void ThenDeadLettered<T>(string? by = null) => Scenario.ThenDeadLettered<T>(by);

    /// <inheritdoc cref="WolverineScenario.ThenDeadLettered{T}(string?, string)" />
    [EventModelRole(SliceRole.Document, nameof(T))]
    [StepText("{T} is dead-lettered by {by}, tagged \"{tagged}\"")]
    public Task ThenDeadLettered<T>(string? by, string tagged) => Scenario.ThenDeadLettered<T>(by, tagged);

    /// <inheritdoc cref="WolverineScenario.ThenNotDeadLettered{T}" />
    [StepText("no {T} is dead-lettered")]
    public void ThenNotDeadLettered<T>(string? by = null) => Scenario.ThenNotDeadLettered<T>(by);

    /// <inheritdoc cref="WolverineScenario.ThenHandled{T}(string)" />
    [StepText("{T} is handled by {by}")]
    public void ThenHandled<T>(string by) => Scenario.ThenHandled<T>(by);

    /// <inheritdoc cref="WolverineScenario.ThenNotHandled{T}(string)" />
    [StepText("no {T} is handled by {by}")]
    public void ThenNotHandled<T>(string by) => Scenario.ThenNotHandled<T>(by);

    /// <inheritdoc cref="WolverineScenario.ThenAttempted{T}" />
    [StepText("{T} is attempted {count} times")]
    public void ThenAttempted<T>(int count, string? by = null) => Scenario.ThenAttempted<T>(count, by);

    /// <inheritdoc cref="WolverineScenario.ThenGroupedBy{T}" />
    [StepText("{T} is grouped by {groupId}")]
    public void ThenGroupedBy<T>(object groupId) => Scenario.ThenGroupedBy<T>(groupId);

    // ---- sagas ------------------------------------------------------------------------------------

    /// <inheritdoc cref="WolverineScenario.ThenTheSagaHandled{TSaga, TMessage}" />
    [StepText("the {TSaga} saga {sagaId} handles {TMessage}")]
    public void ThenTheSagaHandled<TSaga, TMessage>(object sagaId) where TSaga : Saga
        => Scenario.ThenTheSagaHandled<TSaga, TMessage>(sagaId);

    /// <inheritdoc cref="WolverineScenario.GivenSaga{TSaga}(object)" />
    [EventModelRole(SliceRole.Document, nameof(TSaga))]
    [StepText("a {TSaga} saga with {saga}")]
    public Task GivenSaga<TSaga>(object saga) where TSaga : Saga => Scenario.GivenSaga<TSaga>(saga);

    /// <inheritdoc cref="WolverineScenario.ThenSaga{TSaga}(object, object)" />
    [EventModelRole(SliceRole.Document, nameof(TSaga))]
    [StepText("the {TSaga} saga {sagaId} matches")]
    public Task<TSaga> ThenSaga<TSaga>(object sagaId, object expected) where TSaga : Saga
        => Scenario.ThenSaga<TSaga>(sagaId, expected);

    /// <inheritdoc cref="WolverineScenario.ThenSaga{TSaga}(object)" />
    [EventModelRole(SliceRole.Document, nameof(TSaga))]
    [StepText("there is a {TSaga} saga {sagaId}")]
    public Task<TSaga> ThenSaga<TSaga>(object sagaId) where TSaga : Saga => Scenario.ThenSaga<TSaga>(sagaId);

    /// <inheritdoc cref="WolverineScenario.ThenNoSaga{TSaga}(object)" />
    [EventModelRole(SliceRole.Document, nameof(TSaga))]
    [StepText("there is no {TSaga} saga {sagaId}")]
    public Task ThenNoSaga<TSaga>(object sagaId) where TSaga : Saga => Scenario.ThenNoSaga<TSaga>(sagaId);

    // ---- seams in the dead-letter move and in compensation ---------------------------------------------------

    /// <inheritdoc cref="WolverineScenario.GivenTheServiceCrashesAfterItsNextDeadLetter" />
    [StepText("{service} crashes right after its next dead-letter move commits")]
    public void GivenTheServiceCrashesAfterItsNextDeadLetter(string service)
        => Scenario.GivenTheServiceCrashesAfterItsNextDeadLetter(service);

    /// <inheritdoc cref="WolverineScenario.WhenTheServiceRestarts" />
    [EventModelRole(SliceRole.Document, nameof(service))]
    [StepText("{service} restarts and recovers its outbox")]
    public Task WhenTheServiceRestarts(string service) => Scenario.WhenTheServiceRestarts(service);

    /// <inheritdoc cref="WolverineScenario.GivenTheNextDeadLetterMoveFails" />
    [StepText("the next dead-letter move in {service} fails and rolls back")]
    public void GivenTheNextDeadLetterMoveFails(string service) => Scenario.GivenTheNextDeadLetterMoveFails(service);

    /// <inheritdoc cref="WolverineScenario.WhileCompensatingTheSagaIsChanged{TSaga}" />
    [StepText("another message saves the {TSaga} saga {sagaId} while it is being compensated, once", Keyword = "Given")]
    public void WhileCompensatingTheSagaIsChanged<TSaga>(object sagaId, bool onEveryAttempt = false) where TSaga : Saga
        => Scenario.WhileCompensatingTheSagaIsChanged<TSaga>(sagaId, onEveryAttempt);

    /// <inheritdoc cref="WolverineScenario.WhileCompensatingTheSagaIsCompleted{TSaga}" />
    [StepText("while the {TSaga} saga {sagaId} is about to be compensated, another message completes it", Keyword = "Given")]
    public void WhileCompensatingTheSagaIsCompleted<TSaga>(object sagaId) where TSaga : Saga
        => Scenario.WhileCompensatingTheSagaIsCompleted<TSaga>(sagaId);

    // ---- the inbox and outbox, and compensation ----------------------------------------------------------------

    /// <inheritdoc cref="WolverineScenario.ThenWaitingInTheOutbox{T}" />
    [EventModelRole(SliceRole.Document, nameof(T))]
    [StepText("a {T} to {to} waits in {by}'s outbox")]
    public Task ThenWaitingInTheOutbox<T>(string by, string to) => Scenario.ThenWaitingInTheOutbox<T>(by, to);

    /// <inheritdoc cref="WolverineScenario.ThenNothingWaitingInTheOutbox{T}" />
    [EventModelRole(SliceRole.Document, nameof(T))]
    [StepText("no {T} waits in {by}'s outbox")]
    public Task ThenNothingWaitingInTheOutbox<T>(string by) => Scenario.ThenNothingWaitingInTheOutbox<T>(by);

    /// <inheritdoc cref="WolverineScenario.ThenStillInTheInbox{T}" />
    [EventModelRole(SliceRole.Document, nameof(T))]
    [StepText("{T} is still in {by}'s inbox")]
    public Task ThenStillInTheInbox<T>(string by) => Scenario.ThenStillInTheInbox<T>(by);

    /// <inheritdoc cref="WolverineScenario.ThenTheSagaStatusIs{TSaga}" />
    [EventModelRole(SliceRole.Document, nameof(TSaga))]
    [StepText("the {TSaga} saga {sagaId} has status {status}")]
    public Task ThenTheSagaStatusIs<TSaga>(object sagaId, SagaStatus status) where TSaga : CompensatingSaga
        => Scenario.ThenTheSagaStatusIs<TSaga>(sagaId, status);

    /// <inheritdoc cref="WolverineScenario.ThenTheSagaCompensated{TSaga, TMessage, TException}" />
    [EventModelRole(SliceRole.Document, nameof(TSaga))]
    [StepText("the {TSaga} saga {sagaId} compensates {TMessage} for {TException}")]
    public Task ThenTheSagaCompensated<TSaga, TMessage, TException>(object sagaId)
        where TSaga : CompensatingSaga where TException : Exception
        => Scenario.ThenTheSagaCompensated<TSaga, TMessage, TException>(sagaId);

    /// <inheritdoc cref="WolverineScenario.ThenTheSagaFailedToCompensate{TSaga, TMessage, TException}" />
    [EventModelRole(SliceRole.Document, nameof(TSaga))]
    [StepText("the {TSaga} saga {sagaId} fails to compensate {TMessage} for {TException}")]
    public Task ThenTheSagaFailedToCompensate<TSaga, TMessage, TException>(object sagaId)
        where TSaga : CompensatingSaga where TException : Exception
        => Scenario.ThenTheSagaFailedToCompensate<TSaga, TMessage, TException>(sagaId);
}
