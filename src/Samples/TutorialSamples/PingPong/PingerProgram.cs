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
public static class PingerProgram
{
    public static async Task<int> RunAsync(string[] args)
    {
        #region sample_bootstrappingpinger
        var builder = Host.CreateApplicationBuilder(args);

        builder.UseWolverine(opts =>
        {
            // Listen for incoming messages at port 5580
            opts.ListenAtPort(5580);

            // Send all Ping messages to port 5581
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
