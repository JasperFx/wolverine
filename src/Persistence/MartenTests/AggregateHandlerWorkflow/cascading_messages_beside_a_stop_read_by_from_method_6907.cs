using IntegrationTests;
using JasperFx.Resources;
using Marten;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Marten;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace MartenTests.AggregateHandlerWorkflow;

/// <summary>
///     GH-6907, a follow-up to GH-6865. A <c>Validate</c> returns a <see cref="HandlerContinuation" />, cascading
///     messages and a value a <c>FromMethod</c> reads. The messages returned beside the stop have to be enqueued before
///     the stop is checked, as they are when nothing reads the other value. GH-6865 made the stop wait for nothing that
///     reads the third value, but the cascading messages were also arranged after the stop, so on the stop path they
///     were lost without an error.
/// </summary>
public class cascading_messages_beside_a_stop_read_by_from_method_6907 : IAsyncLifetime
{
    private readonly ITestOutputHelper _output;
    private IHost _host = null!;

    public cascading_messages_beside_a_stop_read_by_from_method_6907(ITestOutputHelper output)
    {
        _output = output;
    }

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(OrderFactHandler6907))
                    .IncludeType(typeof(FollowUpHandler6907));

                opts.Durability.Mode = DurabilityMode.Solo;

                opts.Services.AddMarten(m =>
                {
                    m.DisableNpgsqlLogging = true;
                    m.Connection(Servers.PostgresConnectionString);
                    m.DatabaseSchemaName = "cascade_beside_stop_6907";
                }).IntegrateWithWolverine().UseLightweightSessions();

                // Set up, never reset: a reset clears resources other hosts in this test run share
                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private string sourceCode()
    {
        _host.GetRuntime().Handlers.HandlerFor<OrderFact6907>();
        var source = _host.GetRuntime().Handlers.ChainFor<OrderFact6907>().ShouldNotBeNull().SourceCode
            .ShouldNotBeNull();
        _output.WriteLine(source);
        return source;
    }

    [Fact]
    public void the_cascading_messages_are_enqueued_before_the_stop_and_the_from_method_still_waits_for_it()
    {
        var source = sourceCode();

        var validate = source.IndexOf(".Validate(", StringComparison.Ordinal);
        var enqueue = source.IndexOf("EnqueueCascadingAsync(outgoingMessages", validate, StringComparison.Ordinal);
        var stop = source.IndexOf("HandlerContinuation.Stop", validate, StringComparison.Ordinal);
        var resolve = source.IndexOf(".ResolveOrderId(", StringComparison.Ordinal);

        validate.ShouldBeGreaterThan(-1);
        enqueue.ShouldBeGreaterThan(validate);
        stop.ShouldBeGreaterThan(enqueue);
        resolve.ShouldBeGreaterThan(stop);
    }

    [Fact]
    public async Task the_messages_returned_beside_the_stop_are_sent()
    {
        var reference = "missing-" + Guid.NewGuid().ToString("N")[..8];

        var session = await _host.TrackActivity()
            .WaitForMessageToBeReceivedAt<FollowUp6907>(_host)
            .SendMessageAndWaitAsync(new OrderFact6907(reference));

        session.Executed.SingleMessage<FollowUp6907>().Reference.ShouldBe(reference);
    }
}

public record OrderFact6907(string Reference);

public record FollowUp6907(string Reference);

public record Shipped6907;

public record FoundOrder6907(Guid Id);

public class Order6907
{
    public Guid Id { get; set; }

    public void Apply(Shipped6907 _)
    {
    }
}

public class OrderIndex6907
{
    public string Id { get; set; } = "";
    public Guid OrderId { get; set; }
}

public static class OrderFactHandler6907
{
    public static Task<OrderIndex6907?> LoadAsync(OrderFact6907 fact, IQuerySession session, CancellationToken ct)
        => session.LoadAsync<OrderIndex6907>(fact.Reference, ct);

    // No order for the reference: stop, but tell someone
    public static (HandlerContinuation, OutgoingMessages, FoundOrder6907?) Validate(OrderFact6907 fact,
        OrderIndex6907? index)
        => index is null
            ? (HandlerContinuation.Stop, [new FollowUp6907(fact.Reference)], null)
            : (HandlerContinuation.Continue, [], new FoundOrder6907(index.OrderId));

    public static Guid ResolveOrderId(FoundOrder6907 order) => order.Id;

    public static Wolverine.Marten.Events Handle(OrderFact6907 fact,
        [WriteAggregate(FromMethod = nameof(ResolveOrderId), Required = false)] Order6907 order)
        => [new Shipped6907()];
}

public static class FollowUpHandler6907
{
    public static void Handle(FollowUp6907 message)
    {
    }
}
