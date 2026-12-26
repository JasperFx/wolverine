using System.Collections.Concurrent;
using System.Reflection;
using Raven.Client.Documents;
using Raven.Client.ServerWide.Operations;
using RavenDbTests;
using Xunit.v3;

[assembly: ReleaseRavenTestDatabases]

namespace RavenDbTests;

/// <summary>
/// Keeps the number of live databases in the embedded test server bounded. Every database it holds keeps files open
/// (an in-memory Voron environment still backs itself with scratch files, one set for the documents and one for each
/// index), and on macOS .NET caps the server process at 10,240 open files. With several hundred databases left alive
/// until the process exits, the suite sat just under that cap, and one more index per database (the static inbox
/// index) pushed the last tests into EMFILE.
///
/// So a database <see cref="DatabaseFixture.StartRavenStore" /> hands out during a test is deleted shortly after that
/// test, in the background. That keeps GH-6162's fix: nothing is deleted at teardown, and nothing waits on a delete
/// at the end of the run, so the host still exits right after its last test. A delete still pending at exit dies with
/// the embedded server, which runs in memory anyway. A database handed out outside a test, to a class or collection
/// fixture, is left alone, as before.
/// </summary>
internal static class RavenTestDatabases
{
    // The test class, and the hosts it disposes, may still be shutting down when the After hook runs. Give them time
    // to stop before the database goes, so a host's shutdown doesn't trip over a missing database
    private static readonly TimeSpan ReleaseDelay = TimeSpan.FromSeconds(5);

    private static readonly ConcurrentDictionary<string, ConcurrentBag<string>> _byTest = new();
    private static readonly object _adminLock = new();
    private static IDocumentStore? _admin;

    public static void ReleaseAfterThisTest(IDocumentStore store)
    {
        var test = TestContext.Current.Test?.UniqueID;
        if (test == null) return;

        adminFor(store);
        _byTest.GetOrAdd(test, _ => new ConcurrentBag<string>()).Add(store.Database);
    }

    public static void Release(string testId)
    {
        if (!_byTest.TryRemove(testId, out var databases) || _admin == null) return;

        var admin = _admin;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(ReleaseDelay);
                await admin.Maintenance.Server.SendAsync(new DeleteDatabasesOperation(
                    new DeleteDatabasesOperation.Parameters
                    {
                        DatabaseNames = databases.Distinct().ToArray(),
                        HardDelete = true,
                        TimeToWaitForConfirmation = TimeSpan.FromSeconds(30)
                    }));
            }
            catch
            {
                // Best effort: a test that disposed its own store already deleted its database, and anything left
                // goes away with the embedded server at exit
            }
        });
    }

    // One store for the server-wide deletes, so they don't depend on whether the test disposed its own store
    private static void adminFor(IDocumentStore store)
    {
        if (_admin != null) return;
        lock (_adminLock)
        {
            _admin ??= new DocumentStore { Urls = store.Urls }.Initialize();
        }
    }
}

[AttributeUsage(AttributeTargets.Assembly)]
public sealed class ReleaseRavenTestDatabasesAttribute : BeforeAfterTestAttribute
{
    public override void After(MethodInfo methodUnderTest, IXunitTest test)
    {
        RavenTestDatabases.Release(test.UniqueID);
    }
}
