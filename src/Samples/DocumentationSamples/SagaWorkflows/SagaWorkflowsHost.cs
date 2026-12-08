using JasperFx;
using JasperFx.Core;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Http;
using Wolverine.Marten;
using Wolverine.Postgresql;

namespace SagaWorkflows;

// GH-5666. The Program.cs of CritterStackSamples' SagasVsDurableWorkflows sample, which the saga tutorial walks through,
// minus the switch between its document and event-sourced sagas
public static class SagaWorkflowsHost
{
    public static async Task<int> bootstrap(string[] args)
    {
        #region sample_saga_workflows_bootstrapping

        var builder = WebApplication.CreateBuilder(args);

        // Every saga in this sample is a Marten document, or a Marten event stream
        var connectionString = builder.Configuration.GetConnectionString("postgres")
                               ?? throw new InvalidOperationException("No ConnectionStrings:postgres configured");

        builder.Services.AddMarten(opts =>
            {
                opts.Connection(connectionString);
                opts.DatabaseSchemaName = "saga_workflows";
            })
            // Marten stores the sagas, and is the transactional inbox and outbox
            .IntegrateWithWolverine()
            .ApplyAllDatabaseChangesOnStartup();

        builder.Host.UseWolverine(opts =>
        {
            // Load and save each saga in the same transaction as the messages it sends
            opts.Policies.AutoApplyTransactions();

            // Every local queue is backed by the durable inbox, so a message, a reply or a scheduled
            // timeout survives a crash just like a workflow tool's history does
            opts.Policies.UseDurableLocalQueues();

            // A saga that lost the optimistic concurrency check on IRevisioned simply runs the message
            // again against the fresh saga
            opts.OnException<ConcurrencyException>()
                .RetryWithCooldown(50.Milliseconds(), 100.Milliseconds(), 250.Milliseconds(), 500.Milliseconds());

            #region sample_fan_in_partitioned_local_queues

            // Fan-in. Many replies for one saga at once would mostly lose that concurrency check, over and over.
            // Instead, send the replies through partitioned local queues grouped by saga id: the replies for one saga
            // are handled one at a time, and different sagas still run in parallel
            opts.MessagePartitioning
                .UseInferredMessageGrouping()
                .PublishToPartitionedLocalMessaging("fan-in", 4, topology =>
                {
                    topology.Message<FanOutFanIn.FileBackedUp>();
                    topology.Message<AgentLoop.ToolFinished>();
                    topology.ConfigureQueues(queue => queue.UseDurableInbox());
                });

            #endregion

            // Anything else: try three times in all, then dead letter. A dead lettered step sends its
            // Fault<T> back to a saga that declared a Compensate or Handle(Fault<T>) for it
            opts.OnException<Exception>().RetryTimes(2);
        });

        builder.Services.AddWolverineHttp();
        builder.Services.AddFakeExternalSystems();

        var app = builder.Build();
        app.MapWolverineEndpoints();

        return await app.RunJasperFxCommands(args);

        #endregion
    }

    public static void fan_in_across_a_cluster(WolverineOptions opts)
    {
        #region sample_fan_in_global_partitioning

        // Fan-in across several nodes. Each of the four "fan-in" queues in PostgreSQL is owned by one node
        // at a time, and a reply goes to the node that owns its saga's queue. On that node it waits in a
        // local queue, one at a time per saga, exactly like the single node version above
        opts.MessagePartitioning
            .UseInferredMessageGrouping()
            .GlobalPartitioned(topology =>
            {
                topology.UseShardedPostgresqlQueues("fan-in", 4);

                topology.Message<FanOutFanIn.FileBackedUp>();
                topology.Message<AgentLoop.ToolFinished>();
            });

        #endregion
    }
}
