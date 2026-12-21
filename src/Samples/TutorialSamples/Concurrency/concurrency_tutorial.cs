using Alba;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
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
}
