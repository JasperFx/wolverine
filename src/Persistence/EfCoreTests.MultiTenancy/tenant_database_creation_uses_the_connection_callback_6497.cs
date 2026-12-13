using System.Collections.Concurrent;
using System.Security;
using IntegrationTests;
using JasperFx;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SharedPersistenceModels.Items;
using Shouldly;
using Wolverine;
using Wolverine.EntityFrameworkCore;
using Wolverine.EntityFrameworkCore.Internals;
using Wolverine.SqlServer;

namespace EfCoreTests.MultiTenancy;

/// <summary>
///     GH-6497. EF Core tenancy creates a missing SQL Server tenant database through Weasel's
///     <c>SqlServerMigrator.EnsureDatabaseExistsAsync</c>, which opens connections of its own from connection strings it
///     derives: the admin connection to <c>master</c>, the re-check after a failed <c>CREATE DATABASE</c> and the wait for
///     the new database. Wolverine hands the SQL Server persistence's <c>ConfigureConnections()</c> callback to that
///     migrator (Weasel 10.0.3's <c>SqlServerMigrator.ConfigureConnection</c>, weasel#936).
///     As in GH-6397's tests, the connection strings carry no login and the callback supplies it as a
///     <see cref="SqlCredential" />, the way an application sets <see cref="SqlConnection.AccessTokenCallback" />. A
///     connection the callback skipped cannot log in, so the database is never created.
/// </summary>
[Collection("multi-tenancy")]
public class tenant_database_creation_uses_the_connection_callback_6497 : IAsyncLifetime
{
    private const string SchemaName = "gh6497";

    private readonly SqlCredential _credential = credential();
    private readonly string _databaseName = "gh6497_" + Guid.NewGuid().ToString("N")[..10];

    // The database of every connection the callback configured
    private readonly ConcurrentBag<string> _configuredDatabases = new();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        SqlConnection.ClearAllPools();

        await using var conn = new SqlConnection(Servers.SqlServerConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            $"IF DB_ID('{_databaseName}') IS NOT NULL BEGIN ALTER DATABASE [{_databaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_databaseName}]; END";
        await cmd.ExecuteNonQueryAsync();
    }

    private static SqlCredential credential()
    {
        var builder = new SqlConnectionStringBuilder(Servers.SqlServerConnectionString);
        var password = new SecureString();
        foreach (var c in builder.Password) password.AppendChar(c);
        password.MakeReadOnly();

        return new SqlCredential(builder.UserID, password);
    }

    private static string withoutLogin(string connectionString, string? database = null)
    {
        var builder = new SqlConnectionStringBuilder(connectionString);
        builder.Remove("User ID");
        builder.Remove("Password");
        if (database != null) builder.InitialCatalog = database;
        return builder.ConnectionString;
    }

    private void configure(SqlConnection connection)
    {
        _configuredDatabases.Add(new SqlConnectionStringBuilder(connection.ConnectionString).InitialCatalog);
        connection.Credential = _credential;
    }

    // The application logs its own DbContext connections in the same way
    private SqlConnection loggedIn(string connectionString)
    {
        return new SqlConnection(connectionString) { Credential = _credential };
    }

    private async Task<bool> databaseExistsAsync()
    {
        await using var conn = new SqlConnection(Servers.SqlServerConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT DB_ID(@name)";
        cmd.Parameters.AddWithValue("name", _databaseName);
        return await cmd.ExecuteScalarAsync() is not (null or DBNull);
    }

    [Fact]
    public async Task ensure_database_exists_runs_the_callback_on_the_connections_the_migrator_opens()
    {
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery();
                opts.PersistMessagesWithSqlServer(withoutLogin(Servers.SqlServerConnectionString), SchemaName)
                    .ConfigureConnections(configure);
            }).StartAsync(TestContext.Current.CancellationToken);

        var options = new DbContextOptionsBuilder<ItemsDbContext>()
            .UseSqlServer(loggedIn(withoutLogin(Servers.SqlServerConnectionString, _databaseName)))
            .Options;
        await using var context = new ItemsDbContext(options);

        await host.Services.EnsureDatabaseExistsAsync(context, TestContext.Current.CancellationToken);

        (await databaseExistsAsync()).ShouldBeTrue();

        // The wait for the new database to accept logins went through the callback, and so did the admin connection to
        // master, or CREATE DATABASE could not have run
        _configuredDatabases.ShouldContain(_databaseName);

        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task creating_a_missing_tenant_database_runs_the_callback()
    {
        // Built, not started: a started host checks the tenant's message storage, and its database does not exist yet
        using var host = Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery();

                opts.PersistMessagesWithSqlServer(withoutLogin(Servers.SqlServerConnectionString), SchemaName)
                    .ConfigureConnections(configure)
                    .RegisterStaticTenants(tenants =>
                        tenants.Register("gh6497", withoutLogin(Servers.SqlServerConnectionString, _databaseName)));

                opts.Services.AddDbContextWithWolverineManagedMultiTenancy<ItemsDbContext>(
                    (builder, connectionString, _) => builder.UseSqlServer(loggedIn(connectionString.Value)),
                    AutoCreate.None);
            }).Build();

        var builder = host.Services.GetRequiredService<IDbContextBuilder<ItemsDbContext>>();
        await builder.EnsureAllDatabasesAreCreatedAsync();

        (await databaseExistsAsync()).ShouldBeTrue();
        _configuredDatabases.ShouldContain(_databaseName);
    }

    [Fact]
    public async Task the_callback_runs_on_the_admin_connection_when_the_connection_string_has_a_login()
    {
        // A marker callback that leaves the login in the connection string alone. The main message store lives in
        // master too, so the EF Core connection string gets an application name of its own, which the admin connection
        // Weasel derives from it keeps
        var applicationName = "gh6497-" + Guid.NewGuid().ToString("N")[..8];
        var markers = new ConcurrentBag<(string Database, string ApplicationName)>();

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery();
                opts.PersistMessagesWithSqlServer(Servers.SqlServerConnectionString, SchemaName)
                    .ConfigureConnections(c =>
                    {
                        var builder = new SqlConnectionStringBuilder(c.ConnectionString);
                        markers.Add((builder.InitialCatalog, builder.ApplicationName));
                    });
            }).StartAsync(TestContext.Current.CancellationToken);

        var connectionString = new SqlConnectionStringBuilder(Servers.SqlServerConnectionString)
        {
            InitialCatalog = _databaseName,
            ApplicationName = applicationName
        }.ConnectionString;

        var options = new DbContextOptionsBuilder<ItemsDbContext>().UseSqlServer(connectionString).Options;
        await using var context = new ItemsDbContext(options);

        await host.Services.EnsureDatabaseExistsAsync(context, TestContext.Current.CancellationToken);

        (await databaseExistsAsync()).ShouldBeTrue();
        markers.ShouldContain(("master", applicationName));
        markers.ShouldContain((_databaseName, applicationName));

        await host.StopAsync(TestContext.Current.CancellationToken);
    }
}
