using IntegrationTests;
using JasperFx.Resources;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Wolverine;
using Wolverine.Persistence.Sagas;
using Wolverine.Postgresql;
using Wolverine.Tracking;

namespace PostgresqlTests.Sagas;

// GH-6203: the lightweight saga storage refuses a saga without an id with its own exception type, which links to its
// page in the error reference, and is still an ArgumentOutOfRangeException as it always was
public class lightweight_saga_storage_without_an_id_6203
{
    private const string SchemaName = "saga_6203";

    [Fact]
    public async Task a_saga_started_without_an_id_is_refused_with_the_specific_exception()
    {
        await using (var conn = new NpgsqlConnection(Servers.PostgresConnectionString))
        {
            await conn.OpenAsync(TestContext.Current.CancellationToken);
            await conn.DropSchemaAsync(SchemaName, TestContext.Current.CancellationToken);
        }

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType<IdlessSaga6203>();
                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, SchemaName);
                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync(TestContext.Current.CancellationToken);

        var ex = await Should.ThrowAsync<LightweightSagaStorageException>(
            () => host.InvokeMessageAndWaitAsync(new StartIdlessSaga6203()));

        ex.ShouldBeAssignableTo<ArgumentOutOfRangeException>();
        ex.ParamName.ShouldBe("saga");
        ex.HelpLink.ShouldBe(WolverineErrorReference.For("lightweight-saga-storage-exception"));
        ex.Message.ShouldContain(LightweightSagaStorageException.MissingIdMessage);
        ex.Message.ShouldEndWith("See " + ex.HelpLink);

        await host.StopAsync(TestContext.Current.CancellationToken);
    }
}

public record StartIdlessSaga6203;

public class IdlessSaga6203 : Saga
{
    public Guid Id { get; set; }

    // Never given an id
    public static IdlessSaga6203 Start(StartIdlessSaga6203 command) => new();
}
