using JasperFx.Core;
using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.Configuration.EventModeling;
using Wolverine.Tracking;
using Xunit;

namespace CoreTests.Acceptance.EventSourcedSagaEmits7025;

// GH-7025. Whatever a handler of an event-sourced saga (or an EventSourcedActor, which is one) returns is appended to the
// saga's own stream, unless it is a message Wolverine sends itself: OutgoingMessages, a DeliveryMessage<T>, a
// TimeoutMessage. The Event Model read those returned events as published messages too, because nothing on the chain
// said it was event sourced, and then asked how each should be delivered
public class event_model_event_sourced_saga_emits_7025 : IAsyncLifetime
{
    private IHost _host = null!;
    private EventModelDescriptor _model = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "Kennels";
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType<Kennel>()
                    .IncludeType<Grooming>();
            }).StartAsync();

        _model = WolverineEventModelSource.Describe(_host.GetRuntime());
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private EventModelSliceDescriptor sliceFor<T>() => _model.Slices.Single(x => x.CommandType?.Name == typeof(T).Name);

    private static string[] names(IEnumerable<TypeDescriptor> types) => types.Select(x => x.Name).OrderBy(x => x).ToArray();

    [Fact]
    public void the_event_a_handler_returns_is_emitted_and_not_published()
    {
        var slice = sliceFor<CheckInDog>();

        names(slice.EmittedEvents).ShouldBe([nameof(DogCheckedIn)]);
        slice.PublishedMessages.ShouldBeEmpty();
    }

    [Fact]
    public void the_events_start_returns_are_emitted()
    {
        var slice = sliceFor<OpenKennel>();

        names(slice.EmittedEvents).ShouldBe([nameof(KennelOpened)]);
        slice.PublishedMessages.ShouldBeEmpty();
    }

    [Fact]
    public void a_typed_collection_of_events_is_emitted_and_what_not_found_returns_is_sent()
    {
        var slice = sliceFor<CloseKennel>();

        names(slice.EmittedEvents).ShouldBe([nameof(DogCheckedOut)]);

        // NotFound has no stream to append to: Wolverine sends what it returns
        names(slice.PublishedMessages).ShouldBe([nameof(KennelMissing)]);
    }

    [Fact]
    public void a_message_wolverine_sends_itself_is_still_published()
    {
        var slice = sliceFor<CheckOutDog>();

        names(slice.EmittedEvents).ShouldBe([nameof(DogCheckedOut)]);
        names(slice.PublishedMessages).ShouldBe([nameof(KennelReminder), nameof(NotifyOwner)]);
    }

    [Fact]
    public void a_document_saga_still_publishes_what_it_returns()
    {
        // Not event sourced: a returned message cascades, as before
        var slice = sliceFor<BookGrooming>();

        slice.EmittedEvents.ShouldBeEmpty();
        names(slice.PublishedMessages).ShouldBe([nameof(NotifyOwner)]);
    }
}

public record OpenKennel(Guid KennelId);
public record KennelOpened(Guid KennelId);
public record CheckInDog(Guid KennelId, string Name);
public record DogCheckedIn(string Name);
public record CheckOutDog(Guid KennelId, string Name);
public record DogCheckedOut(string Name);
public record CloseKennel(Guid KennelId);
public record NotifyOwner(string Name);
public record KennelMissing(Guid KennelId);
public record KennelReminder(Guid KennelId) : TimeoutMessage(1.Hours());

public class Kennel : EventSourcedSaga
{
    public Guid Id { get; set; }
    public List<string> Dogs { get; set; } = [];

    public static KennelOpened Start(OpenKennel command) => new(command.KennelId);

    public DogCheckedIn Handle(CheckInDog command) => new(command.Name);

    public (DogCheckedOut, DeliveryMessage<NotifyOwner>, KennelReminder) Handle(CheckOutDog command)
        => (new DogCheckedOut(command.Name), new NotifyOwner(command.Name).WithDeliveryOptions(new DeliveryOptions()),
            new KennelReminder(Id));

    public IEnumerable<DogCheckedOut> Handle(CloseKennel command) => Dogs.Select(x => new DogCheckedOut(x));

    public static KennelMissing NotFound(CloseKennel command) => new(command.KennelId);

    public void Handle(KennelReminder reminder)
    {
    }

    public void Apply(KennelOpened e) => Id = e.KennelId;
    public void Apply(DogCheckedIn e) => Dogs.Add(e.Name);
    public void Apply(DogCheckedOut e) => Dogs.Remove(e.Name);
}

public record BookGrooming(Guid GroomingId, string Name);

public class Grooming : Saga
{
    public Guid Id { get; set; }

    public static (Grooming, NotifyOwner) Start(BookGrooming command)
        => (new Grooming { Id = command.GroomingId }, new NotifyOwner(command.Name));
}
