using Aspire.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine.Aspire.Hosting;

namespace AspireWithPulsar.AppHost;

// Converted from the top-level Program.cs of the sample in https://github.com/JasperFx/CritterStackSamples
public static class PulsarAppHostProgram
{
    public static async Task Main(string[] args)
    {
        #region sample_aspire_pulsar_apphost
        var builder = DistributedApplication.CreateBuilder(args);

        // A Pulsar broker, run as `bin/pulsar standalone` in a container. The name "pulsar" becomes the
        // connection string injected into every project that references it, ConnectionStrings__pulsar,
        // and its value is the broker's service URL, pulsar://{host}:{port}
        var pulsar = builder.AddPulsar("pulsar");

        builder.AddProject<Projects.AspireWithPulsar_Pinger>("pinger")
            .WithReference(pulsar)
            // The pinger does not start until the broker's health endpoint answers
            .WaitFor(pulsar)
            // GET /health, mapped by MapCritterStackDefaultEndpoints() in the pinger
            .WithHttpHealthCheck("/health");

        await builder.Build().RunAsync();
        #endregion
    }
}
