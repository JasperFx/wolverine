using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.EntityFrameworkCore;

namespace ItemService.Items;

#region sample_itemsdbcontext
public class ItemsDbContext : DbContext
{
    public ItemsDbContext(DbContextOptions<ItemsDbContext> options) : base(options)
    {
    }

    public DbSet<Item> Items { get; set; } = null!;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // Your normal EF Core mapping
        modelBuilder.Entity<Item>(map =>
        {
            map.ToTable("items", "sample");
            map.HasKey(x => x.Id);
            map.Property(x => x.Name);
        });
    }
}

#endregion

#region sample_itemsdbcontext_notintegratedwithoutbox
// The same mapping in a DbContext registered with a plain AddDbContext() call. Wolverine's
// transactional middleware and outbox still work with it. Without Wolverine's envelope
// mappings in this DbContext's model, Wolverine writes the outgoing messages with its own SQL
// on the DbContext's connection and transaction instead of as EF Core entities
public class ItemsDbContextWithoutOutbox : DbContext
{
    public ItemsDbContextWithoutOutbox(DbContextOptions<ItemsDbContextWithoutOutbox> options) : base(options)
    {
    }

    public DbSet<Item> Items { get; set; } = null!;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // Your normal EF Core mapping
        modelBuilder.Entity<Item>(map =>
        {
            map.ToTable("items", "sample");
            map.HasKey(x => x.Id);
            map.Property(x => x.Name);
        });
    }
}

#endregion
