using System.Reflection;
using Alba;
using IntegrationTests;
using JasperFx.CodeGeneration;
using JasperFx.Resources;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Wolverine.Http;
using Wolverine.Tracking;
using WolverineMartenFSharpSample;
using Xunit;

namespace Wolverine.Marten.FSharpTests;

// The code generation sets DynamicCodeBuilder.WithinCodegenCommand, a static, so nothing else may run beside it
[CollectionDefinition("MartenFSharp", DisableParallelization = true)]
public class MartenFSharpCollection;

/// <summary>
///     GH-6887. The F# Marten document sample run against PostgreSQL on its pre-generated F# (the fixture's committed
///     Generated.fs) under <see cref="TypeLoadMode.Static" />, not on C# compiled at runtime: a transactional handler,
///     and the F# compiled queries its HTTP endpoints stream to the response
/// </summary>
[Collection("MartenFSharp")]
public class fsharp_sample_runs_on_pre_generated_code
{
    private static async Task<IAlbaHost> staticHost()
    {
        var builder = WebApplication.CreateBuilder([]);
        builder.Host.UseWolverine(opts =>
        {
            MartenFSharpCodegenSample.Configure(opts, Servers.PostgresConnectionString, "fsharp_marten_static");

            // The F# the compile gate generates, compiled into the fixture assembly
            opts.ApplicationAssembly = Assembly.Load("Wolverine.Marten.FSharpFixture");
            opts.CodeGeneration.TypeLoadMode = TypeLoadMode.Static;

            opts.Services.AddResourceSetupOnStartup();
        });
        builder.Services.AddWolverineHttp();

        return await AlbaHost.For(builder, MartenFSharpCodegenSample.MapEndpoints);
    }

    [Fact]
    public async Task a_transactional_handler_and_compiled_query_endpoints()
    {
        await using var host = await staticHost();
        var store = host.Services.GetRequiredService<IDocumentStore>();
        await store.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(Product), TestContext.Current.CancellationToken);

        // The F# handler stores the product through its outbox-enrolled session
        var name = "Widget-" + Guid.NewGuid().ToString("N");
        await host.InvokeMessageAndWaitAsync(new CreateProductCommand(name));

        await using (var session = store.LightweightSession())
        {
            session.Store(new Product(Guid.NewGuid(), "Gadget"));
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        // A list query, its JSON array streamed from the database
        var named = await host.GetAsJson<Product[]>($"/fsharp/products/named/{name}");
        named!.Single().Name.ShouldBe(name);

        // One document, then a 404 when there is none
        var product = await host.GetAsJson<Product>($"/fsharp/products/{named!.Single().Id}");
        product!.Name.ShouldBe(name);

        await host.Scenario(x =>
        {
            x.Get.Url($"/fsharp/products/{Guid.NewGuid()}");
            x.StatusCodeShouldBe(404);
        });

        // A number, written as text
        var count = await host.Scenario(x => x.Get.Url("/fsharp/products/count"));
        (await count.ReadAsTextAsync()).ShouldBe("2");
    }

    // GH-6887: [Entity(MaybeSoftDeleted = false)] in F#, which shadows the loaded document with null when it was soft
    // deleted rather than assigning to it
    [Fact]
    public async Task a_soft_deleted_entity_counts_as_missing()
    {
        await using var host = await staticHost();
        var store = host.Services.GetRequiredService<IDocumentStore>();

        var live = new Supplier(Guid.NewGuid(), "Acme");
        var deleted = new Supplier(Guid.NewGuid(), "Gone");
        await using (var session = store.LightweightSession())
        {
            session.Store(live, deleted);
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
            session.Delete(deleted);
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        LiveSuppliers.seen.Clear();
        await host.InvokeMessageAndWaitAsync(new ShowLiveSupplier(live.Id));
        await host.InvokeMessageAndWaitAsync(new ShowLiveSupplier(deleted.Id));

        LiveSuppliers.seen.ToArray().ShouldBe([live.Id]);
    }
}
