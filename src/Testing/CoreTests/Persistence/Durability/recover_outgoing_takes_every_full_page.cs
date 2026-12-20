using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Transports.Sending;
using Xunit;

namespace CoreTests.Persistence.Durability;

/// <summary>
/// One recovery pass used to send a single page of the outbox for each destination and then wait for the next poll,
/// which held whatever an interruption had left there to about 20 messages a second at the default settings.
/// </summary>
public class recover_outgoing_takes_every_full_page : IAsyncLifetime
{
    private static readonly Uri TheDestination = "stub://outbox-backlog".ToUri();

    private readonly ISendingAgent theAgent = Substitute.For<ISendingAgent>();
    private readonly IMessageStore theStore = Substitute.For<IMessageStore>();
    private readonly Queue<Envelope> theOutbox = new();
    private readonly List<Envelope> theSent = [];
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery();
                opts.Durability.RecoveryBatchSize = 10;
                opts.PublishMessage<OutboxBacklogMessage>().To(TheDestination);
            }).StartAsync();

        var endpoint = _host.GetRuntime().Endpoints.GetOrBuildSendingAgent(TheDestination).Endpoint;
        theAgent.Destination.Returns(TheDestination);
        theAgent.Endpoint.Returns(endpoint);
        theAgent.IsDurable.Returns(true);
        theAgent.EnqueueOutgoingAsync(Arg.Do<Envelope>(theSent.Add)).Returns(ValueTask.CompletedTask);

        var outbox = Substitute.For<IMessageOutbox>();
        theStore.Outbox.Returns(outbox);
        outbox.LoadOutgoingAsync(TheDestination).Returns(_ =>
        {
            var page = new List<Envelope>();
            while (page.Count < 10 && theOutbox.TryDequeue(out var envelope)) page.Add(envelope);
            return page;
        });
        outbox.DiscardAndReassignOutgoingAsync(Arg.Any<Envelope[]>(), Arg.Any<Envelope[]>(), Arg.Any<int>())
            .Returns(Task.CompletedTask);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private async Task recoverOnce(int stored)
    {
        for (var i = 0; i < stored; i++)
            theOutbox.Enqueue(new Envelope(new OutboxBacklogMessage()) { Destination = TheDestination });

        var runtime = _host.GetRuntime();
        await new RecoverOutgoingMessagesCommand(theAgent, theStore, NullLogger.Instance)
            .ExecuteAsync(runtime, CancellationToken.None);
        await runtime.RecoveryLanes.WaitForIdleAsync();
    }

    [Theory]
    [InlineData(4)]
    [InlineData(10)]
    [InlineData(57)]
    public async Task one_pass_sends_everything_that_is_waiting(int stored)
    {
        await recoverOnce(stored);

        theSent.Count.ShouldBe(stored);
        theSent.Distinct().Count().ShouldBe(stored);
    }

    [Fact]
    public async Task a_destination_that_stops_accepting_gets_no_more_pages()
    {
        theAgent.Latched.Returns(_ => theSent.Count >= 20);

        await recoverOnce(57);

        theSent.Count.ShouldBe(20);
        theOutbox.Count.ShouldBe(37);
    }
}

public record OutboxBacklogMessage;
