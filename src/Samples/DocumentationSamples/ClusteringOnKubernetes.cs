using JasperFx.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.HealthChecks;
using Wolverine.Postgresql;
using Wolverine.RabbitMQ;
using Wolverine.Runtime;

namespace DocumentationSamples;

// The code of docs/tutorials/clustering-kubernetes.md
public static class ClusteringOnKubernetes
{
    public static async Task run_a_cluster_on_kubernetes(string[] args)
    {
        #region sample_kubernetes_cluster_nodes

        var builder = WebApplication.CreateBuilder(args);

        var postgres = builder.Configuration.GetConnectionString("postgres")!;
        var rabbit = builder.Configuration.GetConnectionString("rabbitmq")!;

        builder.Host.UseWolverine(opts =>
        {
            // The nodes find each other through the message store
            opts.PersistMessagesWithPostgresql(postgres, "wolverine");

            // And they talk to each other through queues on the broker you already have
            opts.UseRabbitMq(new Uri(rabbit))
                .AutoProvision()
                .EnableWolverineControlQueues();
        });

        #endregion

        #region sample_kubernetes_health_checks

        builder.Services.AddHealthChecks()
            .AddWolverine(tags: ["live", "ready"])
            .AddWolverineListeners(tags: ["ready"])
            .AddWolverineTransports(tags: ["ready"]);

        #endregion

        #region sample_kubernetes_hand_over

        // Give the node 90 seconds to stop. The hand-over may use two thirds of that
        builder.Services.Configure<HostOptions>(x => x.ShutdownTimeout = 90.Seconds());

        builder.Services.ConfigureWolverine(opts =>
        {
            // Off by default: move this node's agents to the other nodes before it stops
            opts.Durability.HandOverAgentsOnShutdown = true;
        });

        #endregion

        var app = builder.Build();

        #region sample_kubernetes_health_check_endpoints

        app.MapHealthChecks("/health/live", new HealthCheckOptions
        {
            Predicate = check => check.Tags.Contains("live")
        });

        app.MapHealthChecks("/health/ready", new HealthCheckOptions
        {
            Predicate = check => check.Tags.Contains("ready")
        });

        #endregion

        #region sample_kubernetes_leave_the_cluster

        app.MapPost("/internal/leave", (IWolverineRuntime runtime, CancellationToken cancellation)
            => runtime.Agents.LeaveClusterAsync(cancellation));

        #endregion

        await app.RunAsync();
    }
}
