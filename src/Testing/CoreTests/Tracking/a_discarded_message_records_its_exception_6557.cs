using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Tracking;
using Xunit;

namespace CoreTests.Tracking;

/// <summary>
/// GH-6557. A message an error policy discards (<c>OnException&lt;T&gt;().Discard()</c>) records the exception it was
/// discarded for on its Discarded record, so a test can tell what failed. The discard is still an outcome the policy
/// chose, not an exception detected: the session does not fail on it, and <c>AllExceptions()</c> leaves it out.
/// </summary>
public class a_discarded_message_records_its_exception_6557
{
    [Fact]
    public async Task the_discarded_record_carries_the_exception_and_the_session_still_passes()
    {
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(DiscardedOrderHandler6557));
                opts.OnException<OrderClosed6557>().Discard();
            }).StartAsync(TestContext.Current.CancellationToken);

        // Asserts on exceptions detected, as by default: a discard is not one
        var session = await host.TrackActivity().Timeout(10.Seconds())
            .SendMessageAndWaitAsync(new DiscardedOrder6557());

        var discarded = session.AllRecordsInOrder(MessageEventType.Discarded).ShouldHaveSingleItem();
        discarded.Exception.ShouldBeOfType<OrderClosed6557>().Message.ShouldBe("The order is closed");

        session.AllExceptions().ShouldBeEmpty();
    }
}

public record DiscardedOrder6557;

public class OrderClosed6557() : Exception("The order is closed");

public static class DiscardedOrderHandler6557
{
    public static void Handle(DiscardedOrder6557 message) => throw new OrderClosed6557();
}
