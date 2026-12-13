using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.RDBMS;
using Wolverine.Sqlite;
using Wolverine.Tracking;
using Xunit;

namespace SqliteTests.Sagas;

/// <summary>
/// GH-6492: the saga diagnostics read a lightweight SQLite saga by an identity given either as the saga's own id type
/// or as its string form. SQLite keeps a Guid id as TEXT and an int or long id as INTEGER, and binds the string form.
/// </summary>
public class saga_diagnostics_typed_ids_6492 : SqliteContext, IAsyncLifetime
{
    private SqliteTestDatabase _database = null!;
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _database = Servers.CreateDatabase(nameof(saga_diagnostics_typed_ids_6492));

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType<GuidDiag6492Saga>()
                    .IncludeType<IntDiag6492Saga>()
                    .IncludeType<LongDiag6492Saga>();

                opts.AddSagaType<GuidDiag6492Saga>();
                opts.AddSagaType<IntDiag6492Saga>();
                opts.AddSagaType<LongDiag6492Saga>();

                opts.PersistMessagesWithSqlite(_database.ConnectionString);
                opts.Services.AddResourceSetupOnStartup();
                opts.PublishAllMessages().Locally();
            })
            .StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
        _database.Dispose();
    }

    [Fact]
    public async Task read_a_guid_keyed_saga_by_its_guid()
    {
        var id = Guid.NewGuid();
        await _host.InvokeMessageAndWaitAsync(new StartGuidDiag6492(id, "guid"));

        var state = await _host.GetRuntime().SagaStorage
            .ReadSagaAsync(typeof(GuidDiag6492Saga).FullName!, id, CancellationToken.None);

        state.ShouldNotBeNull();
        state.Identity.ShouldBe(id);
        state.State.GetProperty("Note").GetString().ShouldBe("guid");
    }

    [Fact]
    public async Task read_a_guid_keyed_saga_by_its_string_form()
    {
        var id = Guid.NewGuid();
        await _host.InvokeMessageAndWaitAsync(new StartGuidDiag6492(id, "guid as text"));

        var state = await _host.GetRuntime().SagaStorage
            .ReadSagaAsync(typeof(GuidDiag6492Saga).FullName!, id.ToString(), CancellationToken.None);

        state.ShouldNotBeNull();
        state.Identity.ShouldBe(id);
        state.State.GetProperty("Note").GetString().ShouldBe("guid as text");
    }

    [Fact]
    public async Task a_missing_guid_keyed_saga_reads_as_null()
    {
        var state = await _host.GetRuntime().SagaStorage
            .ReadSagaAsync(typeof(GuidDiag6492Saga).FullName!, Guid.NewGuid(), CancellationToken.None);

        state.ShouldBeNull();
    }

    [Fact]
    public async Task an_identity_that_is_not_a_guid_reads_as_null_for_a_guid_keyed_saga()
    {
        var state = await _host.GetRuntime().SagaStorage
            .ReadSagaAsync(typeof(GuidDiag6492Saga).FullName!, "not-a-guid", CancellationToken.None);

        state.ShouldBeNull();
    }

    [Fact]
    public async Task read_an_int_keyed_saga_by_its_int_and_its_string_form()
    {
        var id = Random.Shared.Next(1, int.MaxValue);
        await _host.InvokeMessageAndWaitAsync(new StartIntDiag6492(id, "int"));

        var storage = _host.GetRuntime().SagaStorage;

        var byInt = await storage.ReadSagaAsync(typeof(IntDiag6492Saga).FullName!, id, CancellationToken.None);
        byInt.ShouldNotBeNull();
        byInt.Identity.ShouldBe(id);
        byInt.State.GetProperty("Note").GetString().ShouldBe("int");

        var byText = await storage.ReadSagaAsync(typeof(IntDiag6492Saga).FullName!, id.ToString(), CancellationToken.None);
        byText.ShouldNotBeNull();
        byText.Identity.ShouldBe(id);
    }

    [Fact]
    public async Task read_a_long_keyed_saga_by_its_long_and_its_string_form()
    {
        var id = Random.Shared.NextInt64(int.MaxValue + 1L, long.MaxValue);
        await _host.InvokeMessageAndWaitAsync(new StartLongDiag6492(id, "long"));

        var storage = _host.GetRuntime().SagaStorage;

        var byLong = await storage.ReadSagaAsync(typeof(LongDiag6492Saga).FullName!, id, CancellationToken.None);
        byLong.ShouldNotBeNull();
        byLong.Identity.ShouldBe(id);
        byLong.State.GetProperty("Note").GetString().ShouldBe("long");

        var byText = await storage.ReadSagaAsync(typeof(LongDiag6492Saga).FullName!, id.ToString(), CancellationToken.None);
        byText.ShouldNotBeNull();
        byText.Identity.ShouldBe(id);
    }

    [Fact]
    public async Task an_int_given_for_a_long_keyed_saga_still_reads_it()
    {
        var id = (long)Random.Shared.Next(1, int.MaxValue);
        await _host.InvokeMessageAndWaitAsync(new StartLongDiag6492(id, "small long"));

        var state = await _host.GetRuntime().SagaStorage
            .ReadSagaAsync(typeof(LongDiag6492Saga).FullName!, (int)id, CancellationToken.None);

        state.ShouldNotBeNull();
        state.Identity.ShouldBe(id);
    }
}

public record StartGuidDiag6492(Guid Id, string Note);

public record StartIntDiag6492(int Id, string Note);

public record StartLongDiag6492(long Id, string Note);

public class GuidDiag6492Saga : Saga
{
    public Guid Id { get; set; }
    public string Note { get; set; } = "";

    public static GuidDiag6492Saga Start(StartGuidDiag6492 cmd) => new() { Id = cmd.Id, Note = cmd.Note };
}

public class IntDiag6492Saga : Saga
{
    public int Id { get; set; }
    public string Note { get; set; } = "";

    public static IntDiag6492Saga Start(StartIntDiag6492 cmd) => new() { Id = cmd.Id, Note = cmd.Note };
}

public class LongDiag6492Saga : Saga
{
    public long Id { get; set; }
    public string Note { get; set; } = "";

    public static LongDiag6492Saga Start(StartLongDiag6492 cmd) => new() { Id = cmd.Id, Note = cmd.Note };
}
