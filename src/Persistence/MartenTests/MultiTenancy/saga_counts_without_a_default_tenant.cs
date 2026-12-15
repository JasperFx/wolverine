using System.Collections.Concurrent;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Weasel.Postgresql.Migrations;
using Wolverine;
using Wolverine.ComplianceTests.Sagas;
using Wolverine.Marten;
using Wolverine.Persistence;
using Wolverine.Persistence.Durability;
using Wolverine.Tracking;

namespace MartenTests.MultiTenancy;

// GH-6513: Marten with a database per tenant has no default tenant (it turns DefaultTenantUsageEnabled off), so there
// are no default-tenant sagas to count. The durability metrics sweep still asked for the default tenant's count against
// the main database, Marten refused the session, and every node logged the refusal as an error at startup. The count
// is now refused as one the storage cannot take, which the sweep leaves out quietly, and each tenant is still counted
// in its own database
public class saga_counts_without_a_default_tenant : IAsyncLifetime
{
    private const string Red = "red";
    private const string Blue = "blue";
    private static readonly string SagaTypeName = typeof(CountedSaga).FullName!;

    private readonly RecordingLoggerProvider _logs = new();
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        var red = await createAsync(Red);
        var blue = await createAsync(Blue);

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.UpdateMetricsPeriod = 250.Milliseconds();
                opts.Durability.SagaCountPeriod = 250.Milliseconds();
                opts.Discovery.DisableConventionalDiscovery().IncludeType<CountedSaga>();

                opts.Services.AddMarten(m =>
                    {
                        m.DatabaseSchemaName = "saga_counts_no_default";
                        m.MultiTenantedDatabases(tenancy =>
                        {
                            tenancy.AddSingleTenantDatabase(red, Red);
                            tenancy.AddSingleTenantDatabase(blue, Blue);
                        });
                    })
                    .IntegrateWithWolverine(w =>
                    {
                        w.MessageStorageSchemaName = "saga_counts_no_default_wolverine";
                        w.MainDatabaseConnectionString = Servers.PostgresConnectionString;
                    });

                opts.Services.AddSingleton<ILoggerProvider>(_logs);
                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private static async Task<string> createAsync(string tenant)
    {
        var name = Servers.PostgresDatabaseName == "postgres"
            ? $"marten_saga_counts_{tenant}"
            : $"{Servers.PostgresDatabaseName}_marten_saga_counts_{tenant}";

        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        if (!await conn.DatabaseExists(name))
        {
            await new DatabaseSpecification().BuildDatabase(conn, name);
        }

        return new NpgsqlConnectionStringBuilder(Servers.PostgresConnectionString) { Database = name }.ConnectionString;
    }

    private Task<long> countAsync(string? tenantId)
        => _host.GetRuntime().SagaStorage.CountSagasAsync(SagaTypeName, tenantId, TestContext.Current.CancellationToken);

    private Task startAsync(string tenantId)
        => _host.TrackActivity().ExecuteAndWaitAsync(c =>
            c.InvokeForTenantAsync(tenantId, new StartCountedSaga(Guid.NewGuid().ToString())));

    [Fact]
    public async Task the_default_tenant_count_is_refused_as_one_the_storage_cannot_take()
    {
        // Not Marten's DefaultTenantUsageDisabledException: the sweep logs that as a failing count
        var refused = await Should.ThrowAsync<NotSupportedException>(() => countAsync(null));
        refused.Message.ShouldContain("no default tenant");
    }

    [Fact]
    public async Task the_sweep_leaves_the_default_tenant_out_of_the_main_database_without_an_error()
    {
        var runtime = _host.GetRuntime();
        var storage = (MultiTenantedMessageStore)runtime.Storage;

        // The main message database carries the default tenant, and nothing else under database-per-tenant
        var tenants = SagaCountSweep.TenantsCountedWith(runtime, storage.Main);
        tenants.ShouldBe([null]);

        var logger = new RecordingLogger();
        var failing = new HashSet<string>();
        var counts = await SagaCountSweep.CountAsync(runtime.SagaStorage, tenants, logger, storage.Main.Uri, failing,
            TestContext.Current.CancellationToken);

        counts.ShouldNotBeNull().ShouldBeEmpty();
        logger.Entries.Where(x => x.Level >= LogLevel.Error).ShouldBeEmpty();
        failing.ShouldBeEmpty();
    }

    [Fact]
    public async Task each_tenant_is_counted_in_its_own_database_and_the_running_sweep_logs_no_error()
    {
        var runtime = _host.GetRuntime();
        var observer = new SagaCountRecordingObserver(runtime.Observer);
        runtime.Observer = observer;

        var redBefore = await countAsync(Red);
        var blueBefore = await countAsync(Blue);

        await startAsync(Red);
        await startAsync(Blue);
        await startAsync(Blue);

        var red = await countAsync(Red);
        var blue = await countAsync(Blue);
        (red - redBefore).ShouldBe(1);
        (blue - blueBefore).ShouldBe(2);

        await observer.WaitForTenantAsync(SagaTypeName, Red, red, 60.Seconds());
        await observer.WaitForTenantAsync(SagaTypeName, Blue, blue, 60.Seconds());

        // Every sweep so far has asked the main database for the default tenant too
        _logs.Entries.Where(x => x.Level >= LogLevel.Error && x.Message.Contains("Error counting"))
            .Select(x => x.Message + " " + x.Exception?.GetType().Name)
            .ShouldBeEmpty();
    }

    private record LogEntry(string Category, LogLevel Level, string Message, Exception? Exception);

    private class RecordingLogger(string category = "test") : ILogger
    {
        public ConcurrentQueue<LogEntry> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Enqueue(new LogEntry(category, logLevel, formatter(state, exception), exception));
        }
    }

    private class RecordingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<LogEntry> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new ForwardingLogger(categoryName, Entries);

        public void Dispose()
        {
        }

        private class ForwardingLogger(string category, ConcurrentQueue<LogEntry> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                entries.Enqueue(new LogEntry(category, logLevel, formatter(state, exception), exception));
            }
        }
    }
}
