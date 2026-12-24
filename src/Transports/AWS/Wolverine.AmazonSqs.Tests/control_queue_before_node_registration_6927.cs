using System.Diagnostics;
using IntegrationTests;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Wolverine.AmazonSqs.Internal;
using Wolverine.ComplianceTests;
using Wolverine.Postgresql;
using Wolverine.Runtime.Agents;
using Wolverine.Tracking;
using Xunit;

namespace Wolverine.AmazonSqs.Tests;

/// <summary>
/// GH-6927. A Balanced node now connects to SQS and creates its control queue before it registers in the node table,
/// then initializes the rest of the transport without connecting a second time (ConnectAsync sweeps orphaned system
/// queues and starts their keep-alive). Two nodes, with the agents spread between them over the SQS control queues
/// </summary>
public class control_queue_before_node_registration_6927 : IAsyncLifetime
{
    private const string SchemaName = "sqs6927";
    private readonly List<IHost> _hosts = new();

    public async ValueTask InitializeAsync()
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await conn.DropSchemaAsync(SchemaName);
        await conn.CloseAsync();
    }

    public async ValueTask DisposeAsync()
    {
        _hosts.Reverse();
        foreach (var host in _hosts)
        {
            await host.StopAsync();
            host.Dispose();
        }
    }

    [Fact]
    public async Task nodes_using_sqs_control_queues_share_the_agents()
    {
        var first = await startNodeAsync();
        var second = await startNodeAsync();

        foreach (var host in _hosts)
        {
            var transport = host.GetRuntime().Options.Transports.GetOrCreate<AmazonSqsTransport>();
            transport.ControlQueue!.QueueUrl.ShouldNotBeNullOrEmpty();
            transport.SystemQueues.ShouldContain(transport.ControlQueue);
            transport.SystemQueues.ShouldContain(x => x.IsUsedForReplies && x != transport.ControlQueue);
        }

        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < 60.Seconds())
        {
            if (agentsOn(first) == 6 && agentsOn(second) == 6) return;
            await Task.Delay(250.Milliseconds(), TestContext.Current.CancellationToken);
        }

        throw new ShouldAssertException(
            $"The agents did not spread over the two nodes: node 1 runs {agentsOn(first)}, node 2 runs {agentsOn(second)}");
    }

    private static int agentsOn(IHost host) => host.RunningAgents().Count(x => x.Scheme == "fake");

    private async Task<IHost> startNodeAsync()
    {
        var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "Sqs6927";
                opts.Discovery.DisableConventionalDiscovery();

                opts.Durability.CheckAssignmentPeriod = 1.Seconds();
                opts.Durability.HealthCheckPollingTime = 1.Seconds();

                opts.Services.AddSingleton<IAgentFamily, FakeAgentFamily>();

                opts.UseAmazonSqsTransportLocally().AutoProvision().EnableWolverineControlQueues();
                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, SchemaName);
            }).StartAsync();

        _hosts.Add(host);
        return host;
    }
}
