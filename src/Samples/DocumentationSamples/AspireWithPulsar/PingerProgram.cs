using AspireWithPulsar;
using JasperFx;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine.Http;
using Wolverine.Pulsar;
using Wolverine;

namespace AspireWithPulsar;

// Converted from the top-level Program.cs of the sample in https://github.com/JasperFx/CritterStackSamples
public static class PulsarPingerProgram
{
    public static async Task<int> Main(string[] args)
    {
        #region sample_aspire_pulsar_service_setup
        var builder = WebApplication.CreateBuilder(args);

        // WolverineFx.ServiceDefaults: OpenTelemetry for the whole Critter Stack, exported to the Aspire
        // dashboard, and the default health checks. Then UseWolverine() with this configuration
        builder.UseWolverineFromAspire(opts =>
        {
            // Reads the "pulsar" connection string, which the AppHost's AddPulsar("pulsar") +
            // WithReference(pulsar) injected as the broker's service URL
            opts.UsePulsarUsingNamedConnection("pulsar");

            opts.PublishMessage<Ping>().ToPulsarTopic("persistent://public/default/pings");

            // This service publishes to the topic it listens to. A brand-new subscription starts at the
            // latest message by default, so a ping published before the subscription is established on
            // the broker would never be delivered to it. Wolverine waits a bounded 10 seconds for that at
            // startup, and a broker that has only just come up can take longer, so start from the earliest
            // retained message instead. This only matters the first time the subscription is created.
            opts.ListenToPulsarTopic("persistent://public/default/pings").BeginAtEarliest();
        });
        #endregion

        builder.Services.AddWolverineHttp();
        builder.Services.AddSingleton<PingTally>();

        var app = builder.Build();

        // GET /health and GET /alive, which the AppHost polls through WithHttpHealthCheck()
        app.MapCritterStackDefaultEndpoints();

        // POST /pings and GET /pings in Pings.cs
        app.MapWolverineEndpoints();

        return await app.RunJasperFxCommands(args);

    }
}
