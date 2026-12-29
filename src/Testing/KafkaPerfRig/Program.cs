using System.Runtime.InteropServices;
using KafkaPerfRig;

var cfg = new RigConfig();
var role = args.FirstOrDefault() ?? Environment.GetEnvironmentVariable("RIG_ROLE") ?? "";

switch (role)
{
    case "wolverine-consumer":
        RigHandlerSettings.HandlerMs = cfg.HandlerMs;
        await WolverineConsumer.RunAsync(cfg);
        break;

    case "wolverine-publisher":
        await WolverinePublisher.RunAsync(cfg);
        break;

    case "native-consumer":
    {
        RigHandlerSettings.HandlerMs = cfg.HandlerMs;
        using var cancellation = new CancellationTokenSource();
        using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
        {
            ctx.Cancel = true;
            cancellation.Cancel();
        });
        using var sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, ctx =>
        {
            ctx.Cancel = true;
            cancellation.Cancel();
        });
        await NativeTwin.RunConsumerAsync(cfg, cancellation.Token);
        break;
    }

    case "native-publisher":
        await NativeTwin.RunPublisherAsync(cfg);
        break;

    case "rabbit-consumer":
        await WolverineRabbit.RunConsumerAsync(cfg);
        break;

    case "rabbit-publisher":
        await WolverineRabbit.RunPublisherAsync(cfg);
        break;

    case "native-rabbit-consumer":
    {
        RigHandlerSettings.HandlerMs = cfg.HandlerMs;
        using var cancellation = new CancellationTokenSource();
        using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
        {
            ctx.Cancel = true;
            cancellation.Cancel();
        });
        using var sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, ctx =>
        {
            ctx.Cancel = true;
            cancellation.Cancel();
        });
        await NativeRabbitTwin.RunConsumerAsync(cfg, cancellation.Token);
        break;
    }

    case "native-rabbit-publisher":
        await NativeRabbitTwin.RunPublisherAsync(cfg);
        break;

    case "nats-consumer":
        await WolverineNats.RunConsumerAsync(cfg);
        break;

    case "nats-publisher":
        await WolverineNats.RunPublisherAsync(cfg);
        break;

    case "redis-consumer":
        await WolverineRedis.RunConsumerAsync(cfg);
        break;

    case "redis-publisher":
        await WolverineRedis.RunPublisherAsync(cfg);
        break;

    case "db-queue-pop":
        await DbQueuePopLane.RunAsync(cfg);
        break;

    case "inbox-mark":
        await InboxMarkLane.RunAsync(cfg);
        break;

    case "outbox-store":
        await OutboxStoreLane.RunAsync(cfg);
        break;

    case "inproc":
        await InProcLane.RunAsync(cfg);
        break;

    case "local-queue":
        await WolverineLocalQueue.RunAsync(cfg);
        break;

    // GH-6936: actors, on one node or as a member of a cluster
    case "actor-solo":
        await ActorLane.RunAsync(cfg, solo: true);
        break;

    case "actor-node":
        await ActorLane.RunAsync(cfg, solo: false);
        break;

    // GH-6936, cell 5: a large population of registered actors, then a fresh node
    case "actor-population":
        await ActorPopulationLane.RunAsync(cfg);
        break;

    // GH-6936, cell 6: durable interval reminders (RIG_REMINDER_MODE = none | idle | firing | overdue)
    case "actor-reminders":
        await ActorReminderLane.RunAsync(cfg);
        break;

    case "asb-consumer":
        await WolverineAsb.RunConsumerAsync(cfg);
        break;

    case "asb-publisher":
        await WolverineAsb.RunPublisherAsync(cfg);
        break;

    case "pulsar-consumer":
        await WolverinePulsar.RunConsumerAsync(cfg);
        break;

    case "pulsar-publisher":
        await WolverinePulsar.RunPublisherAsync(cfg);
        break;

    default:
        Console.WriteLine(
            "usage: KafkaPerfRig <wolverine|native|rabbit|native-rabbit|nats|pulsar|redis|asb>-<consumer|publisher>");
        Console.WriteLine("Configuration via RIG_* environment variables; see RigConfig.cs and rig.sh.");
        return 1;
}

return 0;
