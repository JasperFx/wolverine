using FluentValidation;
using JasperFx;
using Marten;
using Wolverine;
using Wolverine.FluentValidation;
using Wolverine.Http;

namespace ApplicationAssemblyWebApp;

// GH-5667. The shape of a typical Critter Stack web application: Marten registered BEFORE UseWolverine(), and no
// ApplicationAssembly set anywhere. Leave it that way; the tests depend on nothing here naming the assembly.
public class Program
{
    public static async Task<int> Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);

        // Resolved lazily, so the store never needs a database unless something asks for it
        builder.Services.AddMarten(services =>
        {
            var opts = new StoreOptions();
            opts.Connection(services.GetRequiredService<IConfiguration>().GetConnectionString("marten")!);
            return opts;
        });

        builder.Host.UseWolverine(opts =>
        {
            // GH-6193: UseFluentValidation() used to write JasperFx's guess (the test project, under Alba) into
            // ApplicationAssembly while it discovered validators, which skipped the GH-5667 fix
            if (builder.Configuration.GetValue<bool>("UseFluentValidation"))
            {
                opts.UseFluentValidation();
            }
        });
        builder.Services.AddWolverineHttp();

        var app = builder.Build();
        app.MapWolverineEndpoints();

        return await app.RunJasperFxCommands(args);
    }
}

public record PingApplication(string Name);

public record PongApplication(string Name);

// Discovered by UseFluentValidation() when it scans this assembly (GH-6193)
public class PingApplicationValidator : AbstractValidator<PingApplication>
{
    public PingApplicationValidator()
    {
        RuleFor(x => x.Name).NotEmpty();
    }
}

public static class PingApplicationHandler
{
    public static PongApplication Handle(PingApplication ping) => new(ping.Name);
}

public static class PingApplicationEndpoint
{
    [WolverineGet("/application-assembly/ping")]
    public static string Get() => "pong";
}
