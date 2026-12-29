using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.EntityFrameworkCore;

namespace ActorTests.EfCore;

// GH-7088. Reply tokens (reply_tokens_7088.cs) for an actor stored through EF Core
public abstract class efcore_reply_tokens_7088<TBackend> : IAsyncLifetime where TBackend : IEfCoreActorBackend, new()
{
    protected static readonly TBackend Backend = new();
    private static readonly string Schema = Backend.SchemaFor("efcore_actors_7088");

    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<EfVisitorBook>().IncludeType(typeof(ReplyDoor));

                Backend.PersistMessages(opts, Schema);

                opts.Services.AddDbContextWithWolverineIntegration<VisitorBookDbContext>(x => Backend.UseDatabase(x), Schema);
                opts.UseEntityFrameworkCoreTransactions();
                opts.UseEntityFrameworkCoreWolverineManagedMigrations();
                opts.Services.AddResourceSetupOnStartup();

                opts.UseActors(actors => actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "books", 2)));
            }).StartAsync();

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private async Task<string[]> storedAnswersAsync(Guid id)
    {
        using var scope = _host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<VisitorBookDbContext>();
        var stored = await db.Books.AsNoTracking().SingleAsync(x => x.Id == id, TestContext.Current.CancellationToken);
        return stored.Answers.Split(',', StringSplitOptions.RemoveEmptyEntries);
    }

    [Fact]
    public Task a_request_is_answered_once_with_its_token()
    {
        var id = Guid.NewGuid();
        return ReplyTokenChecks.AssertAsync(_host, "ef-visitor-book", id, new OpenEfVisitorBook(id), new AskEfWhoIsThere(id),
            (name, fails) => new EfVisitorAnswered(name, fails), () => storedAnswersAsync(id));
    }
}

public class VisitorBookDbContext(DbContextOptions<VisitorBookDbContext> options) : DbContext(options)
{
    public DbSet<EfVisitorBook> Books => Set<EfVisitorBook>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("efcore_actor_replies");

        modelBuilder.Entity<EfVisitorBook>(map =>
        {
            map.ToTable("visitor_books");
            map.HasKey(x => x.Id);
            map.Property(x => x.Version).IsConcurrencyToken();
        });
    }
}

public record OpenEfVisitorBook(Guid Id);

public record AskEfWhoIsThere(Guid Id);

public record EfVisitorAnswered(string Name, bool Fails);

[WolverineIgnore]
[Actor("ef-visitor-book")]
public class EfVisitorBook : Actor
{
    public Guid Id { get; set; }

    /// <summary>Separated by commas</summary>
    public string Answers { get; set; } = "";

    public static EfVisitorBook Start(OpenEfVisitorBook command) => new() { Id = command.Id };

    public void Handle(AskEfWhoIsThere command) =>
        Request<KnockOnTheDoor, EfVisitorAnswered>(token => new KnockOnTheDoor(Id, token), 1.Hours());

    public void Handle(EfVisitorAnswered answer)
    {
        Answers += answer.Name + ",";
        if (answer.Fails) throw new InvalidOperationException("Nobody there");
    }
}

// The backends these tests run on
public class efcore_reply_tokens_7088_on_postgresql : efcore_reply_tokens_7088<EfCorePostgresqlActors>;

public class efcore_reply_tokens_7088_on_sqlserver : efcore_reply_tokens_7088<EfCoreSqlServerActors>;
