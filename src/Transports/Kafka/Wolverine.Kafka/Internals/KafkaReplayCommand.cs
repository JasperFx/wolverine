using System.Globalization;
using JasperFx;
using JasperFx.CommandLine;
using Microsoft.Extensions.Hosting;
using Spectre.Console;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace Wolverine.Kafka.Internals;

public class KafkaReplayInput : NetCoreInput
{
    [Description("The Kafka topic to replay")]
    public string Topic { get; set; } = string.Empty;

    [Description("Start the replay at this absolute offset on every partition")]
    public long? FromOffsetFlag { get; set; }

    [Description("Start at the first record at or after this ISO-8601 timestamp")]
    public string? FromTimestampFlag { get; set; }

    [Description("Stop the replay at this absolute offset (exclusive) on every partition")]
    public long? ToOffsetFlag { get; set; }

    [Description("Stop at the first record at or after this ISO-8601 timestamp")]
    public string? ToTimestampFlag { get; set; }

    [Description("Restrict to these partitions (comma-separated, e.g. 0,1,2)")]
    public string? PartitionsFlag { get; set; }

    [Description("Use this consumer group id verbatim for the replay consumer, for brokers that authorize groups by literal name (omit for a generated id)")]
    public string? GroupIdFlag { get; set; }

    [Description("Target a specific named Kafka broker (omit for the default)")]
    public string? BrokerFlag { get; set; }
}

[Description("Replay a window of a Kafka topic's history back through the Wolverine handler pipeline", Name = "kafka-replay")]
public class KafkaReplayCommand : JasperFxAsyncCommand<KafkaReplayInput>
{
    public KafkaReplayCommand()
    {
        Usage("Replay an entire topic from the beginning").Arguments(x => x.Topic);
        Usage("Replay a window of a topic").Arguments(x => x.Topic);
    }

    public override async Task<bool> Execute(KafkaReplayInput input)
    {
        using var host = input.BuildHost();

        var request = BuildRequest(input);

        AnsiConsole.MarkupLine($"Replaying Kafka topic [blue]{input.Topic}[/]...");
        var result = await ReplayAsync(host, request, input.BrokerFlag);

        AnsiConsole.MarkupLine(
            $"[green]Replayed {result.RecordsReplayed} record(s) across {result.PartitionsReplayed} partition(s).[/]");

        return true;
    }

    /// <summary>
    /// GH-6126. <c>BuildHost()</c> only builds the host, and on a host that never started no handler is compiled
    /// and the transport never connected. So start it, but with every external listener disabled: the command's
    /// process must not join the application's consumer groups or drain its queues. Handlers, local queues and
    /// outgoing senders run as usual, so what a replayed handler cascades is still sent.
    ///
    /// <para>GH-6226. The command runs while the application is up. Under <see cref="DurabilityMode.Solo" /> a start
    /// cleared the node table and released every inbox and outbox row, and the stop released the rows of node 1, the
    /// running application's own number, so the application ran its in-flight messages again. The command's host now
    /// starts without Solo's node agents, scheduled message polling and ownership releases, under a node number of
    /// its own.</para>
    ///
    /// <para>GH-6242. Under <see cref="DurabilityMode.Balanced" /> the command's host joined the running cluster as a
    /// full node: the leader moved agents onto it for as long as the replay ran, exclusive listeners among them, and the
    /// command took the leadership, and started those listeners itself, if the running application went away. The
    /// host now joins as a node with no workloads (<see cref="NodeWorkloads.None" />). It still registers and
    /// heartbeats, unlike the Solo case above, because a Balanced process whose node number is in no node table has
    /// its inbox and outbox rows released by the running cluster's orphan sweep. But the leader never assigns it an
    /// agent, it never leads, and it does not poll for scheduled messages.</para>
    /// </summary>
    internal static async Task<KafkaReplayResult> ReplayAsync(IHost host, KafkaReplayRequest request,
        string? brokerName, CancellationToken token = default)
    {
        var options = host.GetRuntime().Options;
        options.DisableAllExternalListeners = true;
        options.Durability.StartedBesideTheRunningApplication = true;

        // GH-6561. Only the Wolverine runtime: the command runs beside the application, and starting the whole host
        // would start its web server too, on the port the running application already holds
        await host.StartWolverineOnlyAsync(token);
        try
        {
            return await host.ReplayKafkaTopicAsync(request, brokerName, token);
        }
        finally
        {
            await host.StopWolverineOnlyAsync(CancellationToken.None);
        }
    }

    internal static KafkaReplayRequest BuildRequest(KafkaReplayInput input)
    {
        return new KafkaReplayRequest
        {
            Topic = input.Topic,
            GroupId = input.GroupIdFlag,
            FromOffset = input.FromOffsetFlag,
            FromTimestamp = ParseTimestamp(input.FromTimestampFlag),
            ToOffset = input.ToOffsetFlag,
            ToTimestamp = ParseTimestamp(input.ToTimestampFlag),
            Partitions = input.PartitionsFlag?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(int.Parse).ToArray()
        };
    }

    private static DateTimeOffset? ParseTimestamp(string? value)
    {
        return value == null
            ? null
            : DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
    }
}
