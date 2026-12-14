using JasperFx;
using Wolverine.Persistence.EventSourcing;
using Wolverine.Runtime.Handlers;
using Xunit;

namespace CoreTests.Persistence;

/// <summary>
///     GH-6520. The member <c>[AggregateHandler]</c>, <c>[DeciderFunction]</c> and <c>wolverine scaffold</c> read a stream
///     id from follows the rule <c>[WriteModel]</c> applies (<c>WriteModelAttribute.FindIdentity</c>): <c>[Identity]</c>,
///     then <c>{Aggregate}Id</c> ahead of <c>Id</c> whatever order the command declares them in, then the one member of a
///     strong-typed id. A member found by its name counts only when its type is the stream id's; a strong-typed id and
///     the value it wraps both count.
/// </summary>
public class aggregate_id_member_rule_6520
{
    private static string? memberOf<TAggregate, TCommand>(Type? streamIdType = null)
        => AggregateHandling.TryDetermineAggregateIdMember(typeof(TAggregate).Name, typeof(TAggregate), streamIdType,
            typeof(TCommand))?.Name;

    [Fact]
    public void aggregate_id_wins_over_id_when_id_is_declared_first()
    {
        memberOf<Charger6520, ChargeIdFirst6520>().ShouldBe(nameof(ChargeIdFirst6520.Charger6520Id));
        memberOf<Charger6520, ChargeIdFirst6520>(typeof(Guid)).ShouldBe(nameof(ChargeIdFirst6520.Charger6520Id));
    }

    [Fact]
    public void aggregate_id_wins_over_id_when_aggregate_id_is_declared_first()
    {
        memberOf<Charger6520, ChargeAggregateIdFirst6520>().ShouldBe(nameof(ChargeAggregateIdFirst6520.Charger6520Id));
    }

    [Fact]
    public void a_name_of_the_wrong_type_is_passed_over()
    {
        // string Charger6520Id on a Guid stream: Id is the stream id
        memberOf<Charger6520, ChargeMismatched6520>().ShouldBe(nameof(ChargeMismatched6520.Id));
        memberOf<Charger6520, ChargeMismatched6520>(typeof(Guid)).ShouldBe(nameof(ChargeMismatched6520.Id));
    }

    [Fact]
    public void no_name_of_the_right_type_is_no_member()
    {
        memberOf<Charger6520, ChargeOnlyMismatched6520>().ShouldBeNull();
        Should.Throw<InvalidOperationException>(() =>
            AggregateHandling.DetermineAggregateIdMember(typeof(Charger6520), typeof(ChargeOnlyMismatched6520)));
    }

    [Fact]
    public void the_store_stream_id_type_decides_the_match()
    {
        // The issue's example: a string-keyed ChargingStation, whose command also carries a Guid Id
        AggregateHandling.TryDetermineAggregateIdMember("ChargingStation6520", null, typeof(string),
                typeof(RegisterChargingStation6520))!.Name
            .ShouldBe(nameof(RegisterChargingStation6520.ChargingStation6520Id));

        AggregateHandling.TryDetermineAggregateIdMember("ChargingStation6520", null, typeof(Guid),
                typeof(RegisterChargingStation6520))!.Name
            .ShouldBe(nameof(RegisterChargingStation6520.Id));
    }

    [Fact]
    public void identity_still_comes_first_whatever_its_type()
    {
        memberOf<Charger6520, ChargeMarked6520>(typeof(Guid)).ShouldBe(nameof(ChargeMarked6520.Serial));
    }

    [Fact]
    public void a_nullable_member_of_the_stream_id_type_counts()
    {
        memberOf<Charger6520, ChargeNullable6520>(typeof(Guid)).ShouldBe(nameof(ChargeNullable6520.Charger6520Id));
    }

    [Fact]
    public void a_strong_typed_id_and_the_value_it_wraps_both_count_by_name()
    {
        memberOf<StrongCharger6520, ChargeStrongIdFirst6520>().ShouldBe(nameof(ChargeStrongIdFirst6520.StrongCharger6520Id));
        memberOf<StrongCharger6520, ChargeStrongRaw6520>(typeof(ChargerCode6520))
            .ShouldBe(nameof(ChargeStrongRaw6520.StrongCharger6520Id));
    }

    [Fact]
    public void a_name_of_the_wrong_type_falls_through_to_the_strong_typed_id()
    {
        memberOf<StrongCharger6520, ChargeStrongMismatched6520>(typeof(ChargerCode6520))
            .ShouldBe(nameof(ChargeStrongMismatched6520.Code));
    }

    [Fact]
    public void decider_function_infers_the_same_member_in_either_order()
    {
        infer(x => x.Handle(default(ChargeIdFirst6520)!, default!))
            .ShouldBe(nameof(ChargeIdFirst6520.Charger6520Id));
        infer(x => x.Handle(default(ChargeAggregateIdFirst6520)!, default!))
            .ShouldBe(nameof(ChargeAggregateIdFirst6520.Charger6520Id));
        infer(x => x.Handle(default(ChargeMismatched6520)!, default!))
            .ShouldBe(nameof(ChargeMismatched6520.Id));
    }

    private static string? infer(System.Linq.Expressions.Expression<Action<ChargerHandler6520>> handler)
    {
        var chain = HandlerChain.For(handler, new HandlerGraph());
        new DeciderFunctionAttribute { AggregateType = typeof(Charger6520) }
            .TryInferMessageIdentity(chain, out var property).ShouldBeTrue();
        return property!.Name;
    }
}

public class Charger6520
{
    public Guid Id { get; set; }
}

public readonly record struct ChargerCode6520(Guid Value);

public class StrongCharger6520
{
    public ChargerCode6520 Id { get; set; }
}

public record ChargeIdFirst6520(Guid Id, Guid Charger6520Id);

public record ChargeAggregateIdFirst6520(Guid Charger6520Id, Guid Id);

public record ChargeMismatched6520(string Charger6520Id, Guid Id);

public record ChargeOnlyMismatched6520(string Charger6520Id, string Id);

public record ChargeMarked6520(Guid Charger6520Id, [property: Identity] string Serial);

public record ChargeNullable6520(Guid? Charger6520Id, string Id);

public record RegisterChargingStation6520(Guid Id, string ChargingStation6520Id);

public record ChargeStrongIdFirst6520(Guid Id, ChargerCode6520 StrongCharger6520Id);

public record ChargeStrongRaw6520(string Id, Guid StrongCharger6520Id);

public record ChargeStrongMismatched6520(string StrongCharger6520Id, ChargerCode6520 Code);

public record ChargerStarted6520;

public class ChargerHandler6520
{
    public ChargerStarted6520 Handle(ChargeIdFirst6520 command, Charger6520 charger) => new();
    public ChargerStarted6520 Handle(ChargeAggregateIdFirst6520 command, Charger6520 charger) => new();
    public ChargerStarted6520 Handle(ChargeMismatched6520 command, Charger6520 charger) => new();
}
