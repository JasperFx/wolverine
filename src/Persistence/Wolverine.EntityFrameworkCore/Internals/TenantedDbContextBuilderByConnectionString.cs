using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using FastExpressionCompiler;
using ImTools;
using JasperFx;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Descriptors;
using JasperFx.MultiTenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Weasel.Core;
using Weasel.EntityFrameworkCore;
using Wolverine.EntityFrameworkCore.Internals.Migrations;
using Wolverine.Persistence.Durability;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Weasel.EntityFrameworkCore.Batching;

namespace Wolverine.EntityFrameworkCore.Internals;

// AOT note (#2746): Tenanted DbContext construction reflects over the DbContext
// generic type to find the public ctor accepting DbContextOptions<T>, then
// expression-compiles a factory. Same chunk M (LoggerVariableSource) Dynamic-
// codegen pattern; AOT consumers register the DbContext factory explicitly
// (or use the Static codegen path that bakes it in).
[UnconditionalSuppressMessage("Trimming", "IL2026",
    Justification = "FastExpressionCompiler.CompileFast at registration; AOT consumers register an explicit factory. See AOT guide / #2755.")]
[UnconditionalSuppressMessage("Trimming", "IL2090",
    Justification = "DbContext T parameter accessed for ctor lookup; T is statically rooted by AddWolverineEFCore<T>(). See AOT guide.")]
[UnconditionalSuppressMessage("AOT", "IL3050",
    Justification = "FastExpressionCompiler emits IL at registration time; AOT consumers register an explicit factory. See AOT guide / #2755.")]
public class TenantedDbContextBuilderByConnectionString<T> : IDbContextBuilder<T>  where T : DbContext
{
    private readonly Action<DbContextOptionsBuilder<T>, ConnectionString, TenantId> _configuration;

    private readonly Func<DbContextOptions<T>, T> _constructor;

    private readonly IServiceProvider _serviceProvider;
    private readonly MultiTenantedMessageStore _store;
    private ImHashMap<string, string> _connectionStrings = ImHashMap<string, string>.Empty;

    // GH-6529. Writes to _connectionStrings happen under this lock, and so does forgetting a deregistered tenant, so a lookup
    // racing the deregistration can't cache the tenant again afterward
    private readonly object _cacheLock = new();
    private readonly IDomainEventScraper[] _domainScrapers;

    // Going to assume that it's wolverine enabled here!
    public TenantedDbContextBuilderByConnectionString(IServiceProvider serviceProvider, MultiTenantedMessageStore store,
        Action<DbContextOptionsBuilder<T>, ConnectionString, TenantId> configuration,
        IEnumerable<IDomainEventScraper> domainScrapers)
    {
        _serviceProvider = serviceProvider;
        _store = store;

        // GH-6529. A deregistered tenant's connection string must not outlive it here: a readmitted tenant can come back
        // with another one, and until then the tenant must be refused rather than handed its old database
        store.OnTenantEvicted(forgetTenant);
        _domainScrapers = domainScrapers.ToArray();

        _configuration = configuration;
        var optionsType = typeof(DbContextOptions<T>);
        var ctor = typeof(T).GetConstructors().FirstOrDefault(x =>
            x.GetParameters().Length == 1 && x.GetParameters()[0].ParameterType == optionsType);

        if (ctor == null)
        {
            throw new InvalidOperationException(
                $"DbContext type {typeof(T).FullNameInCode()} must have a public constructor that accepts {optionsType.FullNameInCode()} as its only argument");
        }

        var options = Expression.Parameter(optionsType);
        var callCtor = Expression.New(ctor, options);
        _constructor = Expression.Lambda<Func<DbContextOptions<T>, T>>(callCtor, options).CompileFast();
    }


    public async ValueTask<T> BuildAndEnrollAsync(MessageContext messaging, CancellationToken cancellationToken)
    {
        var connectionString = await findConnectionString(messaging.TenantId);

        var builder = new DbContextOptionsBuilder<T>();

        builder.UseApplicationServiceProvider(_serviceProvider);
        // GH-4624 / weasel#621: this builder constructs its own DbContextOptionsBuilder, so it never
        // passes through the registration in AddDbContextWithWolverineIntegration. Without the
        // interceptor here, batched query plans still return correct results but each takes its own
        // round trip -- the batching is silently lost on every tenanted DbContext.
        builder.UseWeaselBatchedQueries();
        
        builder.ReplaceService<IModelCustomizer, WolverineModelCustomizer>();
        // Cache models per (context type, wolverine schema) -- GH-3497
        builder.ReplaceService<IModelCacheKeyFactory, WolverineModelCacheKeyFactory>();
        _configuration(builder, new ConnectionString(connectionString), new TenantId(messaging.TenantId!));
        var dbContext = _constructor(builder.Options);

        var transaction = new EfCoreEnvelopeTransaction(dbContext, messaging, _domainScrapers);

        await messaging.EnlistInOutboxAsync(transaction);

        return dbContext;
    }

    public ValueTask<T> BuildAsync(CancellationToken cancellationToken)
    {
        return BuildAsync(StorageConstants.DefaultTenantId, cancellationToken);
    }

    public async Task<IReadOnlyList<T>> BuildAllAsync()
    {
        var list = new List<T>();
        list.Add((T)BuildForMain());
        
        await _store.Source.RefreshLiteAsync();
        foreach (var assignment in _store.Source.AllActiveByTenant())
        {
            var dbContext = await BuildAsync(assignment.TenantId, CancellationToken.None);
            list.Add(dbContext);
        }

        // Filter out duplicates when multiple tenants address the same database
        return list.GroupBy(x => x.Database.GetConnectionString()).Select(x => x.First()).ToList();
    }

    public async Task DeleteAllTenantDatabasesAsync()
    {
        await _store.Source.RefreshAsync();
        foreach (var assignment in _store.Source.AllActiveByTenant())
        {
            var dbContext = await BuildAsync(assignment.TenantId, CancellationToken.None);
            await dbContext.Database.EnsureDeletedAsync();
        }
    }

    public async Task EnsureAllTenantDatabasesCreatedAsync()
    {
        await _store.Source.RefreshAsync();
        var assignments = _store.Source.AllActiveByTenant().ToList();

        await Parallel.ForEachAsync(assignments, new ParallelOptions { MaxDegreeOfParallelism = 10 },
            async (assignment, ct) =>
            {
                var dbContext = await BuildAsync(assignment.TenantId, ct);
                await _serviceProvider.EnsureDatabaseExistsAsync(dbContext, ct);
                await using var migration = await _serviceProvider.CreateMigrationAsync(dbContext, ct);
                await migration.ExecuteAsync(AutoCreate.CreateOrUpdate, ct);
            });
    }

    public async Task ApplyAllChangesToDatabasesAsync()
    {
        var contexts = await BuildAllAsync();

        foreach (var context in contexts)
        {
            await _serviceProvider.EnsureDatabaseExistsAsync(context);
            await using var migration = await _serviceProvider.CreateMigrationAsync(context, CancellationToken.None);

            // TODO -- add some logging here!
            await migration.ExecuteAsync(AutoCreate.CreateOrUpdate, CancellationToken.None);
        }
    }

    public async Task EnsureAllDatabasesAreCreatedAsync()
    {
        var contexts = await BuildAllAsync();

        foreach (var context in contexts)
        {
            // Only ensure the database catalog exists here. Table creation/migration
            // is handled by ApplyAllChangesToDatabasesAsync() via Setup().
            await _serviceProvider.EnsureDatabaseExistsAsync(context);
        }
    }


    public async ValueTask<T> BuildAsync(string tenantId, CancellationToken cancellationToken)
    {
        var connectionString = await findConnectionString(tenantId);
        var builder = new DbContextOptionsBuilder<T>();
        builder.UseApplicationServiceProvider(_serviceProvider);
        builder.UseWeaselBatchedQueries();
        builder.ReplaceService<IModelCustomizer, WolverineModelCustomizer>();
        // Cache models per (context type, wolverine schema) -- GH-3497
        builder.ReplaceService<IModelCacheKeyFactory, WolverineModelCacheKeyFactory>();
        
        _configuration(builder, new ConnectionString(connectionString), new TenantId(tenantId));
        var dbContext = _constructor(builder.Options);

        return dbContext;
    }

    private void forgetTenant(string tenantId)
    {
        lock (_cacheLock)
        {
            _connectionStrings = _connectionStrings.Without(tenantId);
        }
    }

    private async Task<string> findConnectionString(string? tenantId)
    {
        tenantId ??= StorageConstants.DefaultTenantId;

        // GH-6529: refused the same way the message store refuses it, whatever is cached
        _store.RemovedTenants.AssertNotRemoved(tenantId);

        if (_connectionStrings.TryFind(tenantId, out var connectionString))
        {
            return connectionString;
        }

        if (tenantId.IsDefaultTenant())
        {
            connectionString = _store.Main.As<IMessageDatabase>().Settings.ConnectionString;
        }
        else
        {
            var tenant = await _store.Source.FindAsync(tenantId);
            var databaseSettings = tenant.As<IMessageDatabase>().Settings;
            connectionString = databaseSettings.ConnectionString ?? databaseSettings.DataSource?.ConnectionString;
        }

        if (connectionString.IsEmpty())
        {
            throw new InvalidOperationException(
                $"Unable to find a database connection string for tenant '{tenantId}'");
        }

        lock (_cacheLock)
        {
            _store.RemovedTenants.AssertNotRemoved(tenantId);
            _connectionStrings = _connectionStrings.AddOrUpdate(tenantId, connectionString);
        }

        return connectionString;
    }

    public DbContext BuildForMain()
    {
        return _constructor(BuildOptionsForMain());
    }
    
    
    public DbContextOptions<T> BuildOptionsForMain()
    {
        var connectionString = _store.Main.As<IMessageDatabase>().Settings.ConnectionString;
        var builder = new DbContextOptionsBuilder<T>();
        builder.UseApplicationServiceProvider(_serviceProvider);
        builder.UseWeaselBatchedQueries();
        builder.ReplaceService<IModelCustomizer, WolverineModelCustomizer>();
        // Cache models per (context type, wolverine schema) -- GH-3497
        builder.ReplaceService<IModelCacheKeyFactory, WolverineModelCacheKeyFactory>();
        _configuration(builder, new ConnectionString(connectionString!), new TenantId(StorageConstants.DefaultTenantId));
        return builder.Options;
    }

    public Type DbContextType => typeof(T);

    public async Task<IReadOnlyList<DbContext>> FindAllAsync()
    {
        var all = await BuildAllAsync();
        return all;
    }

    public DatabaseCardinality Cardinality => _store.Source.Cardinality;
}