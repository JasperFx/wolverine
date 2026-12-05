using Wolverine.Persistence.Durability.ScheduledMessageManagement;
using Xunit;

namespace CoreTests.Persistence;

/// <summary>
/// GH-6187. The default TryCancelAsync / TryRescheduleAsync of IScheduledMessages, which a store without its own
/// one-statement version (RavenDb, CosmosDb, anything outside Wolverine) falls back to: read the matches, change the
/// waiting ones by id, and count the due ones as too late
/// </summary>
public class ScheduledMessageChangesFallbackTests
{
    private readonly FakeScheduledMessages theStore = new();
    private readonly DateTimeOffset theNow = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

    public ScheduledMessageChangesFallbackTests()
    {
        theStore.Add("booking/1", theNow.AddHours(1));
        theStore.Add("booking/1", theNow.AddHours(2));
        theStore.Add("booking/1", theNow.AddMinutes(-1));
        theStore.Add("booking/2", theNow.AddHours(1));
    }

    [Fact]
    public async Task cancel_only_the_waiting_ones()
    {
        IScheduledMessages store = theStore;
        var result = await store.TryCancelAsync(new ScheduledMessageQuery { GroupId = "booking/1" }, theNow,
            TestContext.Current.CancellationToken);

        result.Cancelled.ShouldBe(2);
        result.TooLate.ShouldBe(1);

        theStore.Messages.Count(x => x.GroupId == "booking/1").ShouldBe(1);
        theStore.Messages.Count(x => x.GroupId == "booking/2").ShouldBe(1);
    }

    [Fact]
    public async Task reschedule_only_the_waiting_ones()
    {
        IScheduledMessages store = theStore;
        var newTime = theNow.AddDays(1);
        var result = await store.TryRescheduleAsync(new ScheduledMessageQuery { GroupId = "booking/1" }, newTime,
            theNow, TestContext.Current.CancellationToken);

        result.Rescheduled.ShouldBe(2);
        result.TooLate.ShouldBe(1);
        theStore.Messages.Count(x => x.ScheduledTime == newTime).ShouldBe(2);
    }

    [Fact]
    public async Task an_empty_query_is_refused()
    {
        IScheduledMessages store = theStore;
        await Should.ThrowAsync<ArgumentException>(() =>
            store.TryCancelAsync(new ScheduledMessageQuery(), theNow, TestContext.Current.CancellationToken));
    }

    public class FakeScheduledMessages : IScheduledMessages
    {
        public readonly List<ScheduledMessageSummary> Messages = new();

        public void Add(string groupId, DateTimeOffset time)
        {
            Messages.Add(new ScheduledMessageSummary { Id = Guid.NewGuid(), GroupId = groupId, ScheduledTime = time });
        }

        private IEnumerable<ScheduledMessageSummary> matching(ScheduledMessageQuery query)
        {
            return Messages
                .Where(x => query.GroupId == null || x.GroupId == query.GroupId)
                .Where(x => query.MessageIds.Length == 0 || query.MessageIds.Contains(x.Id));
        }

        public Task<ScheduledMessageResults> QueryAsync(ScheduledMessageQuery query, CancellationToken token)
        {
            var list = matching(query).ToList();
            return Task.FromResult(new ScheduledMessageResults { Messages = list, TotalCount = list.Count });
        }

        public Task CancelAsync(ScheduledMessageQuery query, CancellationToken token)
        {
            foreach (var message in matching(query).ToArray()) Messages.Remove(message);
            return Task.CompletedTask;
        }

        public Task RescheduleAsync(Guid envelopeId, DateTimeOffset newExecutionTime, CancellationToken token)
        {
            foreach (var message in Messages.Where(x => x.Id == envelopeId)) message.ScheduledTime = newExecutionTime;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<ScheduledMessageCount>> SummarizeAsync(string serviceName, CancellationToken token)
        {
            return Task.FromResult<IReadOnlyList<ScheduledMessageCount>>([]);
        }
    }
}
