using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.Postgresql;
using Wolverine.RabbitMQ;

namespace DocumentationSamples;

public static class AspireServiceDefaultsSample
{
    public static async Task Bootstrap(string[] args)
    {
        #region sample_use_wolverine_from_aspire_with_service_defaults
        var builder = WebApplication.CreateBuilder(args);

        // AddCritterStackServiceDefaults(), then UseWolverine()
        builder.UseWolverineFromAspire(opts =>
        {
            opts.PersistMessagesWithPostgresqlUsingNamedConnection("wolverinedb");
            opts.UseRabbitMqUsingNamedConnection("rabbitmq").AutoProvision();
        });

        var app = builder.Build();

        // GET /health and GET /alive
        app.MapCritterStackDefaultEndpoints();

        await app.RunAsync();
        #endregion
    }
}
