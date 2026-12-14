using System.Reflection;
using ImTools;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Xunit;

namespace CoreTests.Persistence;

/// <summary>
/// GH-6526. The per-tenant message store registries were updated read-then-write with no lock or CAS: concurrent first
/// lookups built a store each and leaked all but one, a refresh could put a deregistered tenant back, and a lookup could
/// put an evicted tenant's store back into MultiTenantedMessageStore's cache. TenantedStoreCache is what the PostgreSQL,
/// SQL Server, MySQL, Oracle and SQLite tenancies build their stores through now.
/// </summary>
public class tenant_store_registry_races_6526
{
    private readonly RemovedTenants theRemovedTenants = new(new DurabilitySettings());

    [Fact]
    public async Task concurrent_first_lookups_build_one_store_and_hand_everyone_that_one()
    {
        var cache = new TenantedStoreCache<TrackedStore>(theRemovedTenants);
        var builds = 0;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var lookups = Enumerable.Range(0, 16).Select(_ => Task.Run(async () =>
            await cache.FindOrBuildAsync("one", async () =>
            {
                Interlocked.Increment(ref builds);
                await release.Task;
                return new TrackedStore();
            }))).ToArray();

        // Every lookup is in flight before the one build can finish
        await Task.Delay(100, TestContext.Current.CancellationToken);
        release.SetResult();

        var stores = await Task.WhenAll(lookups);

        builds.ShouldBe(1);
        stores.Distinct().Count().ShouldBe(1);
        cache.TryFind("one", out var cached).ShouldBeTrue();
        cached.ShouldBeSameAs(stores[0]);
    }

    [Fact]
    public async Task a_store_built_for_a_tenant_removed_meanwhile_is_disposed_and_refused()
    {
        var cache = new TenantedStoreCache<TrackedStore>(theRemovedTenants);
        var building = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var built = new TrackedStore();

        var lookup = cache.FindOrBuildAsync("two", async () =>
        {
            building.SetResult();
            await release.Task;
            return built;
        }).AsTask();

        await building.Task;

        // What WolverineRuntime.DeregisterTenantAsync does
        theRemovedTenants.Add("two");
        cache.RemoveTenant("two");

        release.SetResult();

        await Should.ThrowAsync<RemovedTenantException>(lookup);
        built.Disposed.ShouldBeTrue();
        cache.Contains("two").ShouldBeFalse();
    }

    [Fact]
    public async Task a_refresh_racing_a_removal_does_not_bring_the_tenant_back()
    {
        var cache = new TenantedStoreCache<TrackedStore>(theRemovedTenants);
        var building = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var built = new TrackedStore();

        var refresh = cache.TryBuildAsync("three", async () =>
        {
            building.SetResult();
            await release.Task;
            return built;
        }).AsTask();

        await building.Task;
        theRemovedTenants.Add("three");
        cache.RemoveTenant("three");
        release.SetResult();

        // A refresh never throws for a removed tenant, it just leaves it out
        await refresh;

        built.Disposed.ShouldBeTrue();
        cache.Contains("three").ShouldBeFalse();
        await Should.ThrowAsync<RemovedTenantException>(async () =>
            await cache.FindOrBuildAsync("three", () => new ValueTask<TrackedStore>(new TrackedStore())));
    }

    [Fact]
    public async Task an_eviction_racing_a_lookup_never_leaves_the_store_cached()
    {
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts => opts.Discovery.DisableConventionalDiscovery())
            .StartAsync(TestContext.Current.CancellationToken);

        var runtime = host.GetRuntime();
        var removed = runtime.Options.RemovedTenants;

        var tenantStore = new TrackedStore();
        var source = Substitute.For<ITenantedMessageSource>();
        source.FindAsync(Arg.Any<string>()).Returns(_ =>
            removed.Contains("four") ? throw new RemovedTenantException("four") : new ValueTask<IMessageStore>(tenantStore));

        var store = new MultiTenantedMessageStore(new NullMessageStore(), runtime, source);
        var cacheField = typeof(MultiTenantedMessageStore).GetField("_byTenant", BindingFlags.Instance | BindingFlags.NonPublic)!;

        var resurrected = 0;
        for (var i = 0; i < 5_000; i++)
        {
            removed.Readmit("four");
            using var barrier = new Barrier(2);

            var lookup = new Thread(() =>
            {
                barrier.SignalAndWait();
                try
                {
                    store.GetDatabaseAsync("four").AsTask().GetAwaiter().GetResult();
                }
                catch (RemovedTenantException)
                {
                    // Refused, which is fine
                }
            });

            var eviction = new Thread(() =>
            {
                barrier.SignalAndWait();

                // What WolverineRuntime.DeregisterTenantAsync does to the store
                removed.Add("four");
                store.EvictTenant("four", [tenantStore]);
            });

            lookup.Start();
            eviction.Start();
            lookup.Join();
            eviction.Join();

            var cached = (ImHashMap<string, IMessageStore>)cacheField.GetValue(store)!;
            if (cached.TryFind("four", out _)) resurrected++;
        }

        resurrected.ShouldBe(0, "an evicted tenant's store was cached again");
        removed.Readmit("four");
    }

    [Fact]
    public async Task a_write_for_an_evicted_tenant_does_not_cache_a_resolution_brake_for_it_again()
    {
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts => opts.Discovery.DisableConventionalDiscovery())
            .StartAsync(TestContext.Current.CancellationToken);

        var runtime = host.GetRuntime();
        var removed = runtime.Options.RemovedTenants;

        var source = Substitute.For<ITenantedMessageSource>();
        source.FindAsync(Arg.Any<string>())
            .Returns(ValueTask.FromException<IMessageStore>(new RemovedTenantException("five")));

        var store = new MultiTenantedMessageStore(new NullMessageStore(), runtime, source);

        removed.Add("five");
        store.EvictTenant("five", []);

        // A message for the removed tenant still in flight on a broker
        var envelope = new Envelope { Id = Guid.NewGuid(), TenantId = "five", MessageType = "five" };
        await Should.ThrowAsync<Exception>(async () =>
            await ((IMessageInbox)store).StoreIncomingAsync(envelope));

        var brakes = (ImHashMap<string, TenantWriteBrake>)typeof(MultiTenantedMessageStore)
            .GetField("_resolutionBrakes", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(store)!;
        brakes.TryFind("five", out _).ShouldBeFalse("a deregistered tenant's resolution brake came back");

        removed.Readmit("five");
    }
}

public class TrackedStore : NullMessageStore, IAsyncDisposable
{
    public bool Disposed { get; private set; }

    public new ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }
}
