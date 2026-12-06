using AspireWithLocalStack;
using JasperFx;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine.AmazonSns;
using Wolverine.AmazonSqs;
using Wolverine.Http;
using Wolverine;

namespace AspireWithLocalStack;

// Converted from the top-level Program.cs of the sample in https://github.com/JasperFx/CritterStackSamples
public static class LocalStackPingerProgram
{
    public static async Task<int> Main(string[] args)
    {
        #region sample_aspire_localstack_service_setup
        var builder = WebApplication.CreateBuilder(args);

        // WolverineFx.ServiceDefaults: OpenTelemetry for the whole Critter Stack, exported to the Aspire
        // dashboard, and the default health checks. Then UseWolverine() with this configuration
        builder.UseWolverineFromAspire(opts =>
        {
            // Both read the "aws" connection string, which the AppHost's AddLocalStack("aws") +
            // WithReference(aws) injected as LocalStack's endpoint
            opts.UseAmazonSqsTransportUsingNamedConnection("aws").AutoProvision();
            opts.UseAmazonSnsTransportUsingNamedConnection("aws").AutoProvision();

            // Ping goes through an SQS queue
            opts.PublishMessage<Ping>().ToSqsQueue("pings");
            opts.ListenToSqsQueue("pings");

            // Pong goes through an SNS topic, which delivers it to an SQS queue
            opts.PublishMessage<Pong>().ToSnsTopic("pongs").SubscribeSqsQueue("pongs");
            opts.ListenToSqsQueue("pongs").ReceiveSnsTopicMessage();
        });
        #endregion

        builder.Services.AddWolverineHttp();
        builder.Services.AddSingleton<PongTally>();

        var app = builder.Build();

        // GET /health and GET /alive, which the AppHost polls through WithHttpHealthCheck()
        app.MapCritterStackDefaultEndpoints();

        // POST /pings and GET /pings in Pings.cs
        app.MapWolverineEndpoints();

        return await app.RunJasperFxCommands(args);

    }
}
