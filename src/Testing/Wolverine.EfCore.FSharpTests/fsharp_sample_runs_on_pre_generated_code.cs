using System.Reflection;
using IntegrationTests;
using JasperFx.CodeGeneration;
using JasperFx.Resources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Wolverine.Tracking;
using WolverineFSharpSample;
using Xunit;

namespace Wolverine.EfCore.FSharpTests;

// The code generation sets DynamicCodeBuilder.WithinCodegenCommand, a static, so nothing else may run beside it
[CollectionDefinition("EfCoreFSharp", DisableParallelization = true)]
public class EfCoreFSharpCollection;

/// <summary>
///     GH-6893. The F# EF Core sample run against PostgreSQL on its pre-generated F# (the fixture's committed
///     Generated.fs) under <see cref="TypeLoadMode.Static" />, not on C# compiled at runtime: Npgsql for the DbContext
///     and PostgreSQL message persistence behind the EF Core outbox. Until GH-6893 the gate rendered the chains from EF
///     Core's in-memory provider with no message store, so the F# only ever compiled.
/// </summary>
[Collection("EfCoreFSharp")]
public class fsharp_sample_runs_on_pre_generated_code
{
    private const string DatabaseName = "wolverine_fsharp_efcore_static";

    private static readonly string ConnectionString = new NpgsqlConnectionStringBuilder(Servers.PostgresConnectionString)
    {
        Database = DatabaseName
    }.ConnectionString;

    /// <summary>
    ///     A fresh database each run, so the DbContext's tables match the sample's model and no row survives a run
    /// </summary>
    private static async Task recreateDatabase(CancellationToken cancellation)
    {
        await using (var conn = new NpgsqlConnection(Servers.PostgresConnectionString))
        {
            await conn.OpenAsync(cancellation);
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS {DatabaseName} WITH (FORCE)", conn);
            await drop.ExecuteNonQueryAsync(cancellation);
            await using var create = new NpgsqlCommand($"CREATE DATABASE {DatabaseName}", conn);
            await create.ExecuteNonQueryAsync(cancellation);
        }

        var options = new DbContextOptionsBuilder<ItemsDbContext>().UseNpgsql(ConnectionString).Options;
        await using var db = new ItemsDbContext(options);
        await db.Database.EnsureCreatedAsync(cancellation);
    }

    private static async Task<IHost> staticHost(CancellationToken cancellation)
    {
        await recreateDatabase(cancellation);

        return await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                EfCoreFSharpCodegenSample.Configure(opts, ConnectionString);
                opts.Durability.Mode = DurabilityMode.Solo;

                // The F# the compile gate generates, compiled into the fixture assembly
                opts.ApplicationAssembly = Assembly.Load("Wolverine.EfCore.FSharpFixture");
                opts.CodeGeneration.TypeLoadMode = TypeLoadMode.Static;

                opts.Services.AddResourceSetupOnStartup();
            })
            .StartAsync(cancellation);
    }

    private static async Task<string[]> itemNames(IHost host)
    {
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ItemsDbContext>();
        return (await db.Items.AsNoTracking().Select(x => x.Name).ToListAsync()).Order().ToArray();
    }

    [Fact]
    public async Task transactional_handlers_on_pre_generated_fsharp()
    {
        var cancellation = TestContext.Current.CancellationToken;
        using var host = await staticHost(cancellation);

        // A transactional handler, cascading ItemCreated through the EF Core outbox (nothing handles it here)
        var tracked = await host.InvokeMessageAndWaitAsync(new CreateItemCommand("Hammer"));
        tracked.NoRoutes.SingleMessage<ItemCreated>().ShouldNotBeNull();

        // GH-6893: the DbContext taken through the IItemStore abstraction, which the F# casts back to ItemsDbContext
        await host.InvokeMessageAndWaitAsync(new StoreItemCommand("Saw"));

        // GH-6414: a [Deduplicated] handler; the second delivery of the same request id is dropped
        await host.InvokeMessageAndWaitAsync(new CreateItemOnceCommand("req-1", "Drill"));
        await host.InvokeMessageAndWaitAsync(new CreateItemOnceCommand("req-1", "Drill"));

        (await itemNames(host)).ShouldBe(["Drill", "Hammer", "Saw"]);

        // GH-6753: query plans returned from Load, alone and batched, and [All] / [FirstOrDefault] / [Queryable]
        await host.InvokeMessageAndWaitAsync(new LookupItem("Hammer"));
        await host.InvokeMessageAndWaitAsync(new CompareItems("Hammer", "Saw"));
        await host.InvokeMessageAndWaitAsync(new CountItems("any"));

        // An EfCoreOp side effect returned from the handler
        await host.InvokeMessageAndWaitAsync(new PurgeItems("Saw"));
        (await itemNames(host)).ShouldBe(["Drill", "Hammer"]);
    }
}
