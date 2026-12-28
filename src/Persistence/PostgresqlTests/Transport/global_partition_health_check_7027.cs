using IntegrationTests;
using JasperFx.Core;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Wolverine;
using Wolverine.HealthChecks;
using Wolverine.Postgresql;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace PostgresqlTests.Transport;

/// <summary>
/// GH-7027. A Balanced node on an empty cluster starts before the leader has assigned any global partition slot. A slot
/// nobody owns has no listener anywhere, so the listener check says Healthy while a message for one of its groups (or
/// actors) waits for the assignment. <see cref="WolverineGlobalPartitionHealthCheck" /> is the opt-in readiness check
/// that waits for every slot to have an owner.
/// </summary>
[Collection("Postgresql")]
public class global_partition_health_check_7027 : IAsyncLifetime
{
    private const string Schema = "gphealth";
    private const string BaseName = "gphealth";
    private const int SlotCount = 4;

    private IHost? _host;

    public async ValueTask InitializeAsync()
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);
        var drop = conn.CreateCommand();
        drop.CommandText = $"drop schema if exists {Schema}_queues cascade; drop schema if exists {Schema} cascade;";
        await drop.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        await conn.CloseAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_host != null)
        {
            _host.GetRuntime().Agents.DisableHealthChecks();
            await _host.StopAsync();
            _host.Dispose();
        }
    }

    private async Task<IHost> startAsync(DurabilityMode mode)
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = mode;

                // The first assignment comes no sooner than the first node health check; the rest is tight so the
                // cluster settles within seconds once it does
                opts.Durability.FirstHealthCheckExecution = 3.Seconds();
                opts.Durability.CheckAssignmentPeriod = 1.Seconds();
                opts.Durability.HealthCheckPollingTime = 1.Seconds();
                opts.Durability.NodeReassignmentPollingTime = 1.Seconds();

                opts.UsePostgresqlPersistenceAndTransport(Servers.PostgresConnectionString, Schema,
                    transportSchema: $"{Schema}_queues").AutoProvision();

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(HealthStepHandler));
                opts.MessagePartitioning.ByMessage<HealthStep>(x => x.GroupId.ToString());
                opts.MessagePartitioning.GlobalPartitioned(topology =>
                {
                    topology.UseShardedPostgresqlQueues(BaseName, SlotCount);
                    topology.Message<HealthStep>();
                });
            }).StartAsync(TestContext.Current.CancellationToken);

        return _host;
    }

    private static Task<HealthCheckResult> checkAsync(IHealthCheck check)
    {
        var context = new HealthCheckContext
        {
            Registration = new HealthCheckRegistration("check", check, HealthStatus.Unhealthy, null)
        };

        return check.CheckHealthAsync(context, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task a_balanced_node_is_not_ready_until_every_slot_has_an_owner()
    {
        var host = await startAsync(DurabilityMode.Balanced);
        var runtime = host.GetRuntime();
        var check = new WolverineGlobalPartitionHealthCheck(runtime);

        // What the issue saw: no slot has a listener yet, so the listener check has nothing to complain about
        (await checkAsync(new WolverineListenerHealthCheck(runtime))).Status.ShouldBe(HealthStatus.Healthy);

        var before = await checkAsync(check);
        before.Status.ShouldBe(HealthStatus.Unhealthy);
        before.Data["slotCount"].ShouldBe(SlotCount);
        ((IReadOnlyList<string>)before.Data["unowned"]).Count.ShouldBe(SlotCount);

        // Once the leader has assigned every slot
        var deadline = DateTimeOffset.UtcNow.Add(60.Seconds());
        HealthCheckResult after;
        do
        {
            await Task.Delay(250.Milliseconds(), TestContext.Current.CancellationToken);
            after = await checkAsync(check);
        } while (after.Status != HealthStatus.Healthy && DateTimeOffset.UtcNow < deadline);

        after.Status.ShouldBe(HealthStatus.Healthy, after.Description);
        ((IReadOnlyList<string>)after.Data["unowned"]).ShouldBeEmpty();

        var owners = (Dictionary<string, object>)after.Data["owners"];
        owners.Count.ShouldBe(SlotCount);
        owners.Values.ShouldAllBe(x => (int)x == runtime.DurabilitySettings.AssignedNodeNumber);
    }

    [Fact]
    public async Task a_solo_node_owns_every_slot_as_soon_as_it_has_started()
    {
        var host = await startAsync(DurabilityMode.Solo);

        var result = await checkAsync(new WolverineGlobalPartitionHealthCheck(host.GetRuntime()));

        result.Status.ShouldBe(HealthStatus.Healthy, result.Description);
        result.Data["owned"].ShouldBe(SlotCount);
    }
}

public record HealthStep(Guid GroupId);

public static class HealthStepHandler
{
    public static void Handle(HealthStep step)
    {
    }
}
