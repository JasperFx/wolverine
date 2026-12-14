using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using FastExpressionCompiler;
using JasperFx;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Descriptors;
using JasperFx.MultiTenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Weasel.Core;
using Weasel.EntityFrameworkCore;
using Wolverine.EntityFrameworkCore.Internals.Migrations;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Weasel.EntityFrameworkCore.Batching;

namespace Wolverine.EntityFrameworkCore.Internals;

// AOT note (#2746): same ctor lookup + expression-compiled factory pattern as the
// tenanted builders; AOT consumers register the DbContext factory explicitly
[UnconditionalSuppressMessage("Trimming", "IL2026",
    Justification = "FastExpressionCompiler.CompileFast at registration; AOT consumers register an explicit factory. See AOT guide / #2755.")]
[UnconditionalSuppressMessage("Trimming", "IL2090",
    Justification = "DbContext T parameter accessed for ctor lookup; T is statically rooted by AddWolverineEFCore<T>(). See AOT guide.")]
[UnconditionalSuppressMessage("AOT", "IL3050",
    Justification = "FastExpressionCompiler emits IL at registration time; AOT consumers register an explicit factory. See AOT guide / #2755.")]
public class ConjoinedDbContextBuilder<T> : IDbContextBuilder<T> where T : DbContext
{
    private readonly Action<DbContextOptionsBuilder<T>, ConnectionString>? _configuration;
    private readonly Action<DbContextOptionsBuilder<T>, DbDataSource>? _dataSourceConfiguration;
    private readonly Func<DbContextOptions<T>, T> _constructor;
    private readonly IMessageDatabase _database;
    private readonly IDomainEventScraper[] _domainScrapers;
    private readonly Lazy<DbContextOptions<T>> _options;
    private readonly IServiceProvider _serviceProvider;

    // GH-6526. This host's disabled tenants, from the tenant source registered alongside conjoined tenancy
    private readonly Lazy<ConjoinedDisabledTenants?> _disabledTenants;

    public ConjoinedDbContextBuilder(IServiceProvider serviceProvider, IMessageDatabase database,
        Action<DbContextOptionsBuilder<T>, ConnectionString> configuration,
        IEnumerable<IDomainEventScraper> domainScrapers)
        : this(serviceProvider, database, domainScrapers)
    {
        _configuration = configuration;
    }

    /// <summary>
    /// GH-4044. Configures the shared DbContext from the message store's own DbDataSource rather than
    /// from a connection string. Necessary whenever the store was built from a data source instead of
    /// a connection string -- Marten's IntegrateWithWolverine() is the common case -- because
    /// NpgsqlDataSource.ConnectionString deliberately omits the password, so the string round trip
    /// cannot produce credentials the database will accept.
    /// </summary>
    public ConjoinedDbContextBuilder(IServiceProvider serviceProvider, IMessageDatabase database,
        Action<DbContextOptionsBuilder<T>, DbDataSource> configuration,
        IEnumerable<IDomainEventScraper> domainScrapers)
        : this(serviceProvider, database, domainScrapers)
    {
        _dataSourceConfiguration = configuration;
    }

    private ConjoinedDbContextBuilder(IServiceProvider serviceProvider, IMessageDatabase database,
        IEnumerable<IDomainEventScraper> domainScrapers)
    {
        _serviceProvider = serviceProvider;
        _database = database;
        _disabledTenants = new Lazy<ConjoinedDisabledTenants?>(
            () => serviceProvider.GetService<ConjoinedTenantSource<T>>()?.Disabled);
        _domainScrapers = domainScrapers.ToArray();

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

        // Conjoined tenancy is one shared database, so every context is built from
        // identical options
        _options = new Lazy<DbContextOptions<T>>(buildOptions);
    }

    public async ValueTask<T> BuildAndEnrollAsync(MessageContext messaging, CancellationToken cancellationToken)
    {
        var dbContext = build(messaging.TenantId);

        var transaction = new EfCoreEnvelopeTransaction(dbContext, messaging, _domainScrapers);
        await messaging.EnlistInOutboxAsync(transaction);

        return dbContext;
    }

    public ValueTask<T> BuildAsync(string tenantId, CancellationToken cancellationToken)
    {
        return new ValueTask<T>(build(tenantId));
    }

    public ValueTask<T> BuildAsync(CancellationToken cancellationToken)
    {
        return BuildAsync(StorageConstants.DefaultTenantId, cancellationToken);
    }

    public DbContext BuildForMain()
    {
        return build(StorageConstants.DefaultTenantId);
    }

    public DbContextOptions<T> BuildOptionsForMain()
    {
        return _options.Value;
    }

    public Type DbContextType => typeof(T);

    public async Task ApplyAllChangesToDatabasesAsync()
    {
        var context = build(StorageConstants.DefaultTenantId);
        await _serviceProvider.EnsureDatabaseExistsAsync(context);

        var options = ConjoinedTenancy.OptionsFor(typeof(T));
        if (options.PartitioningEnabled)
        {
            // Partitioned conjoined tables migrate through a Weasel database object so
            // the partition manager's initializer hydrates the tenant map before deltas
            // are computed, and the partition control table migrates with the entity tables
            var partitions = (ConjoinedTenantPartitions<T>)_serviceProvider
                .GetRequiredService<IConjoinedTenantPartitions<T>>();

            // GH-3541. A table that already exists unpartitioned cannot be converted in place; refuse
            // loudly when it holds rows, recreate it when it does not
            await partitions.PrepareExistingTablesForMigrationAsync(CancellationToken.None);

            var database = await partitions.BuildWeaselDatabaseAsync(CancellationToken.None);
            await database.ApplyAllConfiguredChangesToDatabaseAsync(AutoCreate.CreateOrUpdate);
            return;
        }

        await using var migration = await _serviceProvider.CreateMigrationAsync(context, CancellationToken.None);
        await migration.ExecuteAsync(AutoCreate.CreateOrUpdate, CancellationToken.None);
    }

    public async Task EnsureAllDatabasesAreCreatedAsync()
    {
        var context = build(StorageConstants.DefaultTenantId);
        await _serviceProvider.EnsureDatabaseExistsAsync(context);
    }

    public Task<IReadOnlyList<DbContext>> FindAllAsync()
    {
        return Task.FromResult<IReadOnlyList<DbContext>>([BuildForMain()]);
    }

    public DatabaseCardinality Cardinality => DatabaseCardinality.Single;

    private T build(string? tenantId)
    {
        var dbContext = _constructor(_options.Value);
        ConjoinedTenancy.Pin(dbContext, tenantId, _disabledTenants.Value);
        return dbContext;
    }

    private DbContextOptions<T> buildOptions()
    {
        var builder = new DbContextOptionsBuilder<T>();
        builder.UseApplicationServiceProvider(_serviceProvider);
        // GH-4624 / weasel#621: this builder constructs its own DbContextOptionsBuilder, so it never
        // passes through the registration in AddDbContextWithWolverineIntegration. Without the
        // interceptor here, batched query plans still return correct results but each takes its own
        // round trip -- the batching is silently lost on every tenanted DbContext.
        builder.UseWeaselBatchedQueries();
        builder.ReplaceService<IModelCustomizer, ConjoinedTenancyModelCustomizer>();
        // Cache models per (context type, wolverine schema) -- GH-3497
        builder.ReplaceService<IModelCacheKeyFactory, WolverineModelCacheKeyFactory>();
        builder.AddInterceptors(TenantStampingInterceptor.Instance);

        if (_dataSourceConfiguration != null)
        {
            _dataSourceConfiguration(builder, _database.DataSource);
        }
        else
        {
            _configuration!(builder, new ConnectionString(determineConnectionString()));
        }

        return builder.Options;
    }

    private string determineConnectionString()
    {
        var connectionString = _database.Settings.ConnectionString ?? _database.Settings.DataSource?.ConnectionString;
        if (connectionString.IsEmpty())
        {
            throw new InvalidOperationException(
                $"Unable to determine the database connection string for the conjoined multi-tenanted DbContext {typeof(T).FullNameInCode()}. {dataSourceAdvice}");
        }

        return connectionString!;
    }

    // GH-4044. A store built from a DbDataSource cannot hand back a usable connection string --
    // NpgsqlDataSource.ConnectionString drops the password -- so the failure surfaces as a login
    // error a long way from its cause. Point at the overload that carries credentials.
    private static string dataSourceAdvice =>
        $"Wolverine's message store was built from a {nameof(DbDataSource)} rather than a connection string, which is what Marten's IntegrateWithWolverine() does. Register the conjoined DbContext with the AddDbContextWithWolverineManagedConjoinedTenancy overload that takes a {nameof(DbDataSource)} instead.";
}
