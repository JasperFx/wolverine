using CoreTests.Runtime;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Wolverine.Persistence;
using Wolverine.Persistence.Durability;
using Xunit;

namespace CoreTests.Persistence;

/// <summary>
/// GH-6864. When the leader ejects a dead node, the main store's <c>DeleteAsync</c> releases the node's rows in the
/// main database (and, for a multi-tenanted main store, its tenant databases). Everything else -- every ancillary
/// store -- is released by <see cref="MessageStoreCollection" /> right after, best-effort, so a database that cannot
/// be reached is left to its orphan sweep and never fails the ejection.
/// </summary>
public class releasing_an_ejected_nodes_rows_in_every_database_6864
{
    private static IMessageStore storeFor(string uri, MessageStoreRole role, IMessageStoreAdmin admin)
    {
        var store = Substitute.For<IMessageStore>();
        store.Uri.Returns(new Uri(uri));
        store.Role.Returns(role);
        store.Admin.Returns(admin);
        return store;
    }

    private static IMessageStoreAdmin healthyAdmin()
    {
        var admin = Substitute.For<IMessageStoreAdmin>();
        admin.ReleaseAllOwnershipAsync(Arg.Any<int>()).Returns(Task.CompletedTask);
        return admin;
    }

    [Fact]
    public async Task releases_in_every_ancillary_store_but_not_again_in_the_main_one()
    {
        var mainAdmin = healthyAdmin();
        var firstAncillaryAdmin = healthyAdmin();
        var secondAncillaryAdmin = healthyAdmin();

        var collection = new MessageStoreCollection(new MockWolverineRuntime(),
        [
            storeFor("wolverinedb://fake/main", MessageStoreRole.Main, mainAdmin),
            storeFor("wolverinedb://fake/ancillary1", MessageStoreRole.Ancillary, firstAncillaryAdmin),
            storeFor("wolverinedb://fake/ancillary2", MessageStoreRole.Ancillary, secondAncillaryAdmin)
        ], []);

        await collection.ReleaseOwnershipOfEjectedNodeAsync(7, NullLogger.Instance);

        await firstAncillaryAdmin.Received(1).ReleaseAllOwnershipAsync(7);
        await secondAncillaryAdmin.Received(1).ReleaseAllOwnershipAsync(7);

        // The main database released the node's rows in the same command that deleted its node row
        await mainAdmin.DidNotReceive().ReleaseAllOwnershipAsync(Arg.Any<int>());
    }

    [Fact]
    public async Task an_unreachable_database_does_not_fail_the_ejection_or_stop_the_others()
    {
        var unreachableAdmin = Substitute.For<IMessageStoreAdmin>();
        unreachableAdmin.ReleaseAllOwnershipAsync(Arg.Any<int>())
            .Returns(Task.FromException(new TimeoutException("could not connect")));

        var reachableAdmin = healthyAdmin();

        var collection = new MessageStoreCollection(new MockWolverineRuntime(),
        [
            storeFor("wolverinedb://fake/main", MessageStoreRole.Main, healthyAdmin()),
            storeFor("wolverinedb://fake/unreachable", MessageStoreRole.Ancillary, unreachableAdmin),
            storeFor("wolverinedb://fake/reachable", MessageStoreRole.Ancillary, reachableAdmin)
        ], []);

        await Should.NotThrowAsync(() => collection.ReleaseOwnershipOfEjectedNodeAsync(7, NullLogger.Instance));

        await reachableAdmin.Received(1).ReleaseAllOwnershipAsync(7);
    }

    [Fact]
    public async Task the_shared_release_never_throws()
    {
        var unreachableAdmin = Substitute.For<IMessageStoreAdmin>();
        unreachableAdmin.ReleaseAllOwnershipAsync(Arg.Any<int>())
            .Returns(Task.FromException(new TimeoutException("could not connect")));
        var reachableAdmin = healthyAdmin();

        // The same helper releases a multi-tenanted main store's tenant databases inside its DeleteAsync
        await Should.NotThrowAsync(() => EjectedNodeRelease.ReleaseAsync(
        [
            storeFor("wolverinedb://fake/tenant1", MessageStoreRole.Tenant, unreachableAdmin),
            storeFor("wolverinedb://fake/tenant2", MessageStoreRole.Tenant, reachableAdmin)
        ], 3, NullLogger.Instance));

        await reachableAdmin.Received(1).ReleaseAllOwnershipAsync(3);
    }
}
