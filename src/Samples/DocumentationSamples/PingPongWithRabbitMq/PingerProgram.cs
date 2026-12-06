using JasperFx.Resources;
using JasperFx;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Pinger;
using Wolverine.RabbitMQ;
using Wolverine;

namespace PingPongWithRabbitMq.Pinger;

// Converted from the top-level Program.cs of the sample in https://github.com/JasperFx/CritterStackSamples
public class Program
{
    public static async Task<int> Main(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);

        #region sample_bootstrapping_rabbitmq
        builder.UseWolverine(opts =>
        {
            // Normally inferred. Said out loud here because the tests run the Pinger and
            // the Ponger in one process, and the inferred assembly is shared process-wide
            opts.ApplicationAssembly = typeof(Program).Assembly;

            // Listen for messages coming into the "ping-pong-pongs" queue
            opts.ListenToRabbitQueue("ping-pong-pongs");

            // Publish messages to the "ping-pong-pings" exchange
            opts.PublishMessage<PingMessage>().ToRabbitExchange("ping-pong-pings");

            // Configure Rabbit MQ connection to the connection string
            // named "rabbitmq" from IConfiguration. This is *a* way to use
            // Wolverine + Rabbit MQ using Aspire
            opts.UseRabbitMqUsingNamedConnection("rabbitmq")
                // Directs Wolverine to build any declared queues, exchanges, or
                // bindings with the Rabbit MQ broker as needed
                .AutoProvision();

            // Adds an IHostedService that sets up *all* known JasperFx resources
            // at application startup, including Wolverine and Marten resources.
            // This does not require AutoProvision().
            opts.Services.AddResourceSetupOnStartup();
        });

        // This will send ping messages on a continuous loop
        builder.Services.AddHostedService<PingerService>();

        return await builder.Build().RunJasperFxCommands(args);
        #endregion
    }
}
