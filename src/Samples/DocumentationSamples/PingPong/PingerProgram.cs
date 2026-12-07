using JasperFx;
using Messages;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Pinger;
using Wolverine.Transports.Tcp;
using Wolverine;

namespace Pinger;

// Converted from the top-level Program.cs of the sample in https://github.com/JasperFx/CritterStackSamples
public class Program
{
    public static async Task<int> Main(string[] args)
    {
        #region sample_bootstrappingpinger
        var builder = Host.CreateApplicationBuilder(args);

        builder.UseWolverine(opts =>
        {
            // Normally inferred. Said out loud here because the tests run the Pinger and
            // the Ponger in one process, and the inferred assembly is shared process-wide
            opts.ApplicationAssembly = typeof(Program).Assembly;

            // Using Wolverine's built in TCP transport

            // listen to incoming messages at port 5580
            opts.ListenAtPort(5580);

            // route all Ping messages to port 5581
            opts.PublishMessage<Ping>().ToPort(5581);
        });

        // Sends a new Ping once a second
        builder.Services.AddHostedService<Worker>();

        // JasperFx's command line: `dotnet run` to run it, `dotnet run -- describe` to see
        // Wolverine's routing, handlers and listeners
        return await builder.Build().RunJasperFxCommands(args);
        #endregion
    }
}
