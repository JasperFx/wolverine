// GH-6209. Builds a Wolverine message store with the PUBLISHED Wolverine 6.x packages and leaves rows in it, so the
// 7.0 upgrade tests (../MessageStoreUpgradeTests) start from what a 6.x user really has.
//
//   Wolverine6StoreSeeder seed    <store> <connection string> <schema> --outbound-port <port> [--due-in <seconds>] [--inbox-partitioning]
//   Wolverine6StoreSeeder restart <store> <connection string> <schema> --outbound-port <port> [--auto-create none]
//
// <store> is postgresql, sqlserver, mysql, oracle, sqlite or marten. The last line of the output is
// "SEEDER-RESULT {json}", the ids of what was written.

using System.Text.Json;
using JasperFx;
using Marten;
using MessageStoreUpgrade;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine;
using Wolverine.Marten;
using Wolverine.MySql;
using Wolverine.Oracle;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Durability.ScheduledMessageManagement;
using Wolverine.Postgresql;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;
using Wolverine.Sqlite;
using Wolverine.Transports.Tcp;
using Wolverine.SqlServer;

if (args.Length < 4)
{
    Console.Error.WriteLine("Usage: Wolverine6StoreSeeder seed|restart <store> <connection string> <schema> [options]");
    return 2;
}

var command = args[0];
var store = args[1];
var connectionString = args[2];
var schema = args[3];
var options = args.Skip(4).ToArray();

string? option(string name)
{
    var index = Array.IndexOf(options, name);
    return index >= 0 && index < options.Length - 1 ? options[index + 1] : null;
}

var outboundPort = int.Parse(option("--outbound-port") ?? throw new ArgumentException("--outbound-port is required"));
var dueIn = TimeSpan.FromSeconds(int.Parse(option("--due-in") ?? "5"));
var partitioned = options.Contains("--inbox-partitioning");
var autoCreateNone = option("--auto-create") == "none";

if (command == "seed")
{
    // First a 6.x node as an application runs it, which creates the store and registers itself on startup
    using var application = await buildHost(durabilityAgent: true);
    await application.StopAsync();
}

// For "seed", a second host writes the rows with its durability agent off, so no 6.x agent recovers the unowned
// incoming and outgoing rows below before the 7.0 tests get to them
using var host = await buildHost(durabilityAgent: command != "seed");

Task<IHost> buildHost(bool durabilityAgent) => Host.CreateDefaultBuilder()
    .ConfigureLogging(x =>
    {
        x.ClearProviders();
        x.AddSimpleConsole();
        x.SetMinimumLevel(LogLevel.Warning);
    })
    .UseWolverine(opts =>
    {
        opts.ServiceName = "UpgradeSeeder";
        opts.Discovery.DisableConventionalDiscovery();

        // Generate handler code at runtime, as 6.x does by default. Stated explicitly so the repository's
        // "every sample says how it runs its generated code" check (GH-5703) knows this process never needs
        // pre-built types
        opts.CodeGeneration.TypeLoadMode = JasperFx.CodeGeneration.TypeLoadMode.Dynamic;

        // No 6.x node may run what the 7.0 tests are going to look for, so the scheduled message poller never
        // gets to run while this process is up
        opts.Durability.ScheduledJobFirstExecution = TimeSpan.FromHours(1);
        opts.Durability.DurabilityAgentEnabled = durabilityAgent;

        if (partitioned) opts.Durability.EnableInboxPartitioning = true;
        if (autoCreateNone) opts.AutoBuildMessageStorageOnStartup = AutoCreate.None;

        opts.PublishMessage<UpgradeReminder>().ToLocalQueue(UpgradeNames.LocalQueue);
        opts.PublishMessage<UpgradeNotice>().ToLocalQueue(UpgradeNames.LocalQueue);
        opts.LocalQueue(UpgradeNames.LocalQueue).UseDurableInbox();

        opts.PublishMessage<UpgradeOutbound>().ToPort(outboundPort).UseDurableOutbox();

        switch (store)
        {
            case "postgresql":
                opts.PersistMessagesWithPostgresql(connectionString, schema);
                break;
            case "sqlserver":
                opts.PersistMessagesWithSqlServer(connectionString, schema);
                break;
            case "mysql":
                opts.PersistMessagesWithMySql(connectionString, schema);
                break;
            case "oracle":
                opts.PersistMessagesWithOracle(connectionString, schema);

                // 6.x's Oracle store has no control queue unless it is turned on, so a 6.x Oracle application without
                // a broker runs in Solo mode: Balanced fails at startup with "ControlEndpoint cannot be null"
                opts.Durability.Mode = DurabilityMode.Solo;
                break;
            case "sqlite":
                opts.PersistMessagesWithSqlite(connectionString);
                break;
            case "marten":
                opts.Services.AddMarten(m =>
                    {
                        m.Connection(connectionString);
                        m.DatabaseSchemaName = schema;
                    })
                    .IntegrateWithWolverine(x => x.MessageStorageSchemaName = schema);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(store), store, "Unknown store");
        }
    }).StartAsync();

var runtime = host.Services.GetRequiredService<IWolverineRuntime>();
var storage = runtime.Storage;
var bus = host.Services.GetRequiredService<IMessageBus>();
var result = new Dictionary<string, object>();

async Task<Guid[]> scheduledIds()
{
    var results = await storage.ScheduledMessages.QueryAsync(new ScheduledMessageQuery { PageSize = 10_000 },
        CancellationToken.None);
    return results.Messages.Select(x => x.Id).ToArray();
}

// What one action added to the scheduled messages, by envelope id
async Task<Guid[]> captureScheduled(Func<Task> action)
{
    var before = await scheduledIds();
    await action();
    return (await scheduledIds()).Except(before).ToArray();
}

Envelope routed(object message, DeliveryOptions? delivery = null)
{
    var envelope = runtime.RoutingFor(message.GetType()).RouteForPublish(message, delivery).Single();

    // Serializes the message into the envelope's body while the serializer is at hand
    _ = envelope.Data;
    return envelope;
}

var far = DateTimeOffset.UtcNow.AddDays(2);

if (command == "seed")
{

    // Scheduled through the bus for the durable local queue, as an application does. The GroupId goes into the
    // envelope body only: 6.x has no group_id column
    result["scheduledGrouped"] = await captureScheduled(async () =>
    {
        await bus.ScheduleAsync(new UpgradeReminder("grouped-1"), far, new DeliveryOptions { GroupId = UpgradeNames.SixGroup });
        await bus.ScheduleAsync(new UpgradeReminder("grouped-2"), far.AddHours(1), new DeliveryOptions { GroupId = UpgradeNames.SixGroup });
    });

    result["scheduledUngrouped"] = await captureScheduled(async () =>
    {
        await bus.ScheduleAsync(new UpgradeReminder("ungrouped-1"), far.AddHours(2));
    });

    result["scheduledNotices"] = await captureScheduled(async () =>
    {
        await bus.ScheduleAsync(new UpgradeNotice("notice-1"), far.AddDays(1), new DeliveryOptions { GroupId = UpgradeNames.SixGroup });
    });

    // Comes due shortly after this process exits, for 7.0's scheduled message poller to run
    result["scheduledDue"] = await captureScheduled(async () =>
    {
        await bus.ScheduleAsync(new UpgradeReminder("due-1"), DateTimeOffset.UtcNow.Add(dueIn));
    });

    // The TCP endpoint has no native scheduling, so 6.x keeps a wrapper envelope with a random id in the inbox
    result["scheduledWrapped"] = await captureScheduled(async () =>
    {
        await bus.ScheduleAsync(new UpgradeOutbound("wrapped-1"), far.AddHours(3), new DeliveryOptions { GroupId = UpgradeNames.SixGroup });
    });

    // Incoming rows nobody owns, as a 6.x node leaves them when it shuts down before handling them
    var incoming = new[] { routed(new UpgradeReminder("incoming-1")), routed(new UpgradeReminder("incoming-2")) };
    foreach (var envelope in incoming)
    {
        envelope.Status = EnvelopeStatus.Incoming;
        envelope.OwnerId = 0;
        await storage.Inbox.StoreIncomingAsync(envelope);
    }

    result["incoming"] = incoming.Select(x => x.Id).ToArray();

    // Outgoing rows nobody owns, for the TCP endpoint the 7.0 test listens on
    var outgoing = new[] { routed(new UpgradeOutbound("outgoing-1")), routed(new UpgradeOutbound("outgoing-2")) };
    foreach (var envelope in outgoing)
    {
        await storage.Outbox.StoreOutgoingAsync(envelope, 0);
    }

    result["outgoing"] = outgoing.Select(x => x.Id).ToArray();

    var deadLetter = routed(new UpgradeReminder("dead-1"));
    await storage.Inbox.MoveToDeadLetterStorageAsync(deadLetter, new InvalidOperationException("Failed under 6.x"));
    result["deadLetters"] = new[] { deadLetter.Id };

    // A 6.x node that is still registered, and its history
    var node = WolverineNode.For(runtime.Options);
    node.NodeId = Guid.NewGuid();
    node.Description = "6.x node";
    node.Started = DateTimeOffset.UtcNow;
    var nodeNumber = await storage.Nodes.PersistAsync(node, CancellationToken.None);
    await storage.Nodes.LogRecordsAsync(new NodeRecord
    {
        NodeNumber = nodeNumber, RecordType = NodeRecordType.NodeStarted, Description = "6.x node started"
    });

    result["nodeId"] = node.NodeId;
    result["nodeNumber"] = nodeNumber;
}
else if (command == "restart")
{
    // A 6.x node that starts (and migrates, unless told not to) after 7.0 has upgraded the store, and keeps working
    result["scheduledGrouped"] = await captureScheduled(async () =>
    {
        await bus.ScheduleAsync(new UpgradeReminder("restart-1"), far, new DeliveryOptions { GroupId = UpgradeNames.SixGroup });
    });
}
else
{
    throw new ArgumentOutOfRangeException(nameof(command), command, "Unknown command");
}

result["version"] = typeof(IMessageBus).Assembly.GetName().Version!.ToString();

await host.StopAsync();

Console.WriteLine("SEEDER-RESULT " + JsonSerializer.Serialize(result));
return 0;
