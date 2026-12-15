using JasperFx.Documents;
using JasperFx.Linq;
using Shouldly;
using Wolverine.Persistence.Sagas;
using Xunit;

namespace CoreTests.Persistence;

/// <summary>
///     GH-6596. WolverineFx no longer references JasperFx.DynamicLinq, the package with JasperFx's dynamic query engine,
///     and CoreTests does not reference it either, so this is a process with no engine at all: the situation of every
///     application that has not opted in, Native AOT ones above all. A saga listing is still ordered by identity, with a
///     typed key selector; only a caller's own Where or OrderBy text needs the engine, and it is refused by name.
/// </summary>
public class dynamic_linq_is_opt_in_6596
{
    [Fact]
    public void wolverine_does_not_bring_the_dynamic_query_engine()
    {
        // Fails while WolverineFx references JasperFx.DynamicLinq: the package flows into every application's bin,
        // and JasperFx finds the engine there by name
        DynamicQuery.IsAvailable.ShouldBeFalse(DynamicQuery.Engine?.GetType().AssemblyQualifiedName);
        DocumentQueryCriteria.IsAvailable.ShouldBeFalse();
    }

    [Fact]
    public void a_default_saga_query_is_ordered_by_a_guid_identity_without_the_engine()
    {
        var ids = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).ToArray();
        var source = ids.Select(id => new GuidOrderedSaga { Id = id }).AsQueryable();

        SagaQueryCriteria.Apply(new DocumentQueryOptions(1, 10), source, "Id")
            .Select(x => x.Id).ToArray()
            .ShouldBe(ids.Order().ToArray());
    }

    [Fact]
    public void a_default_saga_query_is_ordered_by_int_long_and_string_identities_without_the_engine()
    {
        SagaQueryCriteria.Apply(new DocumentQueryOptions(1, 10),
                new[] { 3, 1, 2 }.Select(id => new IntOrderedSaga { Id = id }).AsQueryable(), "Id")
            .Select(x => x.Id).ToArray().ShouldBe([1, 2, 3]);

        SagaQueryCriteria.Apply(new DocumentQueryOptions(1, 10),
                new[] { 30L, 10L, 20L }.Select(id => new LongOrderedSaga { Id = id }).AsQueryable(), "Id")
            .Select(x => x.Id).ToArray().ShouldBe([10L, 20L, 30L]);

        SagaQueryCriteria.Apply(new DocumentQueryOptions(1, 10),
                new[] { "c", "a", "b" }.Select(id => new StringOrderedSaga { Id = id }).AsQueryable(), "Id")
            .Select(x => x.Id).ToArray().ShouldBe(["a", "b", "c"]);
    }

    [Fact]
    public void a_default_saga_query_is_ordered_by_a_strong_typed_identity_without_the_engine()
    {
        var source = new[] { 3, 1, 2 }.Select(id => new StrongTypedOrderedSaga { Id = new OrderedSagaId(id) })
            .AsQueryable();

        SagaQueryCriteria.Apply(new DocumentQueryOptions(1, 10), source, "Id")
            .Select(x => x.Id.Value).ToArray().ShouldBe([1, 2, 3]);
    }

    [Fact]
    public void a_default_query_is_ordered_by_a_field_identity_found_ignoring_case()
    {
        var source = new[] { 3, 1, 2 }.Select(id => new FieldKeyed { Key = id }).AsQueryable();

        IdentityOrdering.OrderBy(source, ["key"]).Select(x => x.Key).ToArray().ShouldBe([1, 2, 3]);
    }

    [Fact]
    public void a_composite_key_orders_by_each_member_in_turn()
    {
        var source = new[]
        {
            new CompositeKeyed { First = 2, Second = "a" },
            new CompositeKeyed { First = 1, Second = "b" },
            new CompositeKeyed { First = 1, Second = "a" }
        }.AsQueryable();

        IdentityOrdering.OrderBy(source, ["First", "Second"]).Select(x => $"{x.First}{x.Second}").ToArray()
            .ShouldBe(["1a", "1b", "2a"]);
    }

    [Fact]
    public void the_ordering_is_built_once_per_type_and_member()
    {
        IdentityOrdering<GuidOrderedSaga>.For("Id").ShouldBeSameAs(IdentityOrdering<GuidOrderedSaga>.For("Id"));
    }

    [Fact]
    public void an_identity_member_the_type_does_not_have_is_refused()
    {
        var source = Array.Empty<GuidOrderedSaga>().AsQueryable();

        Should.Throw<DocumentCriteriaNotSupportedException>(
                () => SagaQueryCriteria.Apply(new DocumentQueryOptions(1, 10), source, "Missing"))
            .Criterion.ShouldBe(nameof(DocumentQueryOptions.OrderBy));
    }

    [Fact]
    public void a_saga_filter_without_the_engine_is_refused_naming_the_package()
    {
        var source = Array.Empty<IntOrderedSaga>().AsQueryable();

        var where = Should.Throw<DocumentCriteriaNotSupportedException>(() => SagaQueryCriteria.Apply(
            new DocumentQueryOptions(1, 10) { Where = "Id > @0", Arguments = [1] }, source, "Id"));
        where.Criterion.ShouldBe(nameof(DocumentQueryOptions.Where));
        where.Message.ShouldContain(DynamicQuery.EnginePackage);

        Should.Throw<DocumentCriteriaNotSupportedException>(() => SagaQueryCriteria.Apply(
                new DocumentQueryOptions(1, 10) { OrderBy = "Id desc" }, source, "Id"))
            .Criterion.ShouldBe(nameof(DocumentQueryOptions.OrderBy));
    }

    [Fact]
    public void a_linq_saga_storage_without_the_engine_pages_by_identity_and_names_the_package()
    {
        var capabilities = SagaQueryCapabilities.ForDynamicQueries();

        capabilities.CanQuery.ShouldBeTrue();
        capabilities.CanFilter.ShouldBeFalse();
        capabilities.CanOrder.ShouldBeFalse();
        capabilities.Reason!.ShouldContain(DynamicQuery.EnginePackage);

        // And the storages refuse a filter with that reason, before any query
        var refused = Should.Throw<DocumentCriteriaNotSupportedException>(() => SagaQueryCriteria.RefuseCriteria(
            new DocumentQueryOptions(1, 10) { Where = "Id > 1" }, capabilities));
        refused.Message.ShouldContain(DynamicQuery.EnginePackage);
    }

    public class GuidOrderedSaga
    {
        public Guid Id { get; set; }
    }

    public class IntOrderedSaga
    {
        public int Id { get; set; }
    }

    public class LongOrderedSaga
    {
        public long Id { get; set; }
    }

    public class StringOrderedSaga
    {
        public string Id { get; set; } = string.Empty;
    }

    public readonly record struct OrderedSagaId(int Value) : IComparable<OrderedSagaId>
    {
        public int CompareTo(OrderedSagaId other) => Value.CompareTo(other.Value);
    }

    public class StrongTypedOrderedSaga
    {
        public OrderedSagaId Id { get; set; }
    }

    public class FieldKeyed
    {
        public int Key;
    }

    public class CompositeKeyed
    {
        public int First { get; set; }
        public string Second { get; set; } = string.Empty;
    }
}
