using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Shouldly;
using Wolverine;
using Wolverine.Persistence.Durability;
using Xunit;

namespace CoreTests.Persistence;

// GH-6458. The release a rebuilt receiver could not make in one database runs before the next inbox write to that
// database at that address, exactly once, and never in the background
public class deferred_inbox_releases_6458
{
    private readonly Uri theAddress = new("rabbitmq://queue/orders");
    private readonly DeferredInboxReleases theReleases = new();
    private readonly IMessageStore theDatabase = Substitute.For<IMessageStore>();
    private readonly IMessageInbox theInbox = Substitute.For<IMessageInbox>();

    public deferred_inbox_releases_6458()
    {
        theDatabase.Inbox.Returns(theInbox);
    }

    private Envelope envelopeAt(Uri address) => new() { Id = Guid.NewGuid(), Destination = address };

    [Fact]
    public async Task nothing_is_pending_in_steady_state()
    {
        theReleases.HasPending.ShouldBeFalse();
        await theReleases.BeforeWriteAsync(theDatabase, envelopeAt(theAddress));
        await theInbox.DidNotReceiveWithAnyArgs().ReleaseIncomingAsync(default, default!);
    }

    [Fact]
    public async Task the_first_write_at_the_address_runs_the_release_once()
    {
        theReleases.Defer(theDatabase, 7, theAddress);
        theReleases.HasPending.ShouldBeTrue();

        await theReleases.BeforeWriteAsync(theDatabase, envelopeAt(theAddress));
        await theReleases.BeforeWriteAsync(theDatabase, [envelopeAt(theAddress), envelopeAt(theAddress)]);

        await theInbox.Received(1).ReleaseIncomingAsync(7, theAddress);
        theReleases.HasPending.ShouldBeFalse();
        theReleases.PendingFor(theDatabase).ShouldBeEmpty();
    }

    [Fact]
    public async Task a_write_at_another_address_or_to_another_database_does_not_run_it()
    {
        theReleases.Defer(theDatabase, 7, theAddress);

        await theReleases.BeforeWriteAsync(theDatabase, envelopeAt(new Uri("rabbitmq://queue/other")));

        var otherInbox = Substitute.For<IMessageInbox>();
        var otherDatabase = Substitute.For<IMessageStore>();
        otherDatabase.Inbox.Returns(otherInbox);
        await theReleases.BeforeWriteAsync(otherDatabase, envelopeAt(theAddress));

        await theInbox.DidNotReceiveWithAnyArgs().ReleaseIncomingAsync(default, default!);
        await otherInbox.DidNotReceiveWithAnyArgs().ReleaseIncomingAsync(default, default!);
        theReleases.PendingFor(theDatabase).ShouldBe([theAddress.ToString()]);
    }

    [Fact]
    public async Task a_release_that_still_fails_fails_the_write_and_stays_pending()
    {
        theReleases.Defer(theDatabase, 7, theAddress);
        theInbox.ReleaseIncomingAsync(7, theAddress).ThrowsAsync(new TimeoutException("still down"));

        await Should.ThrowAsync<TimeoutException>(
            async () => await theReleases.BeforeWriteAsync(theDatabase, envelopeAt(theAddress)));

        theReleases.PendingFor(theDatabase).ShouldBe([theAddress.ToString()]);
        theReleases.HasPending.ShouldBeTrue();
    }

    [Fact]
    public void a_release_that_lands_later_forgets_the_deferred_one()
    {
        theReleases.Defer(theDatabase, 7, theAddress);
        theReleases.Forget(theDatabase, theAddress);

        theReleases.HasPending.ShouldBeFalse();
    }

    [Fact]
    public async Task concurrent_writes_run_the_release_once()
    {
        var release = new TaskCompletionSource();
        theInbox.ReleaseIncomingAsync(7, theAddress).Returns(release.Task);
        theReleases.Defer(theDatabase, 7, theAddress);

        var writes = Enumerable.Range(0, 5)
            .Select(_ => theReleases.BeforeWriteAsync(theDatabase, envelopeAt(theAddress)).AsTask())
            .ToArray();

        // None of them may go ahead with its write before the release has landed
        await Task.Delay(50, TestContext.Current.CancellationToken);
        writes.ShouldAllBe(x => !x.IsCompleted);

        release.SetResult();
        await Task.WhenAll(writes);

        await theInbox.Received(1).ReleaseIncomingAsync(7, theAddress);
    }
}
