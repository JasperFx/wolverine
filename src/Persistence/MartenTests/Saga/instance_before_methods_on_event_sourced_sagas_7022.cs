using IntegrationTests;
using JasperFx;
using Marten;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Marten;
using Wolverine.Tracking;
using Wolverine.Runtime;

namespace MartenTests.Saga;

// GH-7022: an instance Validate on an event-sourced saga checks the message against the saga's own state, so it runs
// once the saga is loaded and before its handler. It used to run after the handler and the commit, and on null for a
// message that starts the saga.

public record OpenParcelDelivery(Guid Id);

public record DispatchParcel(Guid Id);

public record ParcelDeliveryOpened(Guid Id);

public record ParcelDispatched;

#region sample_instance_validate_on_an_event_sourced_saga

[WolverineIgnore]
public class ParcelDelivery : EventSourcedSaga
{
    public Guid Id { get; set; }
    public bool Dispatched { get; set; }

    public static ParcelDeliveryOpened Start(OpenParcelDelivery command) => new(command.Id);

    // Runs once the saga is loaded, before Handle(DispatchParcel), and checks the message against the saga's own
    // state. A Validate method on the saga applies to every message the saga handles, but it is never called for a
    // message that finds no saga, such as the one that starts it
    public HandlerContinuation Validate()
        => Dispatched ? HandlerContinuation.Stop : HandlerContinuation.Continue;

    public ParcelDispatched Handle(DispatchParcel command) => new();

    public void Apply(ParcelDeliveryOpened e) => Id = e.Id;
    public void Apply(ParcelDispatched e) => Dispatched = true;
}

#endregion

public class instance_before_methods_on_event_sourced_sagas_7022 : IAsyncLifetime
{
    private readonly ITestOutputHelper _output;
    private IHost _host = null!;

    public instance_before_methods_on_event_sourced_sagas_7022(ITestOutputHelper output)
    {
        _output = output;
    }

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType<ParcelDelivery>();

                opts.Services.AddMarten(m =>
                {
                    m.Connection(Servers.PostgresConnectionString);
                    m.DatabaseSchemaName = "es_saga_validate";
                    m.AutoCreateSchemaObjects = AutoCreate.All;
                    m.DisableNpgsqlLogging = true;
                }).IntegrateWithWolverine();
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private async Task<string[]> eventsOf(Guid id)
    {
        await using var session = _host.DocumentStore().QuerySession();
        var events = await session.Events.FetchStreamAsync(id, token: TestContext.Current.CancellationToken);
        return events.Select(x => x.Data.GetType().Name).ToArray();
    }

    [Fact]
    public async Task the_message_that_starts_the_saga_does_not_call_validate()
    {
        var id = Guid.NewGuid();

        await _host.InvokeMessageAndWaitAsync(new OpenParcelDelivery(id));

        (await eventsOf(id)).ShouldBe([nameof(ParcelDeliveryOpened)]);
    }

    [Fact]
    public async Task validate_that_continues_lets_the_handler_run()
    {
        var id = Guid.NewGuid();
        await _host.InvokeMessageAndWaitAsync(new OpenParcelDelivery(id));

        await _host.InvokeMessageAndWaitAsync(new DispatchParcel(id));

        (await eventsOf(id)).ShouldBe([nameof(ParcelDeliveryOpened), nameof(ParcelDispatched)]);
    }

    [Fact]
    public async Task validate_that_stops_keeps_the_handler_from_running()
    {
        var id = Guid.NewGuid();
        await _host.InvokeMessageAndWaitAsync(new OpenParcelDelivery(id));
        await _host.InvokeMessageAndWaitAsync(new DispatchParcel(id));

        // The saga's own state says it was dispatched already
        await _host.InvokeMessageAndWaitAsync(new DispatchParcel(id));

        (await eventsOf(id)).ShouldBe([nameof(ParcelDeliveryOpened), nameof(ParcelDispatched)]);
    }

    [Fact]
    public void validate_is_generated_between_the_load_and_the_handler()
    {
        _host.GetRuntime().Handlers.HandlerFor<DispatchParcel>();
        var chain = _host.GetRuntime().Handlers.ChainFor<DispatchParcel>();
        var code = chain!.SourceCode!;
        _output.WriteLine(code);

        var validate = code.IndexOf(".Validate(", StringComparison.Ordinal);
        var handle = code.IndexOf(".Handle(", StringComparison.Ordinal);
        var aggregate = code.IndexOf(".Aggregate;", StringComparison.Ordinal);

        validate.ShouldBeGreaterThan(aggregate);
        validate.ShouldBeLessThan(handle);
    }
}
