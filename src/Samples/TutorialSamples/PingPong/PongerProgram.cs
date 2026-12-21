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
public static class PongerProgram
{
    public static async Task<int> RunAsync(string[] args)
    {
        #region sample_pongerbootstrapping
        var builder = Host.CreateApplicationBuilder(args);

        builder.UseWolverine(opts =>
        {
            // Listen for incoming messages at port 5581
            opts.ListenAtPort(5581);
        });

        return await builder.Build().RunJasperFxCommands(args);
        #endregion
    }
}
