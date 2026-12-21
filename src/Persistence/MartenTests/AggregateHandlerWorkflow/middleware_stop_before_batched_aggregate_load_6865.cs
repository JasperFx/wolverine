using IntegrationTests;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Resources;
using Marten;
using Marten.Events;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Marten;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace MartenTests.AggregateHandlerWorkflow;

/// <summary>
///     GH-6865, a message handler. Its middleware resolves which stream the handler writes and stops when it can't;
///     the handler takes the stream with <c>[WriteAggregate]</c> and a <c>FromMethod</c> reading what the middleware
///     returned. The <c>[Deduplicated]</c> claim check and the stream load go out in one batched query, which used to
///     pull the <c>FromMethod</c> call ahead of the middleware's <c>HandlerContinuation.Stop</c> check.
/// </summary>
public class middleware_stop_before_batched_aggregate_load_6865 : IAsyncLifetime
{
    private readonly ITestOutputHelper _output;
    private IHost _host = null!;

    public middleware_stop_before_batched_aggregate_load_6865(ITestOutputHelper output)
    {
        _output = output;
    }

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(ReportGadgetHandler6865));

                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.DeduplicationWindow = 1.Hours();

                opts.Services.AddMarten(m =>
                {
                    m.DisableNpgsqlLogging = true;
                    m.Connection(Servers.PostgresConnectionString);
                    m.DatabaseSchemaName = "middleware_stop_6865";
                }).IntegrateWithWolverine().UseLightweightSessions();

                // Set up, never reset: a reset clears resources other hosts in this test run share
                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync(TestContext.Current.CancellationToken);

        ReportGadgetHandler6865.Handled.Clear();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private string sourceCode()
    {
        _host.GetRuntime().Handlers.HandlerFor<ReportGadget6865>();
        var source = _host.GetRuntime().Handlers.ChainFor<ReportGadget6865>().ShouldNotBeNull().SourceCode
            .ShouldNotBeNull();
        _output.WriteLine(source);
        return source;
    }

    [Fact]
    public void the_stop_is_checked_before_the_stream_id_is_resolved_and_the_batch_still_runs()
    {
        var source = sourceCode();

        var validate = source.IndexOf(".Validate(", StringComparison.Ordinal);
        var stop = source.IndexOf("HandlerContinuation.Stop", validate, StringComparison.Ordinal);
        var streamId = source.IndexOf(".StreamIdOf(", StringComparison.Ordinal);

        validate.ShouldBeGreaterThan(-1);
        stop.ShouldBeGreaterThan(validate);
        streamId.ShouldBeGreaterThan(stop);

        // The claim check and the stream load still go out together
        source.ShouldContain(".CreateBatchQuery()");
    }

    [Fact]
    public async Task a_missing_lookup_stops_the_handler()
    {
        var command = new ReportGadget6865(Guid.NewGuid(), "missing");

        // Throws on the NullReferenceException the stream id resolution used to hit on the stop path
        await _host.SendMessageAndWaitAsync(command,
            new DeliveryOptions { DeduplicationId = Guid.NewGuid().ToString() });

        ReportGadgetHandler6865.Handled.ShouldNotContain(command.Note);
    }

    [Fact]
    public async Task an_existing_lookup_writes_to_the_stream_it_resolves()
    {
        var lookup = new GadgetLookup6865 { Id = Guid.NewGuid(), StreamId = Guid.NewGuid() };
        await using (var session = _host.DocumentStore().LightweightSession())
        {
            session.Store(lookup);
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await _host.SendMessageAndWaitAsync(new ReportGadget6865(lookup.Id, "found"),
            new DeliveryOptions { DeduplicationId = Guid.NewGuid().ToString() });

        ReportGadgetHandler6865.Handled.ShouldContain("found");

        await using var query = _host.DocumentStore().QuerySession();
        var events = await query.Events.FetchStreamAsync(lookup.StreamId,
            token: TestContext.Current.CancellationToken);
        events.Select(x => x.Data).OfType<GadgetReported6865>().Single().Note.ShouldBe("found");
    }
}

public record ReportGadget6865(Guid LookupId, string Note);

public record GadgetReported6865(string Note);

public sealed record ResolvedGadgetStream6865(Guid StreamId);

public class GadgetLookup6865
{
    public Guid Id { get; set; }
    public Guid StreamId { get; set; }
}

public class Gadget6865
{
    public Guid Id { get; set; }
    public int Reports { get; set; }

    public void Apply(GadgetReported6865 _) => Reports++;
}

public static class GadgetLookupMiddleware6865
{
    public static Task<GadgetLookup6865?> LoadAsync(ReportGadget6865 command, IDocumentSession session,
        CancellationToken ct)
        => session.LoadAsync<GadgetLookup6865>(command.LookupId, ct);

    public static (HandlerContinuation, ResolvedGadgetStream6865?) Validate(GadgetLookup6865? lookup)
        => lookup is null
            ? (HandlerContinuation.Stop, null)
            : (HandlerContinuation.Continue, new ResolvedGadgetStream6865(lookup.StreamId));
}

[Middleware(typeof(GadgetLookupMiddleware6865))]
public static class ReportGadgetHandler6865
{
    public static readonly List<string> Handled = [];

    public static Guid StreamIdOf(ResolvedGadgetStream6865 resolved) => resolved.StreamId;

    [Deduplicated]
    public static void Handle(ReportGadget6865 command,
        [WriteAggregate(FromMethod = nameof(StreamIdOf), LoadStyle = Wolverine.Marten.ConcurrencyStyle.Exclusive, Required = false)]
        IEventStream<Gadget6865> stream)
    {
        Handled.Add(command.Note);
        stream.AppendOne(new GadgetReported6865(command.Note));
    }
}
