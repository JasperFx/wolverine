using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using ImTools;
using JasperFx;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using JasperFx.MultiTenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.EntityFrameworkCore.Internals;
using Wolverine.Runtime;

namespace Wolverine.EntityFrameworkCore.Codegen;

// GH-6355. Actors stored through EF Core, in the DbContext's own transaction. The copy an actor's slot keeps in memory
// is attached to each message's DbContext, so the fence against a stale copy is EF Core's own optimistic concurrency
// check, which needs a concurrency token mapped on the actor's entity type
internal partial class EFCorePersistenceFrameProvider
{
    // What DbContext.FindAsync<TEntity>() asks of its entity type
    private const DynamicallyAccessedMemberTypes EntityMembers =
        DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.NonPublicConstructors |
        DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.NonPublicFields |
        DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.NonPublicProperties |
        DynamicallyAccessedMemberTypes.Interfaces;

    public string? WhyActorIsNotSupported(Type actorType, IServiceContainer container)
    {
        if (actorType.CanBeCastTo<EventSourcedSaga>())
        {
            return "it is event sourced, and EF Core has no event store. Store event-sourced actors with Marten, Polecat or Fisher";
        }

        var dbContextType = TryDetermineDbContextType(actorType, container);
        if (dbContextType == null)
        {
            return "no registered DbContext maps it";
        }

        using var scope = container.Services.CreateScope();
        var (dbContext, owned) = buildForModel(scope, dbContextType);
        var entityType = dbContext.Model.FindEntityType(actorType);
        if (owned) dbContext.Dispose();

        if (entityType == null)
        {
            return $"DbContext {dbContextType.FullNameInCode()} does not map it";
        }

        // A shadow token (Npgsql's UseXminAsConcurrencyToken() is one) lives in the change tracker only, so the copy
        // kept in memory between messages cannot carry it to the next message's DbContext
        if (entityType.GetProperties().Any(x => x.IsConcurrencyToken && !x.IsShadowProperty()))
        {
            return null;
        }

        var actorName = actorType.FullNameInCode();
        return $"EF Core only checks the version of a property that the DbContext maps as a concurrency token, and DbContext {dbContextType.FullNameInCode()} maps none on it" +
               (entityType.GetProperties().Any(x => x.IsConcurrencyToken)
                   ? " that is a property of the actor class itself (a shadow property cannot travel with the copy kept in memory)"
                   : "") +
               $". Map one so a stale copy of the actor cannot overwrite a newer one, for example modelBuilder.Entity<{actorName}>().Property(x => x.Version).IsConcurrencyToken(), or a rowversion property mapped with .IsRowVersion()";
    }

    public Frame DetermineActorLoadFrame(IServiceContainer container, Type actorType, Variable actorId)
    {
        var dbContextType = DetermineDbContextType(actorType, container);
        return new LoadEntityFrame(dbContextType, actorType, actorId) { InMemoryActor = true };
    }

    // GH-6355. Load one actor, with the concurrency token its row holds, for a slot loading its actors at start. The
    // DbContext is the tenant's own when the DbContext is multi-tenanted
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Actor and DbContext types are classes rooted by handler discovery and the DbContext registration, and a generic method closed over reference types shares canonical code.")]
    [UnconditionalSuppressMessage("Trimming", "IL2060",
        Justification = "Actor and DbContext types are classes rooted by handler discovery and the DbContext registration.")]
    [UnconditionalSuppressMessage("Trimming", "IL2071",
        Justification = "Actor types are rooted by handler discovery and mapped in a registered DbContext, which preserves their members for EF Core.")]
    public async Task<Saga?> LoadActorAsync(IWolverineRuntime runtime, Type actorType, object id, string? tenantId,
        CancellationToken token)
    {
        var dbContextType = _dbContextTypes.TryFind(actorType, out var known)
            ? known
            : runtime.Services.GetService(typeof(IServiceContainer)) is IServiceContainer container
                ? TryDetermineDbContextType(actorType, container)
                : null;

        if (dbContextType == null) return null;

        var method = typeof(EFCorePersistenceFrameProvider)
            .GetMethod(nameof(loadActorAsync), BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(actorType, dbContextType);

        return await ((Task<Saga?>)method.Invoke(null, [runtime.Services, id, tenantId, token])!).ConfigureAwait(false);
    }

    private static async Task<Saga?> loadActorAsync<[DynamicallyAccessedMembers(EntityMembers)] TActor, TDbContext>(IServiceProvider services, object id,
        string? tenantId, CancellationToken token) where TActor : Saga where TDbContext : DbContext
    {
        await using var scope = services.CreateAsyncScope();

        var builder = scope.ServiceProvider.GetService<IDbContextBuilder<TDbContext>>();
        TDbContext? built = null;
        if (builder != null)
        {
            built = tenantId == null || tenantId == StorageConstants.DefaultTenantId
                ? await builder.BuildAsync(token).ConfigureAwait(false)
                : await builder.BuildAsync(tenantId, token).ConfigureAwait(false);
        }

        try
        {
            var dbContext = built ?? scope.ServiceProvider.GetRequiredService<TDbContext>();

            // As LoadEntityFrame: a partitioned conjoined actor's key is (Id, TenantId)
            object[] keyValues = ConjoinedTenancy.OptionsFor(typeof(TDbContext)).PartitioningEnabled &&
                                 typeof(TActor).CanBeCastTo<ITenanted>()
                ? [id, tenantId ?? StorageConstants.DefaultTenantId]
                : [id];

            var actor = await dbContext.FindAsync<TActor>(keyValues, token).ConfigureAwait(false);

            // The copy outlives this DbContext: the next message attaches it to its own
            if (actor != null) dbContext.Entry(actor).State = EntityState.Detached;

            return actor;
        }
        finally
        {
            if (built != null) await built.DisposeAsync().ConfigureAwait(false);
        }
    }

    // The registered DbContext, or the main database's one for a DbContext Wolverine builds per tenant
    private static (DbContext DbContext, bool Owned) buildForModel(IServiceScope scope, Type dbContextType)
    {
        var builderType = typeof(IDbContextBuilder<>).MakeGenericType(dbContextType);
        if (scope.ServiceProvider.GetService(builderType) is IDbContextBuilder builder)
        {
            return (builder.BuildForMain(), true);
        }

        return ((DbContext)scope.ServiceProvider.GetRequiredService(dbContextType), false);
    }
}
