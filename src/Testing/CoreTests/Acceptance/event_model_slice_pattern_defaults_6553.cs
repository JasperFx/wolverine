using JasperFx.Events.EventModeling;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.Configuration.EventModeling;
using Wolverine.Persistence.EventSourcing;
using Wolverine.Runtime.Handlers;
using Wolverine.Tracking;
using Wolverine.Transports.Tcp;
using Wolverine.Util;
using Xunit;

namespace CoreTests.Acceptance.EventModel6553;

// GH-6553, from the HotelManagement review. A slice's pattern, first match wins:
//
//   1. A declared pattern always wins: [SlicePattern] on the handler or endpoint, or the pattern a declared Event
//      Model gives the slice. Neither is overridden by inference, and neither raises a hotspot against it.
//   2. An HTTP GET is a Query; POST, PUT, PATCH and DELETE are Commands.
//   3. A message handler is a Command, whoever produces its message and whatever its input is. Automation is only
//      ever declared, never inferred.
//   4. An inbound external system makes the slice a Translation (unless 1 says otherwise).
public class event_model_slice_pattern_defaults_6553
{
    private static HandlerChain chainFor<THandler>(System.Linq.Expressions.Expression<Action<THandler>> expression)
        => HandlerChain.For(expression, new HandlerGraph());

    [Fact]
    public void an_undeclared_message_handler_is_a_command()
    {
        EventModelRoles.ForHandlerChain(chainFor<SettleFolioHandler>(x => SettleFolioHandler.Handle(null!)))
            .Pattern.ShouldBe(SlicePattern.Command);
    }

    [Fact]
    public void a_handler_whose_input_is_an_event_is_still_a_command()
    {
        // the correction on GH-6553: no "input is an event" rule either
        EventModelRoles.ForHandlerChain(chainFor<FolioSettlerHandler>(x => FolioSettlerHandler.Handle(null!)))
            .Pattern.ShouldBe(SlicePattern.Command);
    }

    [Fact]
    public void a_command_another_handler_produces_is_still_a_command()
    {
        var settler = EventModelRoles.ForHandlerChain(chainFor<FolioSettlerHandler>(x => FolioSettlerHandler.Handle(null!)));
        var settle = EventModelRoles.ForHandlerChain(chainFor<SettleFolioHandler>(x => SettleFolioHandler.Handle(null!)));

        var model = WolverineEventModelSource.FinishModel(new EventModelDescriptor("app", [settler, settle]));

        model.Slices.Single(x => x.Name == nameof(SettleFolio)).Pattern.ShouldBe(SlicePattern.Command);
    }

    [Fact]
    public void a_declared_automation_on_the_handler_wins()
    {
        EventModelRoles.ForHandlerChain(chainFor<DeclaredAutomationHandler>(x => DeclaredAutomationHandler.Handle(null!)))
            .Pattern.ShouldBe(SlicePattern.Automation);
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    public void a_writing_verb_is_a_command(string verb)
    {
        var chain = chainFor<SettleFolioHandler>(x => SettleFolioHandler.Handle(null!));

        EventModelRoles.Describe(chain, new EventModelSliceSeed($"{verb} /folios", TriggerKind.Http, null, null,
                typeof(SettleFolioHandler)))
            .Pattern.ShouldBe(SlicePattern.Command);
    }

    [Fact]
    public void a_get_is_a_query_by_its_verb_even_when_it_writes()
    {
        // SettleFolioHandler cascades a message, which used to make a GET a Command
        var chain = chainFor<SettleFolioHandler>(x => SettleFolioHandler.Handle(null!));

        EventModelRoles.Describe(chain, new EventModelSliceSeed("GET /folios", TriggerKind.Http, null, null,
                typeof(SettleFolioHandler)) { IsQuery = true })
            .Pattern.ShouldBe(SlicePattern.Query);
    }

    [Fact]
    public void a_declaration_wins_over_the_verb()
    {
        var chain = chainFor<DeclaredAutomationHandler>(x => DeclaredAutomationHandler.Handle(null!));

        EventModelRoles.Describe(chain, new EventModelSliceSeed("GET /folios/sweep", TriggerKind.Http, null, null,
                typeof(DeclaredAutomationHandler)) { IsQuery = true })
            .Pattern.ShouldBe(SlicePattern.Automation);
    }

    [Fact]
    public async Task an_inbound_external_system_makes_a_translation_unless_the_handler_declares_otherwise()
    {
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType<SettleFolioHandler>()
                    .IncludeType<DeclaredAutomationHandler>();

                ((ListenerConfiguration)opts.ListenAtPort(PortFinder.GetAvailablePort()))
                    .DefaultIncomingMessage<SettleFolio>()
                    .ExternalSystem("Night Audit");

                ((ListenerConfiguration)opts.ListenAtPort(PortFinder.GetAvailablePort()))
                    .DefaultIncomingMessage<SweepFolios>()
                    .ExternalSystem("Night Audit");
            })
            .StartAsync(TestContext.Current.CancellationToken);

        var model = WolverineEventModelSource.Describe(host.GetRuntime());

        model.Slices.Single(x => x.Name == nameof(SettleFolio)).Pattern.ShouldBe(SlicePattern.Translation);

        // a declared pattern always wins, and the external system is still on the slice
        var declared = model.Slices.Single(x => x.Name == nameof(SweepFolios));
        declared.Pattern.ShouldBe(SlicePattern.Automation);
        declared.ExternalSystems.ShouldHaveSingleItem().Name.ShouldBe("Night Audit");
    }

    [Fact]
    public async Task a_declared_command_produced_by_another_handler_raises_no_hotspot_and_needs_no_attribute()
    {
        // The HotelManagement shape: the board declares Settle Folio a Command triggered by a message handler, and the
        // Folio Settler handler produces it. Before GH-6553 the code promoted it to Automation and the slice needed
        // [SlicePattern(SlicePattern.Command)] to silence the disagreement.
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "Hotel";
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType<FolioSettlerHandler>()
                    .IncludeType<SettleFolioHandler>();
                opts.Services.AddEventModel("Hotel", m =>
                    m.Command<SettleFolio>().TriggeredBy("The Folio Settler", TriggerKind.MessageHandler));
            })
            .StartAsync(TestContext.Current.CancellationToken);

        var model = (await WolverineEventModelExport.AssembleSetAsync(host.Services,
            token: TestContext.Current.CancellationToken)).Models.Single();

        var slice = model.Slices.Single(x => x.CommandType?.Name == nameof(SettleFolio));
        slice.Pattern.ShouldBe(SlicePattern.Command);
        slice.Hotspots.ShouldNotContain(x => x.Origin == HotspotOrigin.SourceDisagreement);
    }

    [Fact]
    public async Task a_pattern_the_declared_model_gives_a_slice_wins_over_the_derived_command()
    {
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "Hotel";
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType<FolioSettlerHandler>()
                    .IncludeType<SettleFolioHandler>();
                opts.Services.AddEventModel("Hotel", m =>
                    m.Automation("Folio Settler").On<FolioCheckedOut>());
            })
            .StartAsync(TestContext.Current.CancellationToken);

        var model = (await WolverineEventModelExport.AssembleSetAsync(host.Services,
            token: TestContext.Current.CancellationToken)).Models.Single();

        var slice = model.Slices.Single(x => x.Name == "Folio Settler");
        slice.HandlerType!.Name.ShouldBe(nameof(FolioSettlerHandler));
        slice.Pattern.ShouldBe(SlicePattern.Automation);
        slice.Hotspots.ShouldNotContain(x => x.Origin == HotspotOrigin.SourceDisagreement);

        // and the slice the board says nothing about is the derived Command
        model.Slices.Single(x => x.CommandType?.Name == nameof(SettleFolio)).Pattern.ShouldBe(SlicePattern.Command);
    }
}

#region sample types for GH-6553

public record FolioCheckedOut(Guid BookingId);

public record SettleFolio(Guid BookingId);

public record FolioSettled(Guid BookingId);

public record SweepFolios;

public class FolioSettlerHandler
{
    public static SettleFolio Handle(FolioCheckedOut e) => new(e.BookingId);
}

public class SettleFolioHandler
{
    public static FolioSettled Handle(SettleFolio command) => new(command.BookingId);
}

public class DeclaredAutomationHandler
{
    [SlicePattern(SlicePattern.Automation)]
    public static SettleFolio Handle(SweepFolios command) => new(Guid.NewGuid());
}

#endregion
