using Shouldly;
using Wolverine.RDBMS;
using Xunit;

namespace PostgresqlTests;

/// <summary>
///     GH-6818. Inbox recovery parses each distinct destination of a page once, not once per row
/// </summary>
public class destination_uri_cache_6818
{
    [Fact]
    public void the_same_destination_resolves_to_one_shared_uri()
    {
        var cache = new DestinationUriCache();

        var first = cache.Resolve("rabbitmq://queue/incoming");
        var second = cache.Resolve("rabbitmq://queue/incoming");

        second.ShouldBeSameAs(first);
        first.ShouldBe(new Uri("rabbitmq://queue/incoming"));
    }

    [Fact]
    public void different_destinations_resolve_to_their_own_uri()
    {
        var cache = new DestinationUriCache();

        var one = cache.Resolve("rabbitmq://queue/one");
        var two = cache.Resolve("rabbitmq://queue/two");

        one.ShouldNotBeSameAs(two);
        one.ShouldBe(new Uri("rabbitmq://queue/one"));
        two.ShouldBe(new Uri("rabbitmq://queue/two"));
    }

    [Fact]
    public void a_page_with_many_destinations_still_shares_each_one()
    {
        var cache = new DestinationUriCache();

        // Past the short list, into the dictionary
        var first = Enumerable.Range(0, 40).Select(i => cache.Resolve($"local://queue{i}")).ToArray();
        var again = Enumerable.Range(0, 40).Select(i => cache.Resolve($"local://queue{i}")).ToArray();

        for (var i = 0; i < 40; i++)
        {
            first[i].ShouldBe(new Uri($"local://queue{i}"));
            again[i].ShouldBeSameAs(first[i]);
        }
    }
}
