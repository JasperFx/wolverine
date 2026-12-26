using System.Net.Sockets;
using Azure.Messaging.EventHubs;
using Shouldly;
using Wolverine.AzureEventHubs.Internal;
using Wolverine.Transports;
using Xunit;

namespace Wolverine.AzureEventHubs.Tests;

public class EventHubHealthTests
{
    private static readonly Exception theMissingHub =
        new EventHubsException(false, "orders", "gone", EventHubsException.FailureReason.ResourceNotFound);

    private readonly EventHubProblems theProblems = new(TimeProvider.System);
    private readonly AzureEventHubsTransport theTransport = new("other");
    private readonly List<string> theChecked = [];
    private Exception? theFailure;
    private bool theHubExists = true;

    private Task<TransportHealthResult> checkAsync()
    {
        return new AzureEventHubsHealthCheck(theTransport)
        {
            CheckSending = hub =>
            {
                theChecked.Add(hub.HubName);
                return theFailure != null ? Task.FromException<bool>(theFailure) : Task.FromResult(theHubExists);
            }
        }.CheckHealthAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public void a_success_ends_only_the_problem_it_belongs_to()
    {
        theProblems.Failed(EventHubActivity.Receive, "0", new TimeoutException("a"));
        theProblems.Failed(EventHubActivity.Receive, "1", new TimeoutException("b"));
        theProblems.Failed(EventHubActivity.SaveCheckpoint, "0", new IOException("c"));

        theProblems.Succeeded(EventHubActivity.Receive, "0");

        theProblems.Current.Select(x => x.Exception.Message).Order().ShouldBe(["b", "c"]);
    }

    [Fact]
    public void one_failure_reported_twice_is_one_problem()
    {
        var failure = new IOException("storage is down");

        theProblems.Failed(EventHubActivity.ShareOwnership, null, failure);
        theProblems.Failed(EventHubActivity.Receive, "0", failure);

        theProblems.Current.Single().Activity.ShouldBe(EventHubActivity.ShareOwnership);
    }

    [Fact]
    public void the_problems_of_a_partition_leave_with_it()
    {
        theProblems.Failed(EventHubActivity.Receive, "0", new TimeoutException());
        theProblems.Failed(EventHubActivity.Receive, "1", new TimeoutException());
        theProblems.Failed(EventHubActivity.ReadHub, null, new TimeoutException());

        theProblems.KeepOnlyPartitions(new HashSet<string> { "1", "2" });

        theProblems.Current.Select(x => x.PartitionId).Order().ShouldBe([null, "1"]);
    }

    [Fact]
    public void connection_state()
    {
        theProblems.ConnectionState.ShouldBe(TransportConnectionState.Connected);

        // Another service, which says nothing about the connection to the hub
        theProblems.Failed(EventHubActivity.ShareOwnership, null, new IOException());
        theProblems.Failed(EventHubActivity.SaveCheckpoint, "0", new IOException());
        theProblems.ConnectionState.ShouldBe(TransportConnectionState.Connected);

        theProblems.Failed(EventHubActivity.Receive, "0", new TimeoutException());
        theProblems.ConnectionState.ShouldBe(TransportConnectionState.Reconnecting);

        theProblems.Failed(EventHubActivity.ReadHub, null, new UnauthorizedAccessException());
        theProblems.ConnectionState.ShouldBe(TransportConnectionState.Disconnected);

        theProblems.Succeeded(EventHubActivity.ReadHub);
        theProblems.Succeeded(EventHubActivity.Receive, "0");
        theProblems.ConnectionState.ShouldBe(TransportConnectionState.Connected);
    }

    [Fact]
    public async Task without_any_hub_there_is_nothing_to_check()
    {
        var result = await checkAsync();

        result.Status.ShouldBe(TransportHealthStatus.Healthy);
        result.Protocol.ShouldBe("other");
        theChecked.ShouldBeEmpty();
    }

    [Fact]
    public async Task an_application_that_only_sends_checks_one_hub()
    {
        _ = theTransport.Hubs["orders"];
        _ = theTransport.Hubs["invoices"];

        (await checkAsync()).Status.ShouldBe(TransportHealthStatus.Healthy);
        theChecked.Count.ShouldBe(1);
    }

    [Fact]
    public async Task a_failed_send_counts_until_the_hub_can_be_sent_to_again()
    {
        var hub = theTransport.Hubs["orders"];
        _ = theTransport.Hubs["invoices"];
        EventHubSending.RecordFailure(hub, theMissingHub, CancellationToken.None);

        theHubExists = false;
        var missing = await checkAsync();
        missing.Status.ShouldBe(TransportHealthStatus.Degraded);
        missing.Message.ShouldBe("Event hub orders does not exist");

        theFailure = new EventHubRefusedException("send to", "orders", new UnauthorizedAccessException("no"));
        (await checkAsync()).Status.ShouldBe(TransportHealthStatus.Degraded);

        theFailure = new SocketException();
        (await checkAsync()).Status.ShouldBe(TransportHealthStatus.Unhealthy);

        theFailure = null;
        theHubExists = true;
        (await checkAsync()).Status.ShouldBe(TransportHealthStatus.Healthy);
        hub.SendProblems.Current.ShouldBeEmpty();
        theChecked.Distinct().ShouldBe(["orders"]);
    }

    [Fact]
    public void an_oversized_event_or_a_shutdown_is_no_problem_of_the_hub()
    {
        var hub = theTransport.Hubs["orders"];

        EventHubSending.RecordFailure(hub,
            new EventHubsException(false, "orders", "big", EventHubsException.FailureReason.MessageSizeExceeded),
            CancellationToken.None);
        EventHubSending.RecordFailure(hub, new TaskCanceledException(), new CancellationToken(true));

        hub.SendProblems.Current.ShouldBeEmpty();
    }
}
