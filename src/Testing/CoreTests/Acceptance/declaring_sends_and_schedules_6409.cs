using JasperFx.Events.EventModeling;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine.Attributes;
using Wolverine.Configuration.Capabilities;
using Wolverine.Configuration.EventModeling;
using Wolverine.Runtime.Handlers;
using Wolverine.Tracking;
using Xunit;

namespace CoreTests.Acceptance.SendsAndSchedules6409;

// An expression tree names the async handler method without calling it
#pragma warning disable CS4014

// GH-6409. A message a method sends or schedules through IMessageBus is in the method body, which Wolverine never reads,
// so [Sends] and [Schedules] declare it. Diagnostic only: saga-flow draws them, SagaMethodDescriptor carries them for
// CritterWatch, and the derived Event Model reads them the way it reads [Emits]
public class declaring_sends_and_schedules_6409 : IAsyncLifetime
{
    private IHost _host = null!;
    private ServiceCapabilities _capabilities = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "sends-schedules-6409";
                opts.Services.AddResourceSetupOnStartup();
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType<KitchenTicket>()
                    .IncludeType<PayInvoiceHandler>()
                    .IncludeType<InvoiceFollowUpHandler>()
                    .IncludeType<AuditInvoiceHandler>();
            }).StartAsync();

        _capabilities = await ServiceCapabilities.ReadFrom(_host.GetRuntime(), null, CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private SagaDescriptor ticket() =>
        _capabilities.Sagas.Single(x => x.StateType.FullName == typeof(KitchenTicket).FullName);

    private SagaMethodDescriptor methodFor<T>() =>
        ticket().Messages.Single(x => x.MessageType.FullName == typeof(T).FullName).Methods.Single();

    private static HandlerChain chainFor<THandler>(System.Linq.Expressions.Expression<Action<THandler>> expression)
        => HandlerChain.For(expression, new HandlerGraph());

    [Fact]
    public void the_saga_method_descriptor_carries_what_a_method_declares()
    {
        methodFor<CookKitchenTicket>().Messages.Select(x => x.Name).ShouldBe([nameof(KitchenTicketCooked)]);
        methodFor<CookKitchenTicket>().Scheduled.ShouldBeEmpty();

        methodFor<FireKitchenTicket>().Scheduled.Select(x => x.Name).ShouldBe([nameof(KitchenTicketOverdue)]);
        methodFor<FireKitchenTicket>().Messages.ShouldBeEmpty();

        // Not an actor reminder
        methodFor<FireKitchenTicket>().Reminders.ShouldBeEmpty();
    }

    [Fact]
    public void saga_flow_draws_a_declared_send_and_a_declared_schedule()
    {
        SagaFlowDiagram.ToMermaid(ticket()).ShouldBe(KitchenTicketFlow);
    }

    [Fact]
    public void a_declared_send_is_a_published_message_of_the_slice()
    {
        var slice = EventModelRoles.ForHandlerChain(chainFor<PayInvoiceHandler>(x => PayInvoiceHandler.Handle(null!, null!)));

        slice.PublishedMessages.Select(x => x.Name).ShouldBe([nameof(InvoiceReceiptRequested), nameof(InvoiceFollowUp)]);
    }

    [Fact]
    public void a_declared_schedule_is_remembered_as_scheduled()
    {
        var chain = chainFor<PayInvoiceHandler>(x => PayInvoiceHandler.Handle(null!, null!));

        EventModelRoles.ScheduledMessagesOf(chain,
                new EventModelSliceSeed(nameof(PayInvoice), TriggerKind.MessageHandler, null, typeof(PayInvoice), typeof(PayInvoiceHandler)))
            .ShouldBe([typeof(InvoiceFollowUp)]);
    }

    [Fact]
    public void a_declaration_on_the_handler_type_is_additive_to_the_signature()
    {
        var slice = EventModelRoles.ForHandlerChain(chainFor<AuditInvoiceHandler>(x => AuditInvoiceHandler.Handle(null!)));

        // The declaration is read off the handler first, then the signature's own typed return
        slice.PublishedMessages.Select(x => x.Name).ShouldBe([nameof(InvoiceAudited), nameof(InvoiceAuditLogged)]);
    }

    [Fact]
    public void describe_event_model_says_the_scheduled_slice_is_scheduled_by_the_declaring_one()
    {
        var model = WolverineEventModelSource.Describe(_host.Services.GetRequiredService<WolverineOptions>(), null,
            Array.Empty<DomainAssignmentDescriptor>(), EventModelDerivation.Default);

        model.Slices.Single(x => x.Name == nameof(InvoiceFollowUp)).Schedule
            .ShouldBe(ScheduleDescriptor.Named($"scheduled by {nameof(PayInvoice)}"));
        model.Slices.Single(x => x.Name == nameof(PayInvoice)).PublishedMessages.Select(x => x.Name)
            .ShouldBe([nameof(InvoiceReceiptRequested), nameof(InvoiceFollowUp)]);

        // GH-6553: a declared message is no longer evidence of an Automation; only a declared pattern is
        model.Slices.Single(x => x.Name == nameof(InvoiceFollowUp)).Pattern.ShouldBe(SlicePattern.Command);
    }

    private const string KitchenTicketFlow = """
        flowchart TD
            %% The flow of KitchenTicket, drawn by Wolverine from its saga metadata
            msg_OpenKitchenTicket(["OpenKitchenTicket"])
            msg_CookKitchenTicket(["CookKitchenTicket"])
            msg_FireKitchenTicket(["FireKitchenTicket"])
            msg_KitchenTicketOverdue{{"KitchenTicketOverdue"}}
            msg_KitchenTicketCooked(["KitchenTicketCooked"])
            subgraph saga_KitchenTicket["KitchenTicket"]
                Start_OpenKitchenTicket["Start(OpenKitchenTicket)"]
                Handle_CookKitchenTicket["Handle(CookKitchenTicket)"]
                Handle_FireKitchenTicket["Handle(FireKitchenTicket)"]
                Handle_KitchenTicketOverdue["Handle(KitchenTicketOverdue)"]
            end
            msg_OpenKitchenTicket --> Start_OpenKitchenTicket
            msg_CookKitchenTicket --> Handle_CookKitchenTicket
            Handle_CookKitchenTicket --> msg_KitchenTicketCooked
            msg_FireKitchenTicket --> Handle_FireKitchenTicket
            Handle_FireKitchenTicket -.->|"schedules"| msg_KitchenTicketOverdue
            msg_KitchenTicketOverdue --> Handle_KitchenTicketOverdue
            subgraph legend["Legend"]
                legend_text["Rounded: a message<br/>Hexagon: a message scheduled for later, such as a timeout<br/>Rectangle: a method of the saga<br/>Dashed: scheduled, a failure, or a message that finds no saga or a completed one<br/>Messages a method sends through IMessageBus, rather than returns, are shown only when it declares them with [Sends] or [Schedules]"]
            end
            classDef message fill:#e8f1fb,stroke:#3b78c2,color:#10243e
            classDef timeout fill:#fff4dd,stroke:#c98a00,color:#3d2a00
            classDef event fill:#ffe2c6,stroke:#d9731a,color:#3d1f00
            classDef method fill:#f4f4f4,stroke:#6b6b6b,color:#1c1c1c
            classDef compensate fill:#fde8e8,stroke:#c53030,color:#3d0d0d
            classDef legend fill:#ffffff,stroke:#b0b0b0,color:#333333
            class msg_OpenKitchenTicket,msg_CookKitchenTicket,msg_FireKitchenTicket,msg_KitchenTicketCooked message
            class msg_KitchenTicketOverdue timeout
            class Start_OpenKitchenTicket,Handle_CookKitchenTicket,Handle_FireKitchenTicket,Handle_KitchenTicketOverdue method
            class legend_text legend
        """ + "\n";
}

#region sample_declaring_sends_and_schedules

public class KitchenTicket : Saga
{
    public Guid Id { get; set; }

    public static KitchenTicket Start(OpenKitchenTicket command) => new() { Id = command.KitchenTicketId };

    // Sent through the bus rather than returned, so the signature can't say it
    [Sends(typeof(KitchenTicketCooked))]
    public async Task Handle(CookKitchenTicket command, IMessageBus bus)
        => await bus.PublishAsync(new KitchenTicketCooked(Id));

    [Schedules(typeof(KitchenTicketOverdue))]
    public async Task Handle(FireKitchenTicket command, IMessageBus bus)
        => await bus.ScheduleAsync(new KitchenTicketOverdue(Id), TimeSpan.FromMinutes(20));

    public void Handle(KitchenTicketOverdue overdue) => MarkCompleted();
}

#endregion

public record OpenKitchenTicket(Guid KitchenTicketId);

public record CookKitchenTicket(Guid KitchenTicketId);

public record FireKitchenTicket(Guid KitchenTicketId);

public record KitchenTicketOverdue(Guid KitchenTicketId);

public record KitchenTicketCooked(Guid KitchenTicketId);

public record PayInvoice(Guid Id);

public record InvoiceReceiptRequested(Guid Id);

public record InvoiceFollowUp(Guid Id);

public record AuditInvoice(Guid Id);

public record InvoiceAudited(Guid Id);

public record InvoiceAuditLogged(Guid Id);

public class PayInvoiceHandler
{
    [Sends(typeof(InvoiceReceiptRequested))]
    [Schedules(typeof(InvoiceFollowUp))]
    public static async Task Handle(PayInvoice command, IMessageBus bus)
    {
        await bus.PublishAsync(new InvoiceReceiptRequested(command.Id));
        await bus.ScheduleAsync(new InvoiceFollowUp(command.Id), TimeSpan.FromDays(7));
    }
}

public class InvoiceFollowUpHandler
{
    public static void Handle(InvoiceFollowUp followUp)
    {
    }
}

[Sends(typeof(InvoiceAudited))]
public class AuditInvoiceHandler
{
    public static InvoiceAuditLogged Handle(AuditInvoice command) => new(command.Id);
}
