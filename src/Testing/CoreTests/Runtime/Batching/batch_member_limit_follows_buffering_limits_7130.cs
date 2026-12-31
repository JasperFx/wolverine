using JasperFx.Core;
using Shouldly;
using Wolverine;
using Wolverine.Runtime.Batching;
using Wolverine.Transports;
using Wolverine.Transports.Stub;
using Xunit;

namespace CoreTests.Runtime.Batching;

public record FollowingItem7130(int Number);

/// <summary>
/// GH-7130. The limit on messages in batches was read from BufferingLimits once, when the first batched message arrived,
/// so a change at runtime never reached it, while back pressure used the new limits at its next check
/// </summary>
public class batch_member_limit_follows_buffering_limits_7130
{
    private readonly BatchingOptions theBatch = new(typeof(FollowingItem7130)) { BatchSize = 2 };

    // The limit follows its endpoint's BufferingLimits, so each test changes them through the endpoint
    private static StubEndpoint endpointWith(BufferingLimits limits)
        => new("following-7130", new StubTransport()) { BufferingLimits = limits };

    private async Task<Envelope> enterAsync(BatchMemberLimit limit)
    {
        var envelope = new Envelope(new FollowingItem7130(1));
        (await limit.TryEnterAsync(envelope, theBatch, TestContext.Current.CancellationToken, TestContext.Current.CancellationToken)).ShouldBeTrue();
        return envelope;
    }

    private Task<bool> waitingEntry(BatchMemberLimit limit, out Envelope envelope)
    {
        envelope = new Envelope(new FollowingItem7130(2));
        return limit.TryEnterAsync(envelope, theBatch, TestContext.Current.CancellationToken, TestContext.Current.CancellationToken).AsTask();
    }

    [Fact]
    public async Task a_higher_limit_makes_room_at_once()
    {
        var endpoint = endpointWith(new BufferingLimits(3, 1));
        var limit = endpoint.BatchMemberLimit;
        for (var i = 0; i < 3; i++) await enterAsync(limit);

        var entering = waitingEntry(limit, out _);
        await Task.Delay(100.Milliseconds(), TestContext.Current.CancellationToken);
        entering.IsCompleted.ShouldBeFalse();

        endpoint.BufferingLimits = new BufferingLimits(5, 2);

        (await entering.WaitAsync(5.Seconds(), TestContext.Current.CancellationToken)).ShouldBeTrue();
        limit.Maximum.ShouldBe(5);
        limit.Held.ShouldBe(4);
    }

    [Fact]
    public async Task a_lower_limit_waits_for_the_running_batches()
    {
        var endpoint = endpointWith(new BufferingLimits(6, 3));
        var limit = endpoint.BatchMemberLimit;
        var held = new List<Envelope>();
        for (var i = 0; i < 5; i++) held.Add(await enterAsync(limit));

        endpoint.BufferingLimits = new BufferingLimits(3, 1);
        limit.Maximum.ShouldBe(3);

        // Nothing is taken from the batches that run: all five keep their places
        limit.Held.ShouldBe(5);

        var entering = waitingEntry(limit, out _);

        // Two of them finish: down to the new limit, so still no room
        held[0].ReleaseBatchPlace();
        held[1].ReleaseBatchPlace();
        await Task.Delay(100.Milliseconds(), TestContext.Current.CancellationToken);
        entering.IsCompleted.ShouldBeFalse();
        limit.Held.ShouldBe(3);

        // One more, and there is room for the waiting message
        held[2].ReleaseBatchPlace();
        (await entering.WaitAsync(5.Seconds(), TestContext.Current.CancellationToken)).ShouldBeTrue();
        limit.Held.ShouldBe(3);
    }

    [Fact]
    public async Task never_below_the_batch_sizes_together()
    {
        var endpoint = endpointWith(new BufferingLimits(10, 5));
        var limit = endpoint.BatchMemberLimit;
        await enterAsync(limit);

        endpoint.BufferingLimits = new BufferingLimits(1, 1);

        // BatchSize is 2, so a batch can still fill up
        limit.Maximum.ShouldBe(2);
    }

    [Fact]
    public async Task the_endpoint_passes_a_change_on()
    {
        var endpoint = endpointWith(new BufferingLimits(10, 5));

        await enterAsync(endpoint.BatchMemberLimit);
        endpoint.BatchMemberLimit.Maximum.ShouldBe(10);

        // Before GH-7130 the limit stayed at 10
        endpoint.BufferingLimits = new BufferingLimits(4, 2);
        endpoint.BatchMemberLimit.Maximum.ShouldBe(4);

        endpoint.BufferingLimits = new BufferingLimits(20, 10);
        endpoint.BatchMemberLimit.Maximum.ShouldBe(20);
    }
}
