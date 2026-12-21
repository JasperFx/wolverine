using Alba;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Wolverine;
using Wolverine.Tracking;

namespace TutorialSamples.Concurrency;

public class concurrency_tutorial
{
    [Fact]
    public async Task a_stale_version_goes_straight_to_the_dead_letter_queue()
    {
        await using var host = await TutorialHost.StartWithMartenAsync("tutorial_concurrency", ["TutorialSamples.Concurrency"]);

        var id = Guid.CreateVersion7();
        await using (var session = host.DocumentStore().LightweightSession())
        {
            session.Events.StartStream<Order>(id, new OrderCreated(["Hat", "Boots"]));
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await host.SendMessageAndWaitAsync(new MarkItemReady(id, "Hat", 1));

        var tracked = await host.TrackActivity().DoNotAssertOnExceptionsDetected()
            .SendMessageAndWaitAsync(new MarkItemReady(id, "Boots", 1));

        tracked.MovedToErrorQueue.SingleMessage<MarkItemReady>().ItemName.ShouldBe("Boots");
        tracked.ExecutionStarted.Envelopes().Count().ShouldBe(1);
    }

    private static readonly string[] Items = ["Hat", "Boots", "Belt", "Coat", "Scarf", "Gloves", "Socks", "Tie"];

    private static async Task<Guid> startOrder(IAlbaHost host)
    {
        var id = Guid.CreateVersion7();
        await using var session = host.DocumentStore().LightweightSession();
        session.Events.StartStream<Order>(id, new OrderCreated(Items));
        await session.SaveChangesAsync();
        return id;
    }

    private static async Task<Order> order(IAlbaHost host, Guid id)
    {
        await using var session = host.DocumentStore().QuerySession();
        return (await session.Events.AggregateStreamAsync<Order>(id))!;
    }

    [Fact]
    public async Task concurrency_failures_are_retried()
    {
        FlakyUpdateHandler.Attempts = 0;
        await using var host = await TutorialHost.StartWithMartenAsync("tutorial_concurrency", ["TutorialSamples.Concurrency"],
            wolverine: ConcurrencyConfiguration.RetryConcurrencyFailures);

        var tracked = await host.TrackActivity().DoNotAssertOnExceptionsDetected()
            .SendMessageAndWaitAsync(new FlakyUpdate(Guid.NewGuid()));

        FlakyUpdateHandler.Attempts.ShouldBe(3);
        tracked.MovedToErrorQueue.MessagesOf<FlakyUpdate>().ShouldBeEmpty();
    }

    [Fact]
    public async Task an_http_endpoint_retries_concurrency_failures_too()
    {
        FlakyEndpoint.Attempts = 0;
        await using var host = await TutorialHost.StartWithMartenAsync("tutorial_concurrency", ["TutorialSamples.Concurrency"],
            wolverine: ConcurrencyConfiguration.RetryConcurrencyFailures);

        await host.Scenario(x => { x.Post.Url("/orders/flaky"); x.StatusCodeShouldBe(200); });

        FlakyEndpoint.Attempts.ShouldBe(3);
    }

    [Fact]
    public async Task a_stale_version_over_http_is_a_409()
    {
        await using var host = await TutorialHost.StartWithMartenAsync("tutorial_concurrency", ["TutorialSamples.Concurrency"]);
        var id = await startOrder(host);

        await host.Scenario(x => { x.Post.Json(new MarkItemReady(id, "Hat", 1)).ToUrl("/orders/ready"); x.StatusCodeShouldBe(204); });

        await host.Scenario(x =>
        {
            x.Post.Json(new MarkItemReady(id, "Boots", 1)).ToUrl("/orders/ready");
            x.StatusCodeShouldBe(409);
            x.ContentTypeShouldBe("application/problem+json");
        });
    }

    [Fact]
    public async Task an_exclusive_lock_makes_simultaneous_commands_wait()
    {
        await using var host = await TutorialHost.StartWithMartenAsync("tutorial_concurrency", ["TutorialSamples.Concurrency"]);
        var id = await startOrder(host);

        // All at once, with no retries configured
        await host.ExecuteAndWaitAsync(bus =>
            Task.WhenAll(Items.Select(item => bus.InvokeAsync(new PackItem(id, item)))));

        (await order(host, id)).Waiting.ShouldBeEmpty();
    }

    [Fact]
    public async Task partitioning_handles_one_message_per_order_at_a_time()
    {
        await using var host = await TutorialHost.StartWithMartenAsync("tutorial_concurrency", ["TutorialSamples.Concurrency"],
            wolverine: ConcurrencyConfiguration.PartitionByOrder);
        var id = await startOrder(host);

        var tracked = await host.ExecuteAndWaitAsync(async bus =>
        {
            foreach (var item in Items) await bus.PublishAsync(new ShipItem(id, item));
        });

        tracked.MovedToErrorQueue.MessagesOf<ShipItem>().ShouldBeEmpty();
        (await order(host, id)).Waiting.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_strictly_ordered_queue_handles_messages_in_order()
    {
        StartImportHandler.Handled.Clear();
        await using var host = await TutorialHost.StartWithMartenAsync("tutorial_concurrency", ["TutorialSamples.Concurrency"],
            wolverine: ConcurrencyConfiguration.StrictOrdering);

        await host.TrackActivity().IncludeExternalTransports().ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async bus =>
        {
            for (var i = 1; i <= 10; i++) await bus.PublishAsync(new StartImport(i));
        }));

        StartImportHandler.Handled.ShouldBe(Enumerable.Range(1, 10));
    }
}
