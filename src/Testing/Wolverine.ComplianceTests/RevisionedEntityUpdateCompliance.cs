using JasperFx;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Persistence;
using Wolverine.Tracking;
using Xunit;

namespace Wolverine.ComplianceTests;

/// <summary>
///     A plain document, not a saga, that opts into numeric revisions
/// </summary>
public class RevisionedCounter : IRevisioned
{
    public Guid Id { get; set; }
    public int Version { get; set; }
    public int Count { get; set; }
    public string? Label { get; set; }
}

public record CreateRevisionedCounter(Guid Id);

/// <summary>
///     <paramref name="RaceWithAnotherWriter" /> makes the handler let another session write the same document
///     between its own load and its commit, the way two handlers on two queues would
/// </summary>
public record IncrementRevisionedCounter(Guid Id, bool RaceWithAnotherWriter = false);

/// <summary>
///     GH-6067: handled by a method that returns <see cref="IStorageAction{T}" />, because one branch writes nothing
/// </summary>
public record RelabelRevisionedCounter(Guid Id, string Label, bool RaceWithAnotherWriter = false);

/// <summary>
///     The competing writer, through the store's own API: loads the counter in a session of its own, adds
///     <see cref="Bump" /> to its count and commits at the next revision
/// </summary>
public interface IRevisionedCounterRacer
{
    const int Bump = 100;

    Task WriteAsync(Guid id);
}

public class RevisionedCounterHandler
{
    public static Insert<RevisionedCounter> Handle(CreateRevisionedCounter command)
        => Storage.Insert(new RevisionedCounter { Id = command.Id });

    // The shape from GH-6035: [Entity] loads the document, Update<T> writes it back
    public static async Task<Update<RevisionedCounter>> Handle(IncrementRevisionedCounter command,
        [Entity] RevisionedCounter counter, IRevisionedCounterRacer racer)
    {
        if (command.RaceWithAnotherWriter)
        {
            await racer.WriteAsync(counter.Id);
        }

        counter.Count++;
        return Storage.Update(counter);
    }

    // The shape from GH-6067 (the ShipmentTracking CarrierScanHandler): an IStorageAction<T> return value, so
    // the write goes through the store's runtime StorageActionApplier rather than a compiled update frame
    public static async Task<IStorageAction<RevisionedCounter>> Handle(RelabelRevisionedCounter command,
        [Entity] RevisionedCounter counter, IRevisionedCounterRacer racer)
    {
        if (counter.Label == command.Label) return Storage.Nothing<RevisionedCounter>();

        if (command.RaceWithAnotherWriter)
        {
            await racer.WriteAsync(counter.Id);
        }

        counter.Label = command.Label;
        return Storage.Update(counter);
    }
}

/// <summary>
///     GH-6035. An <see cref="IRevisioned" /> document loaded with <c>[Entity]</c> and written back as an
///     <c>Update&lt;T&gt;</c> return value compiles, is updated at the next revision, and loses to a writer that
///     got there first with the store's <see cref="ConcurrencyException" />, on every document store. GH-6067:
///     the same holds when the update arrives as an <see cref="IStorageAction{T}" /> return value.
/// </summary>
public abstract class RevisionedEntityUpdateCompliance : IAsyncLifetime
{
    protected IHost Host { get; private set; } = null!;

    /// <summary>
    ///     Configure the document store under test and register its <see cref="IRevisionedCounterRacer" />. The
    ///     handler discovery is already restricted to <see cref="RevisionedCounterHandler" />, and the host runs in
    ///     Solo mode.
    /// </summary>
    protected abstract void ConfigureStorage(WolverineOptions opts);

    /// <summary>Read the counter back through the store's own API</summary>
    protected abstract Task<RevisionedCounter?> LoadAsync(Guid id);

    public async ValueTask InitializeAsync()
    {
        Host = await Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(RevisionedCounterHandler));
                opts.Durability.Mode = DurabilityMode.Solo;
                ConfigureStorage(opts);
            }).StartAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await Host.StopAsync();
        Host.Dispose();
        await CleanUpAsync();
    }

    /// <summary>Release anything <see cref="ConfigureStorage" /> created, such as a SQLite database file.</summary>
    protected virtual ValueTask CleanUpAsync() => ValueTask.CompletedTask;

    [Fact]
    public void the_chain_compiles_and_its_update_frame_does_not_depend_on_the_saga_load()
    {
        // Compiles the chain now, which is what failed with CS0103 before the fix
        Host.CompileHandlersFor<RevisionedCounterHandler>();

        var code = Host.GetRuntime().Handlers.ChainFor<IncrementRevisionedCounter>()!.SourceCode!;
        code.ShouldContain("UpdateRevision(");
        code.ShouldNotContain("expectedSagaRevision");
    }

    [Fact]
    public async Task updates_the_document_at_the_next_revision()
    {
        var id = Guid.NewGuid();

        await Host.InvokeMessageAndWaitAsync(new CreateRevisionedCounter(id));
        var created = (await LoadAsync(id))!;
        created.Version.ShouldBe(1);

        await Host.InvokeMessageAndWaitAsync(new IncrementRevisionedCounter(id));
        await Host.InvokeMessageAndWaitAsync(new IncrementRevisionedCounter(id));

        var counter = (await LoadAsync(id))!;
        counter.Count.ShouldBe(2);
        counter.Version.ShouldBe(3);
    }

    [Fact]
    public async Task a_stale_revision_fails_with_the_stores_concurrency_exception_and_keeps_the_winner()
    {
        var id = Guid.NewGuid();
        await Host.InvokeMessageAndWaitAsync(new CreateRevisionedCounter(id));

        var exception = await Should.ThrowAsync<Exception>(() =>
            Host.MessageBus().InvokeAsync(new IncrementRevisionedCounter(id, RaceWithAnotherWriter: true),
                TestContext.Current.CancellationToken));

        (exception as ConcurrencyException ?? exception.InnerException as ConcurrencyException).ShouldNotBeNull(
            $"Expected a {nameof(ConcurrencyException)} but got {exception}");

        // The competing writer's change survived; the stale write did not land on top of it
        var counter = (await LoadAsync(id))!;
        counter.Count.ShouldBe(IRevisionedCounterRacer.Bump);
        counter.Version.ShouldBe(2);
    }

    [Fact]
    public async Task a_storage_action_update_writes_the_document_at_the_next_revision()
    {
        var id = Guid.NewGuid();
        await Host.InvokeMessageAndWaitAsync(new CreateRevisionedCounter(id));

        // Threw ConcurrencyException on Polecat and Fisher before GH-6067
        await Host.InvokeMessageAndWaitAsync(new RelabelRevisionedCounter(id, "Chicago"));
        var relabeled = (await LoadAsync(id))!;
        relabeled.Label.ShouldBe("Chicago");
        relabeled.Version.ShouldBe(2);

        await Host.InvokeMessageAndWaitAsync(new RelabelRevisionedCounter(id, "Denver"));
        var counter = (await LoadAsync(id))!;
        counter.Label.ShouldBe("Denver");
        counter.Version.ShouldBe(3);
    }

    [Fact]
    public async Task a_storage_action_nothing_leaves_the_document_and_its_revision_alone()
    {
        var id = Guid.NewGuid();
        await Host.InvokeMessageAndWaitAsync(new CreateRevisionedCounter(id));
        await Host.InvokeMessageAndWaitAsync(new RelabelRevisionedCounter(id, "Chicago"));

        // Same label, so the handler returns Storage.Nothing<T>()
        await Host.InvokeMessageAndWaitAsync(new RelabelRevisionedCounter(id, "Chicago"));

        var counter = (await LoadAsync(id))!;
        counter.Label.ShouldBe("Chicago");
        counter.Version.ShouldBe(2);
    }

    [Fact]
    public async Task a_storage_action_update_at_a_stale_revision_fails_and_keeps_the_winner()
    {
        var id = Guid.NewGuid();
        await Host.InvokeMessageAndWaitAsync(new CreateRevisionedCounter(id));

        var exception = await Should.ThrowAsync<Exception>(() =>
            Host.MessageBus().InvokeAsync(new RelabelRevisionedCounter(id, "Chicago", RaceWithAnotherWriter: true),
                TestContext.Current.CancellationToken));

        (exception as ConcurrencyException ?? exception.InnerException as ConcurrencyException).ShouldNotBeNull(
            $"Expected a {nameof(ConcurrencyException)} but got {exception}");

        // The competing writer's change survived; the stale write did not land on top of it
        var counter = (await LoadAsync(id))!;
        counter.Count.ShouldBe(IRevisionedCounterRacer.Bump);
        counter.Label.ShouldBeNull();
        counter.Version.ShouldBe(2);
    }
}
