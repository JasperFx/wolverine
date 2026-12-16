using System.Text.Json;
using JasperFx;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Attributes;
using Wolverine.ErrorHandling;
using Wolverine.Tracking;
using Xunit;

namespace Wolverine.ComplianceTests.Sagas;

// String ids, because RavenDB only stores a saga with a string identity
public record StartLinkedParent(string Id, string[] Children);

public record CancelLinkedParent(string Id);

public record LinkedParentFinished(string Id, string[] Done, string[] Failed);

public record StartLinkedChild(string Id, string Label);

public record FinishLinkedChild(string Id, bool Ok);

// Kept out of conventional discovery: hosts include it explicitly
[WolverineIgnore]
public class LinkedParentSaga : Saga
{
    public string Id { get; set; } = string.Empty;
    public List<string> Done { get; set; } = [];
    public List<string> Failed { get; set; } = [];

    public static (LinkedParentSaga, OutgoingMessages) Start(StartLinkedParent command)
    {
        var parent = new LinkedParentSaga { Id = command.Id };
        var children = new OutgoingMessages();
        children.AddRange(command.Children.Select(x => parent.StartChild<LinkedChildSaga>(new StartLinkedChild(x, $"label-{x}"))));
        return (parent, children);
    }

    public LinkedParentFinished? Handle(ChildSagaCompleted<LinkedChildSaga> child)
    {
        Done.Add(child.Child.Label);
        return finishWhenAllAreBack();
    }

    public LinkedParentFinished? Handle(ChildSagaFailed<LinkedChildSaga> child)
    {
        Failed.Add(child.Child.Label);
        return finishWhenAllAreBack();
    }

    public OutgoingMessages Handle(CancelLinkedParent _)
    {
        MarkCompleted();
        return CancelChildren("cancelled");
    }

    private LinkedParentFinished? finishWhenAllAreBack()
    {
        if (HasRunningChildren()) return null;

        MarkCompleted();
        return new LinkedParentFinished(Id, [..Done], [..Failed]);
    }
}

[WolverineIgnore]
public class LinkedChildSaga : Saga
{
    public string Id { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;

    public static LinkedChildSaga Start(StartLinkedChild command) => new() { Id = command.Id, Label = command.Label };

    public void Handle(FinishLinkedChild command)
    {
        if (command.Ok) MarkCompleted();
        else MarkFailed("not ok");
    }
}

[WolverineIgnore]
public static class LinkedParentFinishedHandler
{
    public static void Handle(LinkedParentFinished finished)
    {
    }
}

/// <summary>
/// GH-5669. What every saga storage must do for parent and child sagas: keep <see cref="Saga.SagaLinks" /> with each
/// saga's state, so the parent knows which children it is waiting for and each child knows its parent, across a
/// restart of the application too
/// </summary>
public abstract class SagaChildrenCompliance : IAsyncLifetime
{
    private static readonly string ParentTypeName = typeof(LinkedParentSaga).FullName!;
    private static readonly string ChildTypeName = typeof(LinkedChildSaga).FullName!;

    protected IHost Host { get; private set; } = null!;

    /// <summary>
    /// Configure the saga storage under test. The handler discovery is already restricted to
    /// <see cref="LinkedParentSaga" /> and <see cref="LinkedChildSaga" />, and the host runs in Solo mode. Called again,
    /// on the same instance, for the host that restarts the application: it must reach the same storage
    /// </summary>
    protected abstract void ConfigureStorage(WolverineOptions opts);

    private async Task<IHost> buildHostAsync()
    {
        return await Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType<LinkedParentSaga>()
                    .IncludeType<LinkedChildSaga>()
                    .IncludeType(typeof(LinkedParentFinishedHandler));
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.OnException<ConcurrencyException>().RetryWithCooldown(50.Milliseconds(), 100.Milliseconds(), 250.Milliseconds());
                ConfigureStorage(opts);
            }).StartAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask InitializeAsync()
    {
        Host = await buildHostAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await Host.StopAsync();
        Host.Dispose();
        await CleanUpAsync();
    }

    /// <summary>Release anything <see cref="ConfigureStorage" /> created, such as a SQLite database file.</summary>
    protected virtual ValueTask CleanUpAsync() => ValueTask.CompletedTask;

    private Task<ITrackedSession> invokeAsync(object message) => Host.TrackActivity().Timeout(30.Seconds())
        .DoNotAssertOnExceptionsDetected().InvokeMessageAndWaitAsync(message);

    private async Task<JsonElement?> stateOfAsync(string typeName, string id)
    {
        var state = await Host.GetRuntime().SagaStorage.ReadSagaAsync(typeName, id, TestContext.Current.CancellationToken);
        return state?.State;
    }

    private static JsonElement member(JsonElement element, string name)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return property.Value;
        }

        throw new ShouldAssertException($"No {name} in {element}");
    }

    private static string[] childIdsIn(JsonElement parentState)
        => member(member(parentState, nameof(Saga.SagaLinks)), nameof(SagaLinks.Children)).EnumerateArray()
            .Select(x => member(x, nameof(ChildSagaLink.Id)).GetString()!)
            .ToArray();

    private static string[] newIds(int count) => Enumerable.Range(0, count).Select(_ => Guid.NewGuid().ToString()).ToArray();

    [Fact]
    public async Task the_links_are_kept_with_each_sagas_state()
    {
        var parentId = Guid.NewGuid().ToString();
        var children = newIds(2);

        await invokeAsync(new StartLinkedParent(parentId, children));

        var parent = (await stateOfAsync(ParentTypeName, parentId)).ShouldNotBeNull();
        childIdsIn(parent).Order().ShouldBe(children.Order());

        foreach (var childId in children)
        {
            var child = (await stateOfAsync(ChildTypeName, childId)).ShouldNotBeNull();
            var link = member(member(child, nameof(Saga.SagaLinks)), nameof(SagaLinks.Parent));
            member(link, nameof(SagaParentLink.Id)).GetString().ShouldBe(parentId);
            member(link, nameof(SagaParentLink.SagaType)).GetString().ShouldBe(ParentTypeName);
        }
    }

    [Fact]
    public async Task the_parent_hears_back_from_every_child_with_its_final_state()
    {
        var parentId = Guid.NewGuid().ToString();
        var children = newIds(3);

        await invokeAsync(new StartLinkedParent(parentId, children));

        var first = await invokeAsync(new FinishLinkedChild(children[0], true));
        var completed = first.Executed.SingleMessage<ChildSagaCompleted<LinkedChildSaga>>();
        completed.ChildId.ShouldBe(children[0]);
        completed.Child.Label.ShouldBe($"label-{children[0]}");

        childIdsIn((await stateOfAsync(ParentTypeName, parentId)).ShouldNotBeNull()).Order()
            .ShouldBe(children.Skip(1).Order());

        var second = await invokeAsync(new FinishLinkedChild(children[1], false));
        var failed = second.Executed.SingleMessage<ChildSagaFailed<LinkedChildSaga>>();
        failed.Reason.ShouldBe("not ok");
        failed.Child.Label.ShouldBe($"label-{children[1]}");

        var last = await invokeAsync(new FinishLinkedChild(children[2], true));
        var finished = last.Executed.SingleMessage<LinkedParentFinished>();
        finished.Done.Order().ShouldBe(new[] { $"label-{children[0]}", $"label-{children[2]}" }.Order());
        finished.Failed.ShouldBe([$"label-{children[1]}"]);

        (await stateOfAsync(ParentTypeName, parentId)).ShouldBeNull();
    }

    [Fact]
    public async Task the_links_survive_a_restart_of_the_application()
    {
        var parentId = Guid.NewGuid().ToString();
        var children = newIds(2);

        await invokeAsync(new StartLinkedParent(parentId, children));

        await Host.StopAsync();
        Host.Dispose();
        Host = await buildHostAsync();

        await invokeAsync(new FinishLinkedChild(children[0], true));
        var last = await invokeAsync(new FinishLinkedChild(children[1], true));

        last.Executed.SingleMessage<LinkedParentFinished>().Done.Length.ShouldBe(2);
        (await stateOfAsync(ParentTypeName, parentId)).ShouldBeNull();
    }

    [Fact]
    public async Task cancelling_the_parent_cancels_its_running_children()
    {
        var parentId = Guid.NewGuid().ToString();
        var children = newIds(3);

        await invokeAsync(new StartLinkedParent(parentId, children));
        await invokeAsync(new FinishLinkedChild(children[0], true));

        var cancelled = await invokeAsync(new CancelLinkedParent(parentId));

        cancelled.Executed.MessagesOf<CancelChildSaga<LinkedChildSaga>>().Count().ShouldBe(2);
        cancelled.Executed.MessagesOf<ChildSagaReport>().ShouldBeEmpty();

        (await stateOfAsync(ParentTypeName, parentId)).ShouldBeNull();
        foreach (var childId in children) (await stateOfAsync(ChildTypeName, childId)).ShouldBeNull();
    }
}
