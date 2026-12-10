using IntegrationTests;
using JasperFx.Resources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.EntityFrameworkCore;
using Wolverine.Persistence;
using Wolverine.Persistence.Durability;
using Wolverine.Postgresql;
using Wolverine.RabbitMQ;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Util;

namespace EfCoreTests.Bugs;

// GH-3870 inbox routing for handlers that reach their DbContext only through a load attribute.
// Reuses GH-3870's DbContext, entity and stores.

public record LoadOnHandlerMessage3870(Guid Id);

public record LoadInBeforeMessage3870(Guid Id);

public record LoadInBeforeTransactionalMessage3870(Guid Id);

public record LoadInBeforeDesignatedMessage3870(Guid Id);

public record LoadSpecificationInBeforeMessage3870(Guid Id);

public record LoadQueryableInLoadMessage3870(Guid Id);

public record LoadPlanFromLoadMessage3870(Guid Id);

[Transactional(typeof(Module3870DbContext))]
public record LoadInBeforeDesignatedOnMessage3870(Guid Id);

public class AllModels3870 : QueryListPlan<Module3870DbContext, ModelInModule3870>
{
    public override IQueryable<ModelInModule3870> Query(Module3870DbContext dbContext) => dbContext.SomeModels;
}

// A second DbContext candidate, so the transaction owner has to be designated
public sealed class Lookup3870DbContext : DbContext
{
    public Lookup3870DbContext(DbContextOptions<Lookup3870DbContext> options) : base(options)
    {
    }
}

[WolverineIgnore]
public static class LoadOnHandlerMessage3870Handler
{
    public static void Handle(LoadOnHandlerMessage3870 message, [All] IReadOnlyList<ModelInModule3870> models)
    {
    }
}

[WolverineIgnore]
public static class LoadInBeforeMessage3870Handler
{
    public static void Before([All] IReadOnlyList<ModelInModule3870> models)
    {
    }

    public static void Handle(LoadInBeforeMessage3870 message)
    {
    }
}

[WolverineIgnore]
public static class LoadInBeforeTransactionalMessage3870Handler
{
    public static void Before([All] IReadOnlyList<ModelInModule3870> models)
    {
    }

    [Transactional]
    public static void Handle(LoadInBeforeTransactionalMessage3870 message)
    {
    }
}

[WolverineIgnore]
public static class LoadInBeforeDesignatedMessage3870Handler
{
    public static void Before([All] IReadOnlyList<ModelInModule3870> models)
    {
    }

    [Transactional(typeof(Module3870DbContext))]
    public static void Handle(LoadInBeforeDesignatedMessage3870 message, Lookup3870DbContext lookups)
    {
    }
}

[WolverineIgnore]
public static class LoadSpecificationInBeforeMessage3870Handler
{
    public static void Before([FromQuerySpecification(typeof(AllModels3870))] IReadOnlyList<ModelInModule3870> models)
    {
    }

    public static void Handle(LoadSpecificationInBeforeMessage3870 message)
    {
    }
}

[WolverineIgnore]
public static class LoadQueryableInLoadMessage3870Handler
{
    public static void Load([Queryable] IQueryable<ModelInModule3870> models)
    {
    }

    public static void Handle(LoadQueryableInLoadMessage3870 message)
    {
    }
}

// GH-6366
[WolverineIgnore]
public static class LoadPlanFromLoadMessage3870Handler
{
    public static AllModels3870 Load(LoadPlanFromLoadMessage3870 message) => new();

    public static void Handle(LoadPlanFromLoadMessage3870 message, IReadOnlyList<ModelInModule3870> models)
    {
    }
}

[WolverineIgnore]
public static class LoadInBeforeDesignatedOnMessage3870Handler
{
    public static void Before([All] IReadOnlyList<ModelInModule3870> models)
    {
    }

    public static void Handle(LoadInBeforeDesignatedOnMessage3870 message, Lookup3870DbContext lookups)
    {
    }
}

public class load_attributes_route_the_inbox_to_the_ancillary_store : IAsyncLifetime
{
    private IHost _host = null!;
    private string _queueName = null!;

    public async ValueTask InitializeAsync()
    {
        _queueName = "load3870_" + Guid.NewGuid().ToString("N")[..8];

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;

                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(LoadOnHandlerMessage3870Handler))
                    .IncludeType(typeof(LoadInBeforeMessage3870Handler))
                    .IncludeType(typeof(LoadInBeforeTransactionalMessage3870Handler))
                    .IncludeType(typeof(LoadInBeforeDesignatedMessage3870Handler))
                    .IncludeType(typeof(LoadSpecificationInBeforeMessage3870Handler))
                    .IncludeType(typeof(LoadQueryableInLoadMessage3870Handler))
                    .IncludeType(typeof(LoadPlanFromLoadMessage3870Handler))
                    .IncludeType(typeof(LoadInBeforeDesignatedOnMessage3870Handler));

                opts.UseRabbitMq().AutoProvision().AutoPurgeOnStartup();

                opts.PublishAllMessages().ToRabbitQueue(_queueName).UseDurableOutbox();
                opts.ListenToRabbitQueue(_queueName).UseDurableInbox();

                opts.Services.AddDbContext<Lookup3870DbContext>(x => x.UseNpgsql(Servers.PostgresConnectionString));

                opts.Policies.AutoApplyTransactions();
                opts.UseEntityFrameworkCoreTransactions();

                opts.Services.AddDbContextWithWolverineIntegration<Module3870DbContext>(
                    x => x.UseNpgsql(Servers.PostgresConnectionString),
                    "bug3870_module_wolverine");

                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "bug3870_main");

                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString,
                        "bug3870_module_wolverine", MessageStoreRole.Ancillary)
                    .Enroll<Module3870DbContext>();

                opts.Services.AddResourceSetupOnStartup();
                opts.UseEntityFrameworkCoreWolverineManagedMigrations();
            }).StartAsync();

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    public static IEnumerable<TheoryDataRow<Type>> Messages() =>
    [
        new(typeof(LoadOnHandlerMessage3870)),
        new(typeof(LoadInBeforeMessage3870)),
        new(typeof(LoadInBeforeTransactionalMessage3870)),
        new(typeof(LoadInBeforeDesignatedMessage3870)),
        new(typeof(LoadSpecificationInBeforeMessage3870)),
        new(typeof(LoadQueryableInLoadMessage3870)),
        new(typeof(LoadPlanFromLoadMessage3870)),
        new(typeof(LoadInBeforeDesignatedOnMessage3870))
    ];

    [Theory]
    [MemberData(nameof(Messages))]
    public async Task envelope_is_handled_in_the_store_enrolled_to_the_loaded_dbcontext(Type messageType)
    {
        var message = Activator.CreateInstance(messageType, Guid.NewGuid())!;

        await _host
            .TrackActivity()
            .IncludeExternalTransports()
            .SendMessageAndWaitAsync(message);

        var runtime = _host.GetRuntime();
        var messageTypeName = messageType.ToMessageTypeName();

        var ancillaryStore = runtime.Stores.FindAncillaryStore(typeof(Module3870DbContext));
        await waitForHandledAsync(ancillaryStore, messageTypeName);

        // Without the routing, the envelope is marked Handled in the main store instead
        var inMain = await runtime.Storage.Admin.AllIncomingAsync();
        inMain.ShouldNotContain(x => x.MessageType == messageTypeName,
            "The envelope should never reach the main store.");
    }

    // The mark-as-handled write is asynchronous relative to the tracked session completing
    private static async Task waitForHandledAsync(IMessageStore store, string messageTypeName)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        while (true)
        {
            var incoming = await store.Admin.AllIncomingAsync();
            if (incoming.Any(x => x.MessageType == messageTypeName && x.Status == EnvelopeStatus.Handled)) return;

            if (timeout.IsCancellationRequested)
            {
                throw new ShouldAssertException(
                    "The envelope should be marked Handled in the store enrolled to the DbContext the handler loads " +
                    "through, so that the inbox update and the EF Core transaction are one.");
            }

            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
    }
}
