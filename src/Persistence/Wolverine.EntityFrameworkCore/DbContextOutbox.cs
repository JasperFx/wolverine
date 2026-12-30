using Microsoft.EntityFrameworkCore;
using Wolverine.EntityFrameworkCore.Internals;
using Wolverine.Runtime;

namespace Wolverine.EntityFrameworkCore;

public class DbContextOutbox<T> : MessageContext, IDbContextOutbox<T> where T : DbContext
{
    private readonly IDomainEventScraper[] _scrapers;

    public DbContextOutbox(IWolverineRuntime runtime, T dbContext, IEnumerable<IDomainEventScraper> scrapers) : base(runtime)
    {
        _scrapers = scrapers.ToArray();
        DbContext = dbContext;

        // GH-5295: bind the store this DbContext is enrolled in *before* the transaction looks up its
        // message database, so the envelope is written to, and later deleted from, the same store
        if (runtime.Stores.HasAncillaryStoreFor(typeof(T)))
        {
            OverrideStorage(runtime.Stores.FindAncillaryStore(typeof(T)));
        }

        Transaction = new EfCoreEnvelopeTransaction(dbContext, this);
    }

    public T DbContext { get; }

    public async Task SaveChangesAndFlushMessagesAsync(CancellationToken token = default)
    {
        foreach (var scraper in _scrapers)
        {
            await scraper.ScrapeEvents(DbContext, this);
        }

        // GH-7098: a commit can apply and still report an error. Its outgoing messages are then stored, owned by this node,
        // with nothing left to send them, so the message store is asked for them in the background. They also stay in
        // this outbox, for an application that tries again with it
        try
        {
            await DbContext.SaveChangesAsync(token);

            if (DbContext.Database.CurrentTransaction != null)
            {
                await DbContext.Database.CommitTransactionAsync(token).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            CommitFailures.RememberUnconfirmedMessages(this);
            throw;
        }

        // An explicit flush from user code, so MultiFlushMode governs it (GH-5886). Under ServerlessWithOutbox
        // it sends inline (GH-5016)
        await FlushOutgoingMessagesAsync();
    }

    public async Task SaveChangesAndFlushMessagesAsync(MultiFlushMode multiFlushMode, CancellationToken token = default)
    {
        var previous = MultiFlushMode;
        MultiFlushMode = multiFlushMode;

        try
        {
            await SaveChangesAndFlushMessagesAsync(token).ConfigureAwait(false);
        }
        finally
        {
            MultiFlushMode = previous;
        }
    }
}

public class DbContextOutbox : MessageContext, IDbContextOutbox
{
    private readonly IDomainEventScraper[] _scrapers;

    public DbContextOutbox(IWolverineRuntime runtime, IEnumerable<IDomainEventScraper> scrapers) : base(runtime)
    {
        _scrapers = scrapers.ToArray();
    }

    public void Enroll(DbContext dbContext)
    {
        ActiveContext = dbContext;

        // GH-5295: see DbContextOutbox<T>. The DbContext type is only known here.
        var dbContextType = dbContext.GetType();
        if (Runtime.Stores.HasAncillaryStoreFor(dbContextType))
        {
            OverrideStorage(Runtime.Stores.FindAncillaryStore(dbContextType));
        }

        Transaction = new EfCoreEnvelopeTransaction(dbContext, this);
    }

    public DbContext? ActiveContext { get; private set; }

    public async Task SaveChangesAndFlushMessagesAsync(CancellationToken token = default)
    {
        if (ActiveContext == null)
        {
            throw new InvalidOperationException("No active DbContext. Call Enroll() first");
        }

        foreach (var scraper in _scrapers)
        {
            await scraper.ScrapeEvents(ActiveContext, this);
        }

        // GH-7098: a commit can apply and still report an error. Its outgoing messages are then stored, owned by this node,
        // with nothing left to send them, so the message store is asked for them in the background. They also stay in
        // this outbox, for an application that tries again with it
        try
        {
            await ActiveContext.SaveChangesAsync(token);

            if (ActiveContext.Database.CurrentTransaction != null)
            {
                await ActiveContext.Database.CommitTransactionAsync(token).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            CommitFailures.RememberUnconfirmedMessages(this);
            throw;
        }

        // An explicit flush from user code, so MultiFlushMode governs it (GH-5886). Under ServerlessWithOutbox
        // it sends inline (GH-5016)
        await FlushOutgoingMessagesAsync();
    }

    public async Task SaveChangesAndFlushMessagesAsync(MultiFlushMode multiFlushMode, CancellationToken token = default)
    {
        var previous = MultiFlushMode;
        MultiFlushMode = multiFlushMode;

        try
        {
            await SaveChangesAndFlushMessagesAsync(token).ConfigureAwait(false);
        }
        finally
        {
            MultiFlushMode = previous;
        }
    }
}