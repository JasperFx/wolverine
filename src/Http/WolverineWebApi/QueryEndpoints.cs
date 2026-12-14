using Marten;
using Wolverine.Http;

namespace WolverineWebApi;

public record SearchRequest(string Term, int Page);

public record SearchResults(string Term, int Page, string[] Hits);

public record SearchAudit(Guid Id, string Term);

public static class QueryEndpoints
{
    #region sample_wolverine_query_endpoint
    // QUERY (RFC 10008) is safe and idempotent like GET, but carries a request body — ideal for
    // search endpoints whose criteria are too large or structured for the query string. Wolverine
    // binds the request body just like it would for POST. Like a GET, a QUERY endpoint that only
    // reads -- no cascaded messages, side effects or IMessageBus -- is left out of
    // AutoApplyTransactions() from Wolverine 7.2, so it gets no transaction even if it takes an
    // IDocumentSession or DbContext.
    [WolverineQuery("/search")]
    public static SearchResults Search(SearchRequest request)
    {
        var hits = Enumerable.Range(1, request.Page)
            .Select(i => $"{request.Term}-{i}")
            .ToArray();

        return new SearchResults(request.Term, request.Page, hits);
    }

    #endregion

    // GH-6571. A QUERY endpoint that writes through its session without returning a side effect has
    // to say so with [Transactional]: AutoApplyTransactions() leaves a read with no cascades, side
    // effects or IMessageBus out of the transaction, and the Store() below would never be committed.
    [WolverineQuery("/search/audited")]
    [Wolverine.Attributes.Transactional]
    public static SearchResults SearchAudited(SearchRequest request, IDocumentSession session)
    {
        session.Store(new SearchAudit(Guid.NewGuid(), request.Term));
        return new SearchResults(request.Term, request.Page, []);
    }

    // IQuerySession is Marten's read-only session and does not trigger transactional middleware,
    // so this is the right dependency for a QUERY endpoint that reads the database.
    [WolverineQuery("/search/readonly")]
    public static SearchResults SearchReadonly(SearchRequest request, IQuerySession session)
    {
        return new SearchResults(request.Term, request.Page, []);
    }
}
