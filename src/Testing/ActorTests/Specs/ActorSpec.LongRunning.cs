using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Bobcat;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.Actors;

namespace ActorTests.Specs;

/// <summary>
///     The application of the long-running step specifications. Its execution timeout and its drain timeout are one
///     second each, so a step that outlives either does so quickly, and it registers two progress observers, one of which a
///     specification can hold up
/// </summary>
public class LongRunningSpecHost : ActorSpecHost
{
    protected override string Schema => "actor_specs_longrunning";

    protected override void Configure(WolverineOptions opts)
    {
        opts.DefaultExecutionTimeout = 1.Seconds();
        opts.Durability.DrainTimeout = 1.Seconds();

        // GH-7094. The slow one first, so it would hold up the other one if anything did
        opts.Services.AddSingleton<IActorProgressObserver>(new SlowStepReports());
        opts.Services.AddSingleton<IActorProgressObserver>(new StepReports());
    }
}

// The steps about long-running work (stepped work and a long-running step) and about a slot changing owner
public abstract partial class ActorSpec
{
    private static readonly TimeSpan LongRunningSettles = 30.Seconds();

    private static readonly JsonSerializerOptions StoredActorStateJson = new() { PropertyNameCaseInsensitive = true };

    private readonly List<Func<Task>> _longRunningCleanUp = [];
    private ActorControlResult? _stepCancellation;

    /// <summary>
    ///     Lets go of everything a specification held open: work held in the middle, and a slot left without an owner.
    ///     Called when a specification class is disposed
    /// </summary>
    public async ValueTask CleanUpLongRunningWorkAsync()
    {
        foreach (var cleanUp in _longRunningCleanUp.AsEnumerable().Reverse())
        {
            await cleanUp();
        }

        _longRunningCleanUp.Clear();
    }

    private ActorSlot slotHolding(Type actorType, Guid id)
    {
        var identity = UriOf(actorType, id).ToString();
        var actors = theRuntime.ActorRuntime()!;
        if (!actors.TryResolve(identity, out var type, out _, out var tenant))
        {
            throw new InvalidOperationException($"{identity} is not an actor of this application");
        }

        return actors.SlotFor(type, identity, tenant);
    }

    private int mailboxDepthOf(Type actorType, Guid id)
    {
        var identity = UriOf(actorType, id).ToString();
        return slotHolding(actorType, id).TryFind(identity, out var activation) ? activation.QueueCount : 0;
    }

    // The actor's state as it is stored, or null when there is none
    protected async Task<T?> storedActorStateAsync<T>(Guid id) where T : Actor =>
        (T?)await storedActorStateAsync(typeof(T), id);

    private async Task<object?> storedActorStateAsync(Type actorType, Guid id)
    {
        var state = await theRuntime.SagaStorage.ReadSagaAsync(actorType.FullNameInCode(), id, CancellationToken.None);
        return state?.State.Deserialize(actorType, StoredActorStateJson);
    }

    private void holdWorkUntilCleanUp(Guid id, int at)
    {
        HeldWork.HoldAt(id, at);
        _longRunningCleanUp.Add(() =>
        {
            HeldWork.Release(id);
            return Task.CompletedTask;
        });
    }

    // ---- stepped work ------------------------------------------------------------------------

    [Given("an import {id} of {chunks} chunks is in the middle of chunk {chunk}")]
    public Task GivenImportInTheMiddleOfAChunk(Guid id, int chunks, int chunk) =>
        startImportUpToAsync(id, chunks, chunk);

    [When("an import {id} of {chunks} chunks is started, and gets to the middle of chunk {chunk}")]
    public Task WhenImportGetsToTheMiddleOfAChunk(Guid id, int chunks, int chunk) =>
        startImportUpToAsync(id, chunks, chunk);

    private async Task startImportUpToAsync(Guid id, int chunks, int chunk)
    {
        holdWorkUntilCleanUp(id, chunk);
        await App.Host.MessageBus().SendAsync(new StartFileImport(id, chunks));
        await SpecAssert.EventuallyAsync("in the middle of the chunk", () => HeldWork.IsReached(id), true, LongRunningSettles);
    }

    [Given("{message} was sent to the import {id} in the middle of that chunk, and the chunk then finished")]
    public Task GivenSentInTheMiddleOfTheChunk(object message, Guid id) => sendInTheMiddleOfTheChunkAsync(message, id);

    [When("{message} is sent to the import {id} in the middle of that chunk, and the chunk then finishes")]
    public Task WhenSentInTheMiddleOfTheChunk(object message, Guid id) => sendInTheMiddleOfTheChunkAsync(message, id);

    private async Task sendInTheMiddleOfTheChunkAsync(object message, Guid id)
    {
        await App.Host.MessageBus().SendAsync(message);

        // It waits in the import's mailbox, behind the chunk that is running
        await SpecAssert.EventuallyAsync("messages waiting in the import's mailbox",
            () => mailboxDepthOf(typeof(FileImport), id), 1, LongRunningSettles);

        HeldWork.Release(id);

        // The step the chunk sent comes after it, and the import is settled once that step is handled too
        await SpecAssert.EventuallyAsync("the import's mailbox is empty again", async () =>
        {
            var import = await storedActorStateAsync<FileImport>(id);
            return import is { Paused: true, HasParkedStep: true } && mailboxDepthOf(typeof(FileImport), id) == 0;
        }, true, LongRunningSettles);
    }

    [Then("the import {id} has saved its cursor at chunk {cursor}, having imported chunks {chunks}")]
    public async Task ThenImportCursor(Guid id, int cursor, string chunks)
    {
        await SpecAssert.EventuallyAsync("cursor", async () => (await storedActorStateAsync<FileImport>(id))?.Cursor ?? -1,
            cursor, LongRunningSettles);

        var import = await storedActorStateAsync<FileImport>(id);
        SpecAssert.Check("imported chunks", string.Join(", ", import?.Imported ?? []), chunks);
    }

    [Then("the import {id} is paused, and the step it sent itself waits for the resume")]
    public async Task ThenImportPausedWithAParkedStep(Guid id)
    {
        var import = await storedActorStateAsync<FileImport>(id);
        SpecAssert.Check("paused", import?.Paused, true);
        SpecAssert.Check("has a parked step", import?.HasParkedStep, true);
    }

    [Then("the {actorType} {id} has completed: its state is deleted and it is no longer in the registry")]
    public async Task ThenCompletedAndGone(Type actorType, Guid id)
    {
        await SpecAssert.EventuallyAsync("stored state",
            async () => await storedActorStateAsync(actorType, id) == null ? "none" : "still stored", "none", LongRunningSettles);

        await SpecAssert.EventuallyAsync("registry row",
            async () => await theRegistry.FindAsync(UriOf(actorType, id)) == null ? "none" : "still registered", "none",
            LongRunningSettles);
    }

    // ---- a long-running step -----------------------------------------------------------------

    [Given("the reindex {id} is running a step over {pages} pages, and has reported page {page}")]
    public Task GivenStepRunning(Guid id, int pages, int page) => runStepUpToAsync(new RunReindex(id, pages), id, page);

    [When("the reindex {id} runs a step over {pages} pages, and has reported page {page}")]
    public Task WhenStepRuns(Guid id, int pages, int page) => runStepUpToAsync(new RunReindex(id, pages), id, page);

    [When("the reindex {id} runs a step over {pages} pages where page {emptyPage} is empty and page {brokenPage} is broken, and has reported page {page}")]
    public Task WhenStepRunsOverBadPages(Guid id, int pages, int emptyPage, int brokenPage, int page) =>
        runStepUpToAsync(new RunReindex(id, pages, emptyPage, brokenPage), id, page);

    [When("the reindex {id} runs a step whose handler has a [MessageTimeout] of 1 second, and the step is still on page {page} of {pages} when that second is over")]
    public Task WhenStepRunsPastItsMessageTimeout(Guid id, int page, int pages) =>
        runStepUpToAsync(new RunReindexWithinOneSecond(id, pages), id, page);

    private async Task runStepUpToAsync(object message, Guid id, int page)
    {
        holdWorkUntilCleanUp(id, page);
        await App.Host.MessageBus().SendAsync(message);
        await SpecAssert.EventuallyAsync("pages reported",
            () => theRegistry.ProgressOf(UriOf(typeof(Reindex), id))?.Processed ?? 0, (long)page, LongRunningSettles);
        await SpecAssert.EventuallyAsync("held after that page", () => HeldWork.IsReached(id), true, LongRunningSettles);
    }

    [Given("the step has been running for longer than the application's execution timeout of {executionTimeout}")]
    public async Task GivenStepOutlivedTheExecutionTimeout(string executionTimeout)
    {
        var timeout = Elapsed.Parse(executionTimeout);
        SpecAssert.Check("DefaultExecutionTimeout", theRuntime.Options.DefaultExecutionTimeout, timeout);

        // The step was already running when this began
        var started = Stopwatch.GetTimestamp();
        await SpecAssert.EventuallyAsync("ran past the execution timeout",
            () => Stopwatch.GetElapsedTime(started) > timeout + 500.Milliseconds(), true, timeout + LongRunningSettles);
    }

    [When("the step of the reindex {id} is let run to its end")]
    public void WhenStepRunsToItsEnd(Guid id) => HeldWork.Release(id);

    [When("an operator cancels the running step of the {actorType} {id}")]
    public async Task WhenStepCancelled(Type actorType, Guid id)
    {
        _stepCancellation = await theRegistry.CancelStepAsync(UriOf(actorType, id));
    }

    [Then("the cancellation is {outcome}")]
    public void ThenCancellationIs(ActorControlOutcome outcome)
    {
        SpecAssert.Fact(_stepCancellation != null, "a step was asked to cancel");
        if (_stepCancellation != null) SpecAssert.Check("outcome", _stepCancellation.Outcome, outcome);
    }

    [Given("an operator has asked to stop the {actorType} {id}, and the request waits in its mailbox")]
    public Task GivenAskedToStop(Type actorType, Guid id) => askBehindTheStepAsync(actorType, id, x => x.StopAsync(UriOf(actorType, id)));

    [When("an operator asks to stop the {actorType} {id}")]
    public Task WhenAskedToStop(Type actorType, Guid id) => askBehindTheStepAsync(actorType, id, x => x.StopAsync(UriOf(actorType, id)));

    [Given("an operator has asked to drop the {actorType} {id} from memory, and the request waits in its mailbox")]
    public Task GivenAskedToPassivate(Type actorType, Guid id) =>
        askBehindTheStepAsync(actorType, id, x => x.PassivateAsync(UriOf(actorType, id)));

    [When("an operator asks to drop the {actorType} {id} from memory")]
    public Task WhenAskedToPassivate(Type actorType, Guid id) =>
        askBehindTheStepAsync(actorType, id, x => x.PassivateAsync(UriOf(actorType, id)));

    private async Task askBehindTheStepAsync(Type actorType, Guid id, Func<IActorRegistry, Task<ActorControlResult>> ask)
    {
        var result = await ask(theRegistry);
        SpecAssert.Check("outcome", result.Outcome, ActorControlOutcome.Accepted);
        await SpecAssert.EventuallyAsync("requests waiting in the actor's mailbox",
            () => mailboxDepthOf(actorType, id), 1, LongRunningSettles);
    }

    [Then("the progress of the {actorType} {id} is {processed} of {total}, at {step}")]
    public async Task ThenProgressIs(Type actorType, Guid id, long processed, long total, string step)
    {
        var actor = UriOf(actorType, id);

        // ProgressOf() answers on the node that owns the actor's slot, ProgressAsync() from any node
        var progress = await theRegistry.ProgressAsync(actor);
        SpecAssert.Fact(progress != null, "the step has progress");
        if (progress == null) return;

        SpecAssert.Check("processed", progress.Processed, processed);
        SpecAssert.Check("total", progress.Total, total);
        SpecAssert.Check("step", progress.Step, step);
        SpecAssert.Check("processed, read with ProgressOf()", theRegistry.ProgressOf(actor)?.Processed, processed);
    }

    [Then("the progress of the {actorType} {id} counts {skipped} skipped and {failed} failed")]
    public void ThenProgressCountsSkippedAndFailed(Type actorType, Guid id, long skipped, long failed)
    {
        var progress = theRegistry.ProgressOf(UriOf(actorType, id));
        SpecAssert.Check("skipped", progress?.Skipped, skipped);
        SpecAssert.Check("failed", progress?.Failed, failed);
    }

    [Then("the progress of the {actorType} {id} counts {count} under the name {counter}")]
    public void ThenProgressCounts(Type actorType, Guid id, long count, string counter)
    {
        var counters = theRegistry.ProgressOf(UriOf(actorType, id))?.Counters;
        SpecAssert.Check(counter, counters != null && counters.TryGetValue(counter, out var value) ? value : 0, count);
    }

    [Then("the progress of the {actorType} {id} says to expect more progress within {within}")]
    public void ThenProgressExpectedWithin(Type actorType, Guid id, string within)
    {
        var window = Elapsed.Parse(within);
        SpecAssert.Check("ExpectedProgressWithin", theRegistry.ProgressOf(UriOf(actorType, id))?.ExpectedProgressWithin,
            window);
    }

    [Then("the step of the {actorType} {id} is still running")]
    public void ThenStepStillRunning(Type actorType, Guid id)
    {
        SpecAssert.Check("transition", theRegistry.ProgressOf(UriOf(actorType, id))?.Transition,
            ActorProgressTransition.Progressed);
    }

    [Then("the application's progress observer is told the step of the {actorType} {id} ended as {transition}")]
    public async Task ThenStepEndedAs(Type actorType, Guid id, ActorProgressTransition transition)
    {
        var actor = UriOf(actorType, id);
        await SpecAssert.EventuallyAsync("transition",
            () => StepReports.For(actor).LastOrDefault()?.Transition.ToString() ?? "nothing yet", transition.ToString(),
            LongRunningSettles);
    }

    [Then("the step of the {actorType} {id} failed with a {exceptionType}")]
    public void ThenStepFailedWith(Type actorType, Guid id, Type exceptionType)
    {
        var ended = StepReports.For(UriOf(actorType, id)).LastOrDefault();
        SpecAssert.Check("exception", ended?.ExceptionType, exceptionType.FullName);
    }

    [Then("the stored state of the reindex {id} has {pages} pages indexed, finished: {finished}")]
    public async Task ThenReindexStored(Guid id, int pages, bool finished)
    {
        await SpecAssert.EventuallyAsync("pages indexed",
            async () => (await storedActorStateAsync<Reindex>(id))?.PagesIndexed ?? -1, pages, LongRunningSettles);

        SpecAssert.Check("finished", (await storedActorStateAsync<Reindex>(id))?.Finished, finished);
    }

    [Then("the stored state of the reindex {id} was saved by {runs} of the runs of its step")]
    public async Task ThenReindexSavedBy(Guid id, int runs)
    {
        SpecAssert.Check("saved runs", (await storedActorStateAsync<Reindex>(id))?.SavedRuns, runs);
    }

    [Then("the step of the reindex {id} has run {runs} times, the last time from its own checkpoint at page {page}")]
    public async Task ThenStepRanAgainFromItsCheckpoint(Guid id, int runs, int page)
    {
        await SpecAssert.EventuallyAsync("runs", () => Reindex.Runs.Count(x => x.ReindexId == id), runs, 60.Seconds());
        SpecAssert.Check("from page", Reindex.Runs.LastOrDefault(x => x.ReindexId == id)?.FromPage, page);
    }

    [Then("every run of the step of the reindex {id} was attempt {attempt} of its message")]
    public void ThenEveryRunWasAttempt(Guid id, int attempt)
    {
        var attempts = Reindex.Runs.Where(x => x.ReindexId == id).Select(x => x.Attempt).Distinct().ToArray();
        SpecAssert.Check("attempts", string.Join(", ", attempts), attempt.ToString());
    }

    [Then("the {actorType} {id} is then dropped from memory, and registered as {status}")]
    public async Task ThenDroppedAndRegisteredAs(Type actorType, Guid id, ActorStatus status)
    {
        await SpecAssert.EventuallyAsync("held in memory", () => isInMemory(actorType, id), false, LongRunningSettles);
        await SpecAssert.EventuallyAsync("status",
            async () => (await theRegistry.FindAsync(UriOf(actorType, id)))?.Record.Status.ToString() ?? "not registered",
            status.ToString(), LongRunningSettles);
    }

    // ---- what a progress observer is told ----------------------------------------------------

    [Given("a slow progress observer is held up in the middle of the first report about the step of the {actorType} {id}")]
    public void GivenSlowObserverHeldUp(Type actorType, Guid id)
    {
        var actor = UriOf(actorType, id);
        SlowStepReports.HoldUp(actor);
        _longRunningCleanUp.Add(() =>
        {
            SlowStepReports.LetGo(actor);
            return Task.CompletedTask;
        });
    }

    [Given("the application's other progress observer has been told of {step} of the {actorType} {id}")]
    public Task GivenObserverTold(Type actorType, Guid id, string step) =>
        SpecAssert.EventuallyAsync("told of", () => StepReports.For(UriOf(actorType, id)).LastOrDefault()?.Step ?? "nothing yet",
            step, LongRunningSettles);

    [Given("the step of the reindex {id} has gone on to page {page}")]
    public void GivenStepWentOnTo(Guid id, int page) => HeldWork.GoOnTo(id, page);

    [Given("the step of the {actorType} {id} has run to its end")]
    public async Task GivenStepRanToItsEnd(Type actorType, Guid id)
    {
        HeldWork.Release(id);
        await SpecAssert.EventuallyAsync("transition",
            () => theRegistry.ProgressOf(UriOf(actorType, id))?.Transition, ActorProgressTransition.Completed, LongRunningSettles);
    }

    [When("the slow progress observer of the {actorType} {id} carries on")]
    public void WhenSlowObserverCarriesOn(Type actorType, Guid id) => SlowStepReports.LetGo(UriOf(actorType, id));

    [Then("the slow progress observer was told of the step of the {actorType} {id}, in this order: {reports}")]
    public Task ThenSlowObserverWasTold(Type actorType, Guid id, string reports) =>
        SpecAssert.EventuallyAsync("reports", () => string.Join(", ", SlowStepReports.For(UriOf(actorType, id))
                .Select(x => x.Transition == ActorProgressTransition.Progressed ? x.Step : x.Transition.ToString())),
            reports, LongRunningSettles);

    [Then("the slow progress observer of the {actorType} {id} is still held up in the middle of its first report")]
    public void ThenSlowObserverIsStillHeldUp(Type actorType, Guid id) =>
        SpecAssert.Check("reports it finished with", SlowStepReports.For(UriOf(actorType, id)).Length, 0);

    // ---- a slot changes owner ----------------------------------------------------------------

    [Given("this node has given up the slot of the {actorType} {id}")]
    public Task GivenSlotGivenUp(Type actorType, Guid id) => giveUpTheSlotAsync(actorType, id);

    [When("this node gives up the slot of the {actorType} {id}")]
    public Task WhenSlotGivenUp(Type actorType, Guid id) => giveUpTheSlotAsync(actorType, id);

    // What the slot's exclusive listener agent does when the slot moves to another node
    private async Task giveUpTheSlotAsync(Type actorType, Guid id)
    {
        var slot = slotHolding(actorType, id);
        await theRuntime.Endpoints.StopListenerAsync(slot.External, CancellationToken.None);
        SpecAssert.Check("this node owns the slot", slot.IsOwned, false);

        // No specification leaves a slot without an owner behind
        _longRunningCleanUp.Add(async () =>
        {
            if (!slot.IsOwned) await theRuntime.Endpoints.StartListenerAsync(slot.External, CancellationToken.None);
        });
    }

    [Given("the slot of the {actorType} {id} has its next owner")]
    public Task GivenSlotHasItsNextOwner(Type actorType, Guid id) => takeTheSlotAsync(actorType, id);

    [When("the slot of the {actorType} {id} gets its next owner")]
    public Task WhenSlotGetsItsNextOwner(Type actorType, Guid id) => takeTheSlotAsync(actorType, id);

    // ...and what it does on the node the slot moves to
    private async Task takeTheSlotAsync(Type actorType, Guid id)
    {
        var slot = slotHolding(actorType, id);
        await theRuntime.Endpoints.StartListenerAsync(slot.External, CancellationToken.None);
        SpecAssert.Check("the next owner owns the slot", slot.IsOwned, true);

        // The slot's registered actors are loaded in the background
        await slot.Loaded.WaitAsync(LongRunningSettles);
    }

    [Given("{message} was sent while the slot had no owner")]
    public async Task GivenSentWhileTheSlotHadNoOwner(object message) => await App.Host.MessageBus().SendAsync(message);

    [Then("the device {id} has stored the readings {readings}")]
    public async Task ThenDeviceReadings(Guid id, string readings)
    {
        await SpecAssert.EventuallyAsync("readings", async () =>
        {
            var device = await storedActorStateAsync<Device>(id);
            return string.Join(", ", (device?.Readings ?? []).Select(x => x.ToString("0.0##", CultureInfo.InvariantCulture)));
        }, readings, LongRunningSettles);
    }
}
