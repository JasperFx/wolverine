using JasperFx.Core.Reflection;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;

namespace ActorTests;

// GH-7096. A chain of PlaceWith<T>() is refused whatever order the actor types are set up in. In a host that order comes
// from the handler graph and the application cannot choose it, so these tests give the types their placements directly
public class chains_of_placed_actor_types_7096
{
    private static readonly ActorPlacementRule ByKey = new("key:order", null, id => id, "order");

    private static ActorPlacementRule with<T>() => new(null, typeof(T), id => id, null);

    // The types are given their placements in the order of their names in setUpOrder, "BAC" for ChainB first
    private static Dictionary<string, ActorType> place(string setUpOrder, Dictionary<Type, ActorPlacementRule> placements)
    {
        var types = new OrderedDictionary<Type, ActorType>();
        foreach (var name in setUpOrder)
        {
            var type = name switch
            {
                'A' => typeof(ChainA),
                'B' => typeof(ChainB),
                'C' => typeof(ChainC),
                _ => typeof(ChainD)
            };

            // All on one topology, which only has to be the same one here
            types.Add(type, new ActorType(type, null!));
        }

        ActorType.UsePlacements(types, type => placements.GetValueOrDefault(type));
        return types.Values.ToDictionary(x => x.Alias);
    }

    private static string name<T>() => typeof(T).FullNameInCode();

    [Theory]
    [InlineData("ABC")]
    [InlineData("ACB")]
    [InlineData("BAC")]
    [InlineData("BCA")]
    [InlineData("CAB")]
    [InlineData("CBA")]
    public void a_chain_is_refused_in_every_order_with_the_whole_chain_named(string setUpOrder)
    {
        var ex = Should.Throw<InvalidActorException>(() => place(setUpOrder, new()
        {
            [typeof(ChainA)] = with<ChainB>(),
            [typeof(ChainB)] = with<ChainC>()
        }));

        // Followed by the link to the exception's page
        ex.Message.ShouldStartWith(
            $"Actor type {name<ChainA>()} is placed with {name<ChainB>()}, which is itself placed with another actor type ({name<ChainA>()} with {name<ChainB>()}, {name<ChainB>()} with {name<ChainC>()}). Place it with the type at the end of that chain");
    }

    // The middle of a longer chain is itself a chain, and is not the one that is reported
    [Theory]
    [InlineData("ABCD")]
    [InlineData("DCBA")]
    [InlineData("BCAD")]
    [InlineData("CADB")]
    public void a_longer_chain_is_named_from_its_beginning(string setUpOrder)
    {
        var ex = Should.Throw<InvalidActorException>(() => place(setUpOrder, new()
        {
            [typeof(ChainD)] = with<ChainB>(),
            [typeof(ChainB)] = with<ChainA>(),
            [typeof(ChainA)] = with<ChainC>()
        }));

        ex.Message.ShouldContain(
            $"({name<ChainD>()} with {name<ChainB>()}, {name<ChainB>()} with {name<ChainA>()}, {name<ChainA>()} with {name<ChainC>()})");
    }

    [Theory]
    [InlineData("ABC")]
    [InlineData("CBA")]
    [InlineData("BAC")]
    public void a_circle_is_refused(string setUpOrder)
    {
        var ex = Should.Throw<InvalidActorException>(() => place(setUpOrder, new()
        {
            [typeof(ChainA)] = with<ChainB>(),
            [typeof(ChainB)] = with<ChainC>(),
            [typeof(ChainC)] = with<ChainA>()
        }));

        ex.Message.ShouldContain("which is itself placed with another actor type");
        ex.Message.ShouldContain(
            $"({name<ChainA>()} with {name<ChainB>()}, {name<ChainB>()} with {name<ChainC>()}, {name<ChainC>()} with {name<ChainA>()})");
        ex.Message.ShouldContain("goes round in a circle");
    }

    [Fact]
    public void a_type_placed_with_itself_is_refused()
    {
        var ex = Should.Throw<InvalidActorException>(() => place("AB", new() { [typeof(ChainA)] = with<ChainA>() }));

        ex.Message.ShouldContain($"({name<ChainA>()} with {name<ChainA>()})");
    }

    // Two types placed with one is not a chain, and neither is being placed with a type that is placed by a key
    [Theory]
    [InlineData("ABCD")]
    [InlineData("DCBA")]
    public void types_placed_with_one_that_is_not_placed_with_another_are_accepted(string setUpOrder)
    {
        var types = place(setUpOrder, new()
        {
            [typeof(ChainA)] = with<ChainC>(),
            [typeof(ChainB)] = with<ChainD>(),
            [typeof(ChainD)] = ByKey
        });

        types["chain-a"].PlacementDescription.ShouldBe("with:chain-c");
        types["chain-b"].PlacementDescription.ShouldBe("with:chain-d");
        types["chain-c"].PlacementDescription.ShouldBe("identity");
        types["chain-d"].PlacementDescription.ShouldBe("key:order");

        types["chain-a"].PlacementKeyFor("actor://chain-a/1", null).ShouldBe("actor://chain-c/1");
        types["chain-b"].PlacementKeyFor("actor://chain-b/1", null).ShouldBe("order:1");
    }
}

[WolverineIgnore]
[Actor("chain-a")]
public class ChainA : Actor
{
    public string Id { get; set; } = null!;
}

[WolverineIgnore]
[Actor("chain-b")]
public class ChainB : Actor
{
    public string Id { get; set; } = null!;
}

[WolverineIgnore]
[Actor("chain-c")]
public class ChainC : Actor
{
    public string Id { get; set; } = null!;
}

[WolverineIgnore]
[Actor("chain-d")]
public class ChainD : Actor
{
    public string Id { get; set; } = null!;
}
