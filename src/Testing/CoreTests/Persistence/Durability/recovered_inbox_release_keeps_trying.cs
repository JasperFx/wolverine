using JasperFx.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Wolverine.Persistence.Durability;
using Xunit;

namespace CoreTests.Persistence.Durability;

/// <summary>
/// Messages that inbox recovery claimed and could not use are handed back to any node. A hand-back that fails is tried
/// again, because no other recovery takes them while this live node owns them
/// </summary>
public class recovered_inbox_release_keeps_trying
{
    private readonly FakeTimeProvider _clock = new();
    private readonly DurabilitySettings _settings;
    private readonly IMessageStore _store = Substitute.For<IMessageStore>();
    private readonly Uri _destination = new("stub://handed-back");
    private readonly Envelope[] _envelopes = [new Envelope { Id = Guid.NewGuid() }];
    private int _tries;
    private bool _databaseIsDown = true;

    public recovered_inbox_release_keeps_trying()
    {
        _settings = new DurabilitySettings { Clock = _clock };
        _store.ReleaseClaimedIncomingAsync(Arg.Any<int>(), Arg.Any<IReadOnlyList<Envelope>>()).Returns(_ =>
        {
            Interlocked.Increment(ref _tries);
            return _databaseIsDown
                ? Task.FromException(new InvalidOperationException("The database is down"))
                : Task.CompletedTask;
        });
    }

    private Task releaseAsync() =>
        RecoveredInboxRelease.ReleaseAsync(_store, _destination, _envelopes, _settings, NullLogger.Instance);

    // The next try is asked for in the background, so the clock moves until it has happened
    private async Task untilTriedAsync(int tries)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (Volatile.Read(ref _tries) < tries)
        {
            (DateTimeOffset.UtcNow < deadline).ShouldBeTrue($"Tried {_tries} time(s), not {tries}");
            _clock.Advance(30.Seconds());
            await Task.Delay(10.Milliseconds(), TestContext.Current.CancellationToken);
        }
    }

    private async Task moreTimePassesAsync()
    {
        for (var i = 0; i < 20; i++)
        {
            _clock.Advance(1.Minutes());
            await Task.Delay(10.Milliseconds(), TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task a_failed_release_is_tried_again_until_it_lands()
    {
        await releaseAsync();
        await untilTriedAsync(4);

        _databaseIsDown = false;
        await untilTriedAsync(Volatile.Read(ref _tries) + 1);
        await Task.Delay(100.Milliseconds(), TestContext.Current.CancellationToken);
        var tries = Volatile.Read(ref _tries);

        await moreTimePassesAsync();
        _tries.ShouldBe(tries);
    }

    [Fact]
    public async Task no_more_tries_once_the_node_stops()
    {
        await releaseAsync();
        await untilTriedAsync(2);

        _settings.Cancel();
        await Task.Delay(100.Milliseconds(), TestContext.Current.CancellationToken);
        var tries = Volatile.Read(ref _tries);

        await moreTimePassesAsync();
        _tries.ShouldBe(tries);
    }

    // Another node may have claimed the messages since, so every try names the node that is letting go of them
    [Fact]
    public async Task every_try_releases_only_what_this_node_still_owns()
    {
        await releaseAsync();
        await untilTriedAsync(3);

        await _store.DidNotReceive().ReassignIncomingAsync(Arg.Any<int>(), Arg.Any<IReadOnlyList<Envelope>>());
        await _store.DidNotReceive().ReleaseClaimedIncomingAsync(Arg.Is<int>(x => x != _settings.AssignedNodeNumber),
            Arg.Any<IReadOnlyList<Envelope>>());

        _settings.Cancel();
    }
}
