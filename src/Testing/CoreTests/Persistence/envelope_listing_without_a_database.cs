using Shouldly;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Durability.EnvelopeManagement;
using Xunit;

namespace CoreTests.Persistence;

// The outbox and inbox listings that need no database: the paging every store applies, and the store that keeps nothing
public class envelope_listing_without_a_database
{
    [Theory]
    [InlineData(1, 100, 1, 100, 0)]
    [InlineData(3, 25, 3, 25, 50)]
    [InlineData(0, 25, 1, 25, 0)]
    [InlineData(-2, 25, 1, 25, 0)]
    [InlineData(2, 0, 2, 1, 1)]
    [InlineData(2, StoredEnvelopeQuery.MaxPageSize + 1, 2, StoredEnvelopeQuery.MaxPageSize, StoredEnvelopeQuery.MaxPageSize)]
    public void a_page_is_moved_into_bounds(int pageNumber, int pageSize, int expectedPageNumber,
        int expectedPageSize, int expectedOffset)
    {
        var query = new OutgoingEnvelopeQuery { PageNumber = pageNumber, PageSize = pageSize };

        query.EffectivePageNumber.ShouldBe(expectedPageNumber);
        query.EffectivePageSize.ShouldBe(expectedPageSize);
        query.Offset.ShouldBe(expectedOffset);
    }

    [Fact]
    public async Task the_null_store_has_an_empty_outbox_and_inbox()
    {
        IMessageStoreAdmin admin = new NullMessageStore();
        var token = TestContext.Current.CancellationToken;

        (await admin.SummarizeOutgoingAsync(token)).ShouldBeEmpty();
        (await admin.SummarizeIncomingAsync(token)).ShouldBeEmpty();

        var outgoing = await admin.QueryOutgoingAsync(new OutgoingEnvelopeQuery { PageNumber = 2, PageSize = 5000 }, token);
        outgoing.Envelopes.ShouldBeEmpty();
        outgoing.TotalCount.ShouldBe(0);
        outgoing.PageNumber.ShouldBe(2);
        outgoing.PageSize.ShouldBe(StoredEnvelopeQuery.MaxPageSize);

        var incoming = await admin.QueryIncomingAsync(new IncomingEnvelopeQuery(), token);
        incoming.Envelopes.ShouldBeEmpty();
        incoming.TotalCount.ShouldBe(0);
    }
}
