using JsonFileMessageStore;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.ComplianceTests.DestinationIsolation;
using Wolverine.ComplianceTests.Scheduling;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime.Agents;
using Wolverine.Transports.Tcp;
using Wolverine.Util;
using Xunit;

namespace ExtendingWolverine.Tests;

#region sample_json_file_message_store_compliance

public class json_file_message_store_compliance : MessageStoreCompliance, IDisposable
{
    private readonly JsonFileStorage _storage = new();

    // Otherwise the tests for some of the batched operations are skipped
    protected override bool runsInboxBatchCompliance => true;

    // This store keeps no actor registry, so the actors_* tests are skipped for it
    public override bool SupportsActorRegistry => false;

    protected virtual MessageIdentity Identity => MessageIdentity.IdOnly;

    public override Task<IHost> BuildCleanHost()
    {
        return Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.MessageIdentity = Identity;

                opts.PersistMessagesWithJsonFile(_storage.FilePath);

                opts.ListenAtPort(PortFinder.GetAvailablePort()).UseDurableInbox();
            }).StartAsync();
    }

    public void Dispose() => _storage.Dispose();
}

// And everything again with the other way to identify a message
public class json_file_message_store_compliance_with_id_and_destination : json_file_message_store_compliance
{
    protected override MessageIdentity Identity => MessageIdentity.IdAndDestination;
}

#endregion

public class json_file_node_persistence_compliance : NodePersistenceCompliance, IDisposable
{
    private readonly JsonFileStorage _storage = new();

    protected override Task<IMessageStore> buildCleanMessageStore() => Task.FromResult<IMessageStore>(buildStore());

    private JsonFileMessageStore.JsonFileMessageStore buildStore() =>
        new(new JsonFileDatabase(_storage.FilePath), new WolverineOptions(), TimeProvider.System);

    [Fact]
    public async Task nodes_that_start_at_once_get_numbers_of_their_own()
    {
        var numbers = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() =>
            buildStore().PersistAsync(new WolverineNode { NodeId = Guid.NewGuid() }, CancellationToken.None))));

        numbers.Order().ShouldBe(Enumerable.Range(1, 20));
    }

    [Fact]
    public async Task only_one_node_can_be_the_leader()
    {
        var one = buildStore();
        var two = buildStore();

        (await one.TryAttainLeadershipLockAsync(CancellationToken.None)).ShouldBeTrue();
        (await two.TryAttainLeadershipLockAsync(CancellationToken.None)).ShouldBeFalse();
        (await two.HasLeadershipLockAsync(CancellationToken.None)).ShouldBeFalse();

        await one.ReleaseLeadershipLockAsync();
        (await two.TryAttainLeadershipLockAsync(CancellationToken.None)).ShouldBeTrue();
        (await one.HasLeadershipLockAsync(CancellationToken.None)).ShouldBeFalse();
    }

    public void Dispose() => _storage.Dispose();
}

public class json_file_dead_letter_admin_compliance : DeadLetterAdminCompliance, IDisposable
{
    private readonly JsonFileStorage _storage = new();

    public json_file_dead_letter_admin_compliance(ITestOutputHelper output) : base(output)
    {
    }

    public override Task<IHost> BuildCleanHost()
    {
        return Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.PersistMessagesWithJsonFile(_storage.FilePath);

                // These tests look at the Replayable flag, which the durability agent would act upon
                opts.Durability.ScheduledJobFirstExecution = TimeSpan.FromHours(1);
            }).StartAsync();
    }

    public void Dispose() => _storage.Dispose();
}

public class json_file_scheduled_job_compliance : ScheduledJobCompliance, IDisposable
{
    private readonly JsonFileStorage _storage = new();

    public override void ConfigurePersistence(WolverineOptions opts)
    {
        opts.PersistMessagesWithJsonFile(_storage.FilePath);
        opts.UseTcpForControlEndpoint();
    }

    public void Dispose() => _storage.Dispose();
}

public class json_file_dead_letter_failure_group_compliance : DeadLetterFailureGroupCompliance, IDisposable
{
    private readonly JsonFileStorage _storage = new();

    public override Task<IHost> BuildCleanHost()
    {
        return Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.PersistMessagesWithJsonFile(_storage.FilePath);
                opts.Durability.ScheduledJobFirstExecution = TimeSpan.FromHours(1);
            }).StartAsync();
    }

    protected override Task clearFailureGroupsAsync()
    {
        return new JsonFileDatabase(_storage.FilePath).TransactAsync(data =>
        {
            foreach (var row in data.DeadLetters) row.FailureGroup = row.FailureTitle = null;
        });
    }

    protected override Task clearFailedAtAsync()
    {
        // This store always knows when a message failed. The tests only want the fall back to SentAt
        return new JsonFileDatabase(_storage.FilePath).TransactAsync(data =>
        {
            foreach (var row in data.DeadLetters) row.FailedAt = row.ToDeadLetter().SentAt;
        });
    }

    public void Dispose() => _storage.Dispose();
}

public class json_file_scheduled_message_query_compliance : ScheduledMessageQueryCompliance, IDisposable
{
    private readonly JsonFileStorage _storage = new();
    protected override void configureStorage(WolverineOptions opts) => opts.PersistMessagesWithJsonFile(_storage.FilePath);
    public void Dispose() => _storage.Dispose();
}

public class json_file_scheduled_message_cancellation_compliance : ScheduledMessageCancellationCompliance, IDisposable
{
    private readonly JsonFileStorage _storage = new();
    protected override void configureStorage(WolverineOptions opts) => opts.PersistMessagesWithJsonFile(_storage.FilePath);
    public void Dispose() => _storage.Dispose();
}

public class json_file_outbox_recovery_ownership_compliance : OutboxRecoveryOwnershipCompliance, IDisposable
{
    private readonly JsonFileStorage _storage = new();
    protected override void configureStorage(WolverineOptions opts) => opts.PersistMessagesWithJsonFile(_storage.FilePath);
    public void Dispose() => _storage.Dispose();
}
