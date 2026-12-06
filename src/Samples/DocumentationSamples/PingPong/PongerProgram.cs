using JasperFx;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine.Transports.Tcp;
using Wolverine;

namespace Ponger;

// Converted from the top-level Program.cs of the sample in https://github.com/JasperFx/CritterStackSamples
public class Program
{
    public static async Task<int> Main(string[] args)
    {
        #region sample_pongerbootstrapping
        var builder = Host.CreateApplicationBuilder(args);

        builder.UseWolverine(opts =>
        {
            // Normally inferred. Said out loud here because the tests run the Pinger and
            // the Ponger in one process, and the inferred assembly is shared process-wide
            opts.ApplicationAssembly = typeof(Program).Assembly;

            // Using Wolverine's built in TCP transport
            opts.ListenAtPort(5581);
        });

        return await builder.Build().RunJasperFxCommands(args);
        #endregion
    }
}
