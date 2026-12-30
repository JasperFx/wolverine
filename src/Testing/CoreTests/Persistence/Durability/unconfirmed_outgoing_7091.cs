using JasperFx;
using JasperFx.Core;
using JasperFx.MultiTenancy;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Durability.ScheduledMessageManagement;
using Wolverine.Runtime;
using Wolverine.Transports;
using Wolverine.Transports.Sending;
using Xunit;

namespace CoreTests.Persistence.Durability;

/// <summary>
/// GH-7091. The rules for the messages a failed attempt stored: released once when their rows turn out to be there,
/// however long the store took to answer, and left alone otherwise
/// </summary>
public class unconfirmed_outgoing_7091 : IAsyncDisposable
{
    private const int TheNode = 5;

    private static readonly Uri TheBroker = new("stub://gh7091");
    private static readonly Uri TheLocalQueue = new("local://gh7091");

    private readonly CancellationTokenSource theCancellation = new();
    private readonly DurabilitySettings theSettings = new() { AssignedNodeNumber = TheNode };
    private readonly UnconfirmedOutgoing theUnconfirmed;
    private readonly FakeStore theStore = new();

    public unconfirmed_outgoing_7091()
    {
        theUnconfirmed = new UnconfirmedOutgoing(theSettings, NullLogger.Instance, theCancellation.Token)
        {
            CheckDelays = [TimeSpan.Zero, 100.Milliseconds(), 500.Milliseconds()],
            RetryDelay = 100.Milliseconds()
        };
    }

    public async ValueTask DisposeAsync()
    {
        await theCancellation.CancelAsync();
        theCancellation.Dispose();
    }

    private static Envelope envelopeTo(Uri destination, bool durable = true,
        EnvelopeStatus status = EnvelopeStatus.Outgoing)
    {
        var agent = Substitute.For<ISendingAgent>();
        agent.IsDurable.Returns(durable);
        agent.Destination.Returns(destination);
        return new Envelope { Id = Guid.NewGuid(), Destination = destination, Sender = agent, Status = status };
    }

    private async Task waitUntilSettledAsync()
    {
        var deadline = DateTimeOffset.UtcNow.Add(15.Seconds());
        while (theUnconfirmed.Count > 0 && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(25.Milliseconds(), TestContext.Current.CancellationToken);
        }

        theUnconfirmed.Count.ShouldBe(0);
    }

    [Fact]
    public async Task releases_every_row_the_commit_left_once()
    {
        var envelopes = new[] { envelopeTo(TheBroker), envelopeTo(TheBroker), envelopeTo(TheBroker) };
        theStore.OutgoingOwners(envelopes, TheNode);

        theUnconfirmed.Track(envelopes, theStore.Store);
        await waitUntilSettledAsync();

        theStore.ReleasedOutgoing.Order().ShouldBe(envelopes.Select(x => x.Id).Order());
    }

    [Fact]
    public async Task waits_for_a_store_that_cannot_be_reached()
    {
        var envelope = envelopeTo(TheBroker);
        theStore.OutgoingOwners([envelope], TheNode);
        theStore.IsDown = true;

        theUnconfirmed.Track([envelope], theStore.Store);

        // More failed checks than a store that answers would get
        var deadline = DateTimeOffset.UtcNow.Add(15.Seconds());
        while (theStore.Queries < 5 && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(25.Milliseconds(), TestContext.Current.CancellationToken);
        }

        theUnconfirmed.Count.ShouldBe(1);
        theStore.ReleasedOutgoing.ShouldBeEmpty();

        theStore.IsDown = false;
        await waitUntilSettledAsync();

        theStore.ReleasedOutgoing.ShouldBe([envelope.Id]);
    }

    [Fact]
    public async Task finds_a_commit_the_server_applies_after_the_first_check()
    {
        var envelope = envelopeTo(TheBroker);
        theUnconfirmed.Track([envelope], theStore.Store);

        var deadline = DateTimeOffset.UtcNow.Add(15.Seconds());
        while (theStore.Queries < 1 && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(5.Milliseconds(), TestContext.Current.CancellationToken);
        }

        theStore.OutgoingOwners([envelope], TheNode);
        await waitUntilSettledAsync();

        theStore.ReleasedOutgoing.ShouldBe([envelope.Id]);
    }

    [Fact]
    public async Task gives_up_when_the_commit_really_failed()
    {
        theUnconfirmed.Track([envelopeTo(TheBroker), envelopeTo(TheLocalQueue)], theStore.Store);
        await waitUntilSettledAsync();

        theStore.ReleasedOutgoing.ShouldBeEmpty();
        theStore.ReleasedIncoming.ShouldBeEmpty();
    }

    [Fact]
    public async Task leaves_a_row_another_node_has_taken_over()
    {
        var envelope = envelopeTo(TheBroker);
        theStore.OutgoingOwners([envelope], TheNode + 1);

        theUnconfirmed.Track([envelope], theStore.Store);
        await waitUntilSettledAsync();

        theStore.ReleasedOutgoing.ShouldBeEmpty();
    }

    [Fact]
    public async Task drops_everything_when_this_node_was_ejected_meanwhile()
    {
        // The ejection releases the node's rows, and this node's own recovery may have claimed them again since
        var outgoing = envelopeTo(TheBroker);
        var incoming = envelopeTo(TheLocalQueue, status: EnvelopeStatus.Incoming);
        theStore.OutgoingOwners([outgoing], TheNode);
        theStore.Incoming.Add(incoming.Id);
        theStore.IsDown = true;

        theUnconfirmed.Track([outgoing, incoming], theStore.Store);
        Interlocked.Increment(ref theSettings.OutboxFence);
        theStore.IsDown = false;

        await waitUntilSettledAsync();

        theStore.ReleasedOutgoing.ShouldBeEmpty();
        theStore.ReleasedIncoming.ShouldBeEmpty();
    }

    [Fact]
    public async Task releases_the_inbox_rows_of_messages_for_a_durable_local_queue()
    {
        var envelope = envelopeTo(TheLocalQueue, status: EnvelopeStatus.Incoming);
        theStore.Incoming.Add(envelope.Id);

        theUnconfirmed.Track([envelope], theStore.Store);
        await waitUntilSettledAsync();

        theStore.ReleasedIncoming.ShouldBe([envelope.Id]);
        theStore.ReleasedOutgoing.ShouldBeEmpty();
    }

    [Fact]
    public void ignores_what_was_never_stored_or_is_recoverable_already()
    {
        theUnconfirmed.Track(
        [
            envelopeTo(TheBroker, durable: false),
            envelopeTo(TheLocalQueue, status: EnvelopeStatus.Scheduled)
        ], theStore.Store);

        theUnconfirmed.Count.ShouldBe(0);
    }

    [Fact]
    public void does_nothing_where_outbox_rows_have_no_owner()
    {
        theSettings.Mode = DurabilityMode.ServerlessWithOutbox;
        theUnconfirmed.Track([envelopeTo(TheBroker)], theStore.Store);
        theUnconfirmed.Count.ShouldBe(0);
    }

    [Fact]
    public async Task looks_in_the_database_of_the_messages_tenant()
    {
        var tenantStore = new FakeStore();
        var source = Substitute.For<ITenantedMessageSource>();
        source.FindAsync("blue").Returns(new ValueTask<IMessageStore>(tenantStore.Store));
        source.AllActive().Returns([tenantStore.Store]);

        var runtime = Substitute.For<IWolverineRuntime>();
        runtime.LoggerFactory.Returns(NullLoggerFactory.Instance);
        runtime.DurabilitySettings.Returns(theSettings);
        runtime.Options.Returns(new WolverineOptions { AutoBuildMessageStorageOnStartup = AutoCreate.None });
        var composite = new MultiTenantedMessageStore(theStore.Store, runtime, source);

        var blue = envelopeTo(TheBroker);
        blue.TenantId = "blue";
        var untenanted = envelopeTo(TheBroker);
        tenantStore.OutgoingOwners([blue], TheNode);
        theStore.OutgoingOwners([untenanted], TheNode);

        theUnconfirmed.Track([blue, untenanted], composite);
        await waitUntilSettledAsync();

        tenantStore.ReleasedOutgoing.ShouldBe([blue.Id]);
        theStore.ReleasedOutgoing.ShouldBe([untenanted.Id]);
    }

    // GH-7098. A context that keeps its messages after a failed commit, such as an IDbContextOutbox, may save again

    [Fact]
    public async Task does_not_release_what_the_context_took_back_to_send_itself()
    {
        var envelopes = new[] { envelopeTo(TheBroker), envelopeTo(TheBroker) };
        theStore.IsDown = true;

        var tracked = theUnconfirmed.Track(envelopes, theStore.Store);
        tracked.ShouldNotBeNull();
        theUnconfirmed.Withdraw(tracked).ShouldBeNull();
        theUnconfirmed.Count.ShouldBe(0);

        // Its second save stored the rows and is about to flush them
        theStore.OutgoingOwners(envelopes, TheNode);
        theStore.IsDown = false;

        await waitUntilSettledAsync();
        await Task.Delay(300.Milliseconds(), TestContext.Current.CancellationToken);
        theStore.ReleasedOutgoing.ShouldBeEmpty();
    }

    [Fact]
    public async Task does_not_release_what_was_taken_back_while_the_store_was_asked()
    {
        var envelope = envelopeTo(TheBroker);
        theStore.OutgoingOwners([envelope], TheNode);
        theStore.HoldAnswers();

        var tracked = theUnconfirmed.Track([envelope], theStore.Store);
        await theStore.WaitForQueryAsync();

        // The answer that found the row is on its way
        theUnconfirmed.Withdraw(tracked!).ShouldBeNull();
        theStore.ReleaseAnswers();

        await waitUntilSettledAsync();
        await Task.Delay(300.Milliseconds(), TestContext.Current.CancellationToken);
        theStore.ReleasedOutgoing.ShouldBeEmpty();
    }

    [Fact]
    public async Task says_which_messages_it_released_before_they_were_taken_back()
    {
        var stored = envelopeTo(TheBroker);
        var notStored = envelopeTo(TheBroker);
        theStore.OutgoingOwners([stored], TheNode);

        var tracked = theUnconfirmed.Track([stored, notStored], theStore.Store);
        var deadline = DateTimeOffset.UtcNow.Add(15.Seconds());
        while (theUnconfirmed.Count > 1 && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(5.Milliseconds(), TestContext.Current.CancellationToken);
        }

        // The recovery sends the first one, so the context must not
        theUnconfirmed.Withdraw(tracked!).ShouldBe([stored.Id]);
        theStore.ReleasedOutgoing.ShouldBe([stored.Id]);
        theUnconfirmed.Count.ShouldBe(0);
    }

    // The rows of one message database, and what was released in it
    private class FakeStore
    {
        private readonly Dictionary<Guid, int> _outgoing = new();
        private readonly object _locker = new();
        private int _queries;

        public FakeStore()
        {
            var outbox = Substitute.For<IMessageOutbox, IOutboxScheduledMessages>();
            Store.Outbox.Returns(outbox);
            var inbox = Substitute.For<IMessageInbox>();
            Store.Inbox.Returns(inbox);

            ((IOutboxScheduledMessages)outbox).LoadClaimedOutgoingAsync(Arg.Any<Envelope[]>(), Arg.Any<int>())
                .Returns(async call =>
                {
                    Interlocked.Increment(ref _queries);
                    if (IsDown) throw new TimeoutException("The store is down");

                    Envelope[] found;
                    var asked = call.Arg<Envelope[]>();
                    var ownerId = call.Arg<int>();
                    lock (_locker)
                    {
                        found = asked.Where(x => _outgoing.TryGetValue(x.Id, out var owner) && owner == ownerId)
                            .ToArray();
                    }

                    _queried.TrySetResult();
                    if (_held != null) await _held.Task;

                    return (IReadOnlyList<Envelope>)found;
                });

            outbox.DiscardAndReassignOutgoingAsync(Arg.Any<Envelope[]>(), Arg.Any<Envelope[]>(),
                TransportConstants.AnyNode).Returns(call =>
            {
                lock (_locker) ReleasedOutgoing.AddRange(call.ArgAt<Envelope[]>(1).Select(x => x.Id));
                return Task.CompletedTask;
            });

            inbox.ExistsAsync(Arg.Any<Envelope>(), Arg.Any<CancellationToken>()).Returns(call => IsDown
                ? throw new TimeoutException("The store is down")
                : Task.FromResult(Incoming.Contains(call.Arg<Envelope>().Id)));

            Store.ReassignIncomingAsync(TransportConstants.AnyNode, Arg.Any<IReadOnlyList<Envelope>>())
                .Returns(call =>
                {
                    lock (_locker)
                    {
                        ReleasedIncoming.AddRange(call.Arg<IReadOnlyList<Envelope>>().Select(x => x.Id));
                    }

                    return Task.CompletedTask;
                });
        }

        public IMessageStore Store { get; } = Substitute.For<IMessageStore>();
        public volatile bool IsDown;

        private volatile TaskCompletionSource? _held;
        private readonly TaskCompletionSource _queried = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void HoldAnswers() => _held = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ReleaseAnswers() => _held!.SetResult();

        public Task WaitForQueryAsync() =>
            _queried.Task.WaitAsync(15.Seconds(), TestContext.Current.CancellationToken);

        public int Queries => Volatile.Read(ref _queries);
        public HashSet<Guid> Incoming { get; } = [];
        public List<Guid> ReleasedOutgoing { get; } = [];
        public List<Guid> ReleasedIncoming { get; } = [];

        public void OutgoingOwners(IEnumerable<Envelope> envelopes, int owner)
        {
            lock (_locker)
            {
                foreach (var envelope in envelopes) _outgoing[envelope.Id] = owner;
            }
        }
    }
}
