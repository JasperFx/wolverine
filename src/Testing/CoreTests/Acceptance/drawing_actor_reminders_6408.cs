using JasperFx.Core;
using JasperFx.Descriptors;
using Wolverine.Configuration.Capabilities;
using Xunit;

namespace CoreTests.Acceptance;

// GH-6408. An actor's reminders declared with [ActorReminder] are in its descriptor (SagaDescriptor.Actor), so saga-flow
// draws each one as a scheduled message: a hexagon saying how often it repeats, scheduled by the methods that start the
// actor. Drawn from a descriptor alone, as CritterWatch receives it; the end-to-end test with a started actor host is
// ActorTests' drawing_actor_reminders_6408
public class drawing_actor_reminders_6408
{
    private static TypeDescriptor type(string name) => new(name, $"Meters.{name}", "Meters");

    private static SagaMethodDescriptor method(string name, SagaRole role) => new(name, role, [], [], []);

    [Fact]
    public void a_reminder_on_an_interval_and_one_on_a_cron_schedule()
    {
        var saga = new SagaDescriptor(type("MeterActor"))
        {
            Messages =
            [
                new SagaMessageRole(type("OpenMeter"), SagaRole.Start, "Id", []) { Methods = [method("Start", SagaRole.Start)] },
                new SagaMessageRole(type("ReadMeter"), SagaRole.Orchestrate, "Id", []) { Methods = [method("Handle", SagaRole.Orchestrate)] },
                new SagaMessageRole(type("BillMeter"), SagaRole.Orchestrate, "Id", []) { Methods = [method("Handle", SagaRole.Orchestrate)] }
            ],
            Actor = new ActorDescriptor
            {
                Alias = "meter",
                Reminders =
                [
                    new ActorReminderDescriptor { Name = "billing", MessageType = type("BillMeter"), Cron = "0 2 * * *" },
                    new ActorReminderDescriptor { Name = "reading", MessageType = type("ReadMeter"), Interval = 90.Seconds() }
                ]
            }
        };

        SagaFlowDiagram.ToMermaid(saga).ShouldBe(MeterActorFlow);
    }

    [Fact]
    public void an_actor_with_no_starting_method_schedules_its_reminders_from_the_actor_itself()
    {
        var saga = new SagaDescriptor(type("PingActor"))
        {
            Messages =
            [
                new SagaMessageRole(type("Ping"), SagaRole.Orchestrate, "Id", []) { Methods = [method("Handle", SagaRole.Orchestrate)] }
            ],
            Actor = new ActorDescriptor
            {
                Alias = "ping",
                Reminders = [new ActorReminderDescriptor { Name = "ping", MessageType = type("Ping"), Interval = 2.Hours() }]
            }
        };

        var mermaid = SagaFlowDiagram.ToMermaid(saga);
        mermaid.ShouldContain("msg_Ping{{\"Ping<br/>reminder ping, every 2 hours\"}}");
        mermaid.ShouldContain("subgraph saga_PingActor[\"PingActor\"]");
        mermaid.ShouldContain("saga_PingActor -.->|\"schedules\"| msg_Ping");
    }

    // GH-6948
    [Fact]
    public void a_declared_reminders_policy_is_drawn_after_its_schedule()
    {
        var saga = new SagaDescriptor(type("BeaconActor"))
        {
            Messages =
            [
                new SagaMessageRole(type("PingBeacon"), SagaRole.Orchestrate, "Id", []) { Methods = [method("Handle", SagaRole.Orchestrate)] }
            ],
            Actor = new ActorDescriptor
            {
                Alias = "beacon",
                Reminders =
                [
                    new ActorReminderDescriptor
                    {
                        Name = "ping", MessageType = type("PingBeacon"), Interval = 5.Minutes(),
                        Policy = "skips missed occurrences"
                    }
                ]
            }
        };

        SagaFlowDiagram.ToMermaid(saga)
            .ShouldContain("msg_PingBeacon{{\"PingBeacon<br/>reminder ping, every 5 minutes, skips missed occurrences\"}}");
    }

    [Fact]
    public void an_actor_with_no_declared_reminders_still_says_reminders_in_a_handler_are_not_shown()
    {
        var saga = new SagaDescriptor(type("QuietActor"))
        {
            Messages =
            [
                new SagaMessageRole(type("Hush"), SagaRole.Start, "Id", []) { Methods = [method("Start", SagaRole.Start)] }
            ],
            Actor = new ActorDescriptor { Alias = "quiet" }
        };

        var mermaid = SagaFlowDiagram.ToMermaid(saga);
        mermaid.ShouldContain("Reminders a method schedules with ScheduleReminder() are shown only when it declares them with [Schedules]");
        mermaid.ShouldNotContain("is scheduled when the actor is created");
        mermaid.ShouldNotContain("|\"schedules\"|");
    }

    [Fact]
    public void a_saga_that_is_not_an_actor_says_nothing_about_reminders()
    {
        var saga = new SagaDescriptor(type("PlainSaga"))
        {
            Messages =
            [
                new SagaMessageRole(type("BeginPlain"), SagaRole.Start, "Id", []) { Methods = [method("Start", SagaRole.Start)] }
            ]
        };

        SagaFlowDiagram.ToMermaid(saga).ShouldNotContain("eminder");
    }

    private const string MeterActorFlow = """
        flowchart TD
            %% The flow of MeterActor, drawn by Wolverine from its saga metadata
            msg_OpenMeter(["OpenMeter"])
            msg_BillMeter{{"BillMeter<br/>reminder billing, cron 0 2 * * *"}}
            msg_ReadMeter{{"ReadMeter<br/>reminder reading, every 1 minute 30 seconds"}}
            subgraph saga_MeterActor["MeterActor"]
                Start_OpenMeter["Start(OpenMeter)"]
                Handle_BillMeter["Handle(BillMeter)"]
                Handle_ReadMeter["Handle(ReadMeter)"]
            end
            msg_OpenMeter --> Start_OpenMeter
            msg_BillMeter --> Handle_BillMeter
            msg_ReadMeter --> Handle_ReadMeter
            Start_OpenMeter -.->|"schedules"| msg_BillMeter
            Start_OpenMeter -.->|"schedules"| msg_ReadMeter
            subgraph legend["Legend"]
                legend_text["Rounded: a message<br/>Hexagon: a message scheduled for later, such as a timeout or a reminder<br/>Rectangle: a method of the saga<br/>Dashed: scheduled, a failure, or a message that finds no saga or a completed one<br/>Messages a method sends through IMessageBus, rather than returns, are shown only when it declares them with [Sends] or [Schedules]<br/>A reminder declared with [ActorReminder] is scheduled when the actor is created<br/>Reminders a method schedules with ScheduleReminder() are shown only when it declares them with [Schedules]"]
            end
            classDef message fill:#e8f1fb,stroke:#3b78c2,color:#10243e
            classDef timeout fill:#fff4dd,stroke:#c98a00,color:#3d2a00
            classDef event fill:#ffe2c6,stroke:#d9731a,color:#3d1f00
            classDef method fill:#f4f4f4,stroke:#6b6b6b,color:#1c1c1c
            classDef compensate fill:#fde8e8,stroke:#c53030,color:#3d0d0d
            classDef legend fill:#ffffff,stroke:#b0b0b0,color:#333333
            class msg_OpenMeter message
            class msg_BillMeter,msg_ReadMeter timeout
            class Start_OpenMeter,Handle_BillMeter,Handle_ReadMeter method
            class legend_text legend
        """ + "\n";
}
