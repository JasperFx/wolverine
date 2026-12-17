using System.Text.Json;
using JasperFx;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Attributes;
using Wolverine.ErrorHandling;
using Wolverine.Persistence.Sagas;
using Wolverine.Tracking;
using Xunit;

namespace Wolverine.ComplianceTests.Sagas;

// GH-6731: an event-sourced parent with event-sourced and document children, and a document parent with event-sourced
// children. Guid ids, the default stream identity of Marten, Polecat and Fisher

public record StartEsLinkedParent(Guid Id, Guid[] EsChildren, Guid[] DocChildren);

public record EsLinkedParentStarted(Guid Id);

public record EsLinkedParentHeard(string ChildId, string Label, bool Ok);

public record CancelEsLinkedParent(Guid Id);

public record AbandonEsLinkedParent(Guid Id);

public record EsLinkedParentFinished(Guid Id, string[] Done, string[] Failed);

[WolverineIgnore]
public class EsLinkedParentSaga : EventSourcedSaga
{
    public Guid Id { get; set; }
    public List<string> Done { get; set; } = [];
    public List<string> Failed { get; set; } = [];

    // A static Start: the children are started from an instance that is never saved, and the links are still recorded
    public static (EsLinkedParentStarted, OutgoingMessages) Start(StartEsLinkedParent command)
    {
        var parent = new EsLinkedParentSaga { Id = command.Id };
        var children = new OutgoingMessages();
        children.AddRange(command.EsChildren.Select(x =>
            parent.StartChild<EsLinkedChildSaga>(new StartEsLinkedChild(x, $"es-{x}"))));
        children.AddRange(command.DocChildren.Select(x =>
            parent.StartChild<DocChildOfEsParent>(new StartDocChildOfEsParent(x, $"doc-{x}"))));
        return (new EsLinkedParentStarted(command.Id), children);
    }

    public void Apply(EsLinkedParentStarted e) => Id = e.Id;

    public void Apply(EsLinkedParentHeard e)
    {
        if (e.Ok) Done.Add(e.Label);
        else Failed.Add(e.Label);
    }

    // The child's final state: its Result is set by the event its last message appended
    public (EsLinkedParentHeard, OutgoingMessages) Handle(ChildSagaCompleted<EsLinkedChildSaga> child)
        => heard(child.ChildId, $"{child.Child.Label}:{child.Child.Result}", true);

    public (EsLinkedParentHeard, OutgoingMessages) Handle(ChildSagaFailed<EsLinkedChildSaga> child)
        => heard(child.ChildId, $"{child.Child.Label}:{child.Child.Result}", false);

    public (EsLinkedParentHeard, OutgoingMessages) Handle(ChildSagaCompleted<DocChildOfEsParent> child)
        => heard(child.ChildId, child.Child.Label, true);

    public (EsLinkedParentHeard, OutgoingMessages) Handle(ChildSagaFailed<DocChildOfEsParent> child)
        => heard(child.ChildId, child.Child.Label, false);

    public OutgoingMessages Handle(CancelEsLinkedParent _)
    {
        MarkCompleted();
        return CancelChildren("cancelled");
    }

    // Completing with children still running cancels them too
    public void Handle(AbandonEsLinkedParent _) => MarkCompleted();

    private (EsLinkedParentHeard, OutgoingMessages) heard(string childId, string label, bool ok)
    {
        var messages = new OutgoingMessages();

        // The reporting child is no longer running: Wolverine removed it before this handler
        if (!HasRunningChildren())
        {
            MarkCompleted();
            messages.Add(new EsLinkedParentFinished(Id, ok ? [..Done, label] : [..Done],
                ok ? [..Failed] : [..Failed, label]));
        }

        return (new EsLinkedParentHeard(childId, label, ok), messages);
    }
}

public record StartEsLinkedChild(Guid Id, string Label);

public record EsLinkedChildStarted(string Label);

public record FinishEsLinkedChild(Guid Id, bool Ok, string Result);

public record EsLinkedChildWorked(string Result);

[WolverineIgnore]
public class EsLinkedChildSaga : EventSourcedSaga
{
    public Guid Id { get; set; }
    public string Label { get; set; } = string.Empty;
    public string? Result { get; set; }

    public static EsLinkedChildStarted Start(StartEsLinkedChild command) => new(command.Label);

    public void Apply(EsLinkedChildStarted e) => Label = e.Label;

    public void Apply(EsLinkedChildWorked e) => Result = e.Result;

    public EsLinkedChildWorked Handle(FinishEsLinkedChild command)
    {
        if (command.Ok) MarkCompleted();
        else MarkFailed("not ok");

        return new EsLinkedChildWorked(command.Result);
    }
}

public record StartDocChildOfEsParent(Guid Id, string Label);

public record FinishDocChildOfEsParent(Guid Id);

[WolverineIgnore]
public class DocChildOfEsParent : Saga
{
    public Guid Id { get; set; }
    public string Label { get; set; } = string.Empty;

    public static DocChildOfEsParent Start(StartDocChildOfEsParent command) => new() { Id = command.Id, Label = command.Label };

    public void Handle(FinishDocChildOfEsParent _) => MarkCompleted();
}

public record StartDocParentOfEsChildren(Guid Id, Guid[] Children);

public record DocParentOfEsChildrenFinished(Guid Id, string[] Results);

[WolverineIgnore]
public class DocParentOfEsChildren : Saga
{
    public Guid Id { get; set; }
    public List<string> Results { get; set; } = [];

    public static (DocParentOfEsChildren, OutgoingMessages) Start(StartDocParentOfEsChildren command)
    {
        var parent = new DocParentOfEsChildren { Id = command.Id };
        var children = new OutgoingMessages();
        children.AddRange(command.Children.Select(x =>
            parent.StartChild<EsChildOfDocParent>(new StartEsChildOfDocParent(x))));
        return (parent, children);
    }

    public DocParentOfEsChildrenFinished? Handle(ChildSagaCompleted<EsChildOfDocParent> child)
    {
        Results.Add(child.Child.Result ?? "none");
        return finishWhenAllAreBack();
    }

    public DocParentOfEsChildrenFinished? Handle(ChildSagaFailed<EsChildOfDocParent> child)
    {
        Results.Add($"failed: {child.Reason}");
        return finishWhenAllAreBack();
    }

    private DocParentOfEsChildrenFinished? finishWhenAllAreBack()
    {
        if (HasRunningChildren()) return null;

        MarkCompleted();
        return new DocParentOfEsChildrenFinished(Id, [..Results]);
    }
}

public record StartEsChildOfDocParent(Guid Id);

public record EsChildOfDocParentStarted(Guid Id);

public record FinishEsChildOfDocParent(Guid Id, string Result);

public record EsChildOfDocParentFinished(string Result);

[WolverineIgnore]
public class EsChildOfDocParent : EventSourcedSaga
{
    public Guid Id { get; set; }
    public string? Result { get; set; }

    public static EsChildOfDocParentStarted Start(StartEsChildOfDocParent command) => new(command.Id);

    public void Apply(EsChildOfDocParentStarted e) => Id = e.Id;

    public void Apply(EsChildOfDocParentFinished e) => Result = e.Result;

    // Completed with an event instead of MarkCompleted()
    public (EsChildOfDocParentFinished, SagaCompleted) Handle(FinishEsChildOfDocParent command)
        => (new EsChildOfDocParentFinished(command.Result), new SagaCompleted());
}

[WolverineIgnore]
public static class EsLinkedSagaResultsHandler
{
    public static void Handle(EsLinkedParentFinished finished)
    {
    }

    public static void Handle(DocParentOfEsChildrenFinished finished)
    {
    }
}

/// <summary>
/// GH-6731. What every event store must do for event-sourced parent and child sagas: keep the links as Wolverine's own
/// events in each saga's stream (<c>wolverine_saga_child_started</c>, <c>wolverine_saga_child_finished</c>,
/// <c>wolverine_saga_parent_linked</c>), applied to <see cref="Saga.SagaLinks" /> so a point-in-time read shows them as
/// they were, report each child's final state to its parent, and work with document sagas on either side
/// </summary>
public abstract class EventSourcedSagaChildrenCompliance : IAsyncLifetime
{
    private const string ChildStarted = "wolverine_saga_child_started";
    private const string ChildFinished = "wolverine_saga_child_finished";
    private const string ParentLinked = "wolverine_saga_parent_linked";

    protected IHost Host { get; private set; } = null!;

    /// <summary>
    /// Configure the event store under test. Handler discovery is already restricted to the linked sagas, and the host
    /// runs in Solo mode.
    /// </summary>
    protected abstract void ConfigureStorage(WolverineOptions opts);

    public async ValueTask InitializeAsync()
    {
        Host = await Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType<EsLinkedParentSaga>()
                    .IncludeType<EsLinkedChildSaga>()
                    .IncludeType<DocChildOfEsParent>()
                    .IncludeType<DocParentOfEsChildren>()
                    .IncludeType<EsChildOfDocParent>()
                    .IncludeType(typeof(EsLinkedSagaResultsHandler));
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.OnException<ConcurrencyException>()
                    .RetryWithCooldown(50.Milliseconds(), 100.Milliseconds(), 250.Milliseconds());
                ConfigureStorage(opts);
            }).StartAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await Host.StopAsync();
        Host.Dispose();
        await CleanUpAsync();
    }

    /// <summary>Release anything <see cref="ConfigureStorage" /> created, such as a database file.</summary>
    protected virtual ValueTask CleanUpAsync() => ValueTask.CompletedTask;

    private Task<ITrackedSession> invokeAsync(object message) => Host.TrackActivity().Timeout(30.Seconds())
        .DoNotAssertOnExceptionsDetected().InvokeMessageAndWaitAsync(message);

    private ISagaHistoryDiagnostics history => (ISagaHistoryDiagnostics)Host.GetRuntime().SagaStorage;

    private async Task<SagaHistoryEvent[]> streamOfAsync<TSaga>(Guid id) where TSaga : Saga
    {
        var page = await history.ReadSagaHistoryAsync(typeof(TSaga).FullName!, id,
            new SagaHistoryPageRequest(1, SagaHistoryPageRequest.MaxPageSize), TestContext.Current.CancellationToken);
        return page.Events.ToArray();
    }

    private async Task<JsonElement> stateOfAsync<TSaga>(Guid id) where TSaga : Saga
    {
        var state = await Host.GetRuntime().SagaStorage.ReadSagaAsync(typeof(TSaga).FullName!, id,
            TestContext.Current.CancellationToken);
        return state.ShouldNotBeNull().State;
    }

    private async Task<JsonElement> stateAtAsync<TSaga>(Guid id, long version) where TSaga : Saga
    {
        var state = await history.ReadSagaAtAsync(typeof(TSaga).FullName!, id, version,
            TestContext.Current.CancellationToken);
        return state.ShouldNotBeNull().State;
    }

    private static JsonElement member(JsonElement element, string name)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return property.Value;
        }

        throw new ShouldAssertException($"No {name} in {element}");
    }

    private static string[] childIdsIn(JsonElement state)
    {
        var links = member(state, nameof(Saga.SagaLinks));
        return links.ValueKind == JsonValueKind.Null
            ? []
            : member(links, nameof(SagaLinks.Children)).EnumerateArray()
                .Select(x => member(x, nameof(ChildSagaLink.Id)).GetString()!).ToArray();
    }

    private static string parentIdIn(JsonElement state)
        => member(member(member(state, nameof(Saga.SagaLinks)), nameof(SagaLinks.Parent)), nameof(SagaParentLink.Id))
            .GetString()!;

    private static string[] typesOf(IEnumerable<SagaHistoryEvent> events) => events.Select(x => x.EventTypeName).ToArray();

    private static string dataOf(SagaHistoryEvent e, string name) => member(e.Data, name).ToString();

    private static Guid[] newIds(int count) => Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray();

    [Fact]
    public async Task the_links_are_wolverine_events_in_each_sagas_stream()
    {
        var parentId = Guid.NewGuid();
        var esChildren = newIds(2);
        var docChildren = newIds(1);

        await invokeAsync(new StartEsLinkedParent(parentId, esChildren, docChildren));

        var parentStream = await streamOfAsync<EsLinkedParentSaga>(parentId);
        parentStream.Where(x => x.EventTypeName == ChildStarted).Select(x => dataOf(x, nameof(SagaChildStarted.ChildId)))
            .Order().ShouldBe(esChildren.Concat(docChildren).Select(x => x.ToString()).Order());
        parentStream.Single(x => x.EventTypeName == ChildStarted && dataOf(x, nameof(SagaChildStarted.ChildId)) == docChildren[0].ToString())
            .Data.GetProperty(nameof(SagaChildStarted.SagaType)).GetString().ShouldBe(typeof(DocChildOfEsParent).FullName);

        // The snapshot holds the links the events built
        childIdsIn(await stateOfAsync<EsLinkedParentSaga>(parentId)).Order()
            .ShouldBe(esChildren.Concat(docChildren).Select(x => x.ToString()).Order());

        foreach (var childId in esChildren)
        {
            var childStream = await streamOfAsync<EsLinkedChildSaga>(childId);
            var linked = childStream.Single(x => x.EventTypeName == ParentLinked);
            dataOf(linked, nameof(SagaParentLinked.ParentId)).ShouldBe(parentId.ToString());
            dataOf(linked, nameof(SagaParentLinked.SagaType)).ShouldBe(typeof(EsLinkedParentSaga).FullName);

            parentIdIn(await stateOfAsync<EsLinkedChildSaga>(childId)).ShouldBe(parentId.ToString());
        }

        // A document child of an event-sourced parent keeps its link in its document
        parentIdIn(await stateOfAsync<DocChildOfEsParent>(docChildren[0])).ShouldBe(parentId.ToString());
    }

    [Fact]
    public async Task the_parent_hears_back_with_each_childs_final_state()
    {
        var parentId = Guid.NewGuid();
        var esChildren = newIds(2);
        var docChildren = newIds(1);

        await invokeAsync(new StartEsLinkedParent(parentId, esChildren, docChildren));

        var first = await invokeAsync(new FinishEsLinkedChild(esChildren[0], true, "shipped"));
        var completed = first.Executed.SingleMessage<ChildSagaCompleted<EsLinkedChildSaga>>();
        completed.ChildId.ShouldBe(esChildren[0].ToString());
        completed.Child.Label.ShouldBe($"es-{esChildren[0]}");

        // Set by the event the child's last message appended, which is not saved when the report is sent
        completed.Child.Result.ShouldBe("shipped");
        completed.Child.IsCompleted().ShouldBeTrue();

        var second = await invokeAsync(new FinishEsLinkedChild(esChildren[1], false, "lost"));
        var failed = second.Executed.SingleMessage<ChildSagaFailed<EsLinkedChildSaga>>();
        failed.Reason.ShouldBe("not ok");
        failed.Child.Result.ShouldBe("lost");

        childIdsIn(await stateOfAsync<EsLinkedParentSaga>(parentId)).ShouldBe([docChildren[0].ToString()]);

        var last = await invokeAsync(new FinishDocChildOfEsParent(docChildren[0]));
        var finished = last.Executed.SingleMessage<EsLinkedParentFinished>();
        finished.Done.Order().ShouldBe(new[] { $"es-{esChildren[0]}:shipped", $"doc-{docChildren[0]}" }.Order());
        finished.Failed.ShouldBe([$"es-{esChildren[1]}:lost"]);

        // Each report is recorded in the parent's stream ahead of the parent's own event about it
        var parentStream = await streamOfAsync<EsLinkedParentSaga>(parentId);
        var reports = parentStream.Where(x => x.EventTypeName == ChildFinished).ToArray();
        reports.Select(x => dataOf(x, nameof(SagaChildFinished.ChildId)))
            .ShouldBe([esChildren[0].ToString(), esChildren[1].ToString(), docChildren[0].ToString()]);
        dataOf(reports[1], nameof(SagaChildFinished.Reason)).ShouldBe("not ok");
        typesOf(parentStream).Last().ShouldBe("wolverine_saga_completed");

        // A point-in-time read shows the links as they were
        var beforeFirstReport = reports[0].Version - 1;
        childIdsIn(await stateAtAsync<EsLinkedParentSaga>(parentId, beforeFirstReport)).Length.ShouldBe(3);
        childIdsIn(await stateAtAsync<EsLinkedParentSaga>(parentId, reports[0].Version)).Order()
            .ShouldBe(new[] { esChildren[1].ToString(), docChildren[0].ToString() }.Order());
        childIdsIn(await stateAtAsync<EsLinkedParentSaga>(parentId, reports[2].Version)).ShouldBeEmpty();

        // The child's stream: its own events, the link to its parent and its completion
        var childStream = await streamOfAsync<EsLinkedChildSaga>(esChildren[0]);
        typesOf(childStream).ShouldContain(ParentLinked);
        typesOf(childStream).Last().ShouldBe("wolverine_saga_completed");
    }

    [Fact]
    public async Task cancelling_the_parent_cancels_its_running_children()
    {
        var parentId = Guid.NewGuid();
        var esChildren = newIds(2);
        var docChildren = newIds(1);

        await invokeAsync(new StartEsLinkedParent(parentId, esChildren, docChildren));
        await invokeAsync(new FinishEsLinkedChild(esChildren[0], true, "shipped"));

        var cancelled = await invokeAsync(new CancelEsLinkedParent(parentId));

        cancelled.Executed.MessagesOf<CancelChildSaga<EsLinkedChildSaga>>().Count().ShouldBe(1);
        cancelled.Executed.MessagesOf<CancelChildSaga<DocChildOfEsParent>>().Count().ShouldBe(1);
        cancelled.Executed.MessagesOf<ChildSagaReport>().ShouldBeEmpty();

        var parentStream = await streamOfAsync<EsLinkedParentSaga>(parentId);
        var cancellations = parentStream.Where(x => x.EventTypeName == ChildFinished).Skip(1).ToArray();
        cancellations.Select(x => dataOf(x, nameof(SagaChildFinished.ChildId))).Order()
            .ShouldBe(new[] { esChildren[1].ToString(), docChildren[0].ToString() }.Order());
        cancellations.ShouldAllBe(x => dataOf(x, nameof(SagaChildFinished.Reason)) == "cancelled");

        // The cancelled event-sourced child completed without reporting back
        typesOf(await streamOfAsync<EsLinkedChildSaga>(esChildren[1])).Last().ShouldBe("wolverine_saga_completed");
    }

    [Fact]
    public async Task a_parent_that_completes_cancels_the_children_it_still_has()
    {
        var parentId = Guid.NewGuid();
        var esChildren = newIds(2);

        await invokeAsync(new StartEsLinkedParent(parentId, esChildren, []));

        var abandoned = await invokeAsync(new AbandonEsLinkedParent(parentId));
        abandoned.Executed.MessagesOf<CancelChildSaga<EsLinkedChildSaga>>().Count().ShouldBe(2);

        var parentStream = await streamOfAsync<EsLinkedParentSaga>(parentId);
        parentStream.Count(x => x.EventTypeName == ChildFinished).ShouldBe(2);

        // The cancellations are recorded before the parent's completion
        typesOf(parentStream).TakeLast(3).ShouldBe([ChildFinished, ChildFinished, "wolverine_saga_completed"]);
        childIdsIn(await stateOfAsync<EsLinkedParentSaga>(parentId)).ShouldBeEmpty();
    }

    [Fact]
    public async Task a_document_parent_hears_back_from_event_sourced_children()
    {
        var parentId = Guid.NewGuid();
        var children = newIds(2);

        await invokeAsync(new StartDocParentOfEsChildren(parentId, children));

        foreach (var childId in children)
        {
            parentIdIn(await stateOfAsync<EsChildOfDocParent>(childId)).ShouldBe(parentId.ToString());
        }

        await invokeAsync(new FinishEsChildOfDocParent(children[0], "one"));
        var last = await invokeAsync(new FinishEsChildOfDocParent(children[1], "two"));

        // The children completed with a SagaCompleted event of their own, and reported their final state
        last.Executed.SingleMessage<DocParentOfEsChildrenFinished>().Results.Order().ShouldBe(["one", "two"]);
    }
}
