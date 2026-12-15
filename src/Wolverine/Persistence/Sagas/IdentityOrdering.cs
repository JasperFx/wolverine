using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Reflection;
using ImTools;
using JasperFx.Core.Reflection;
using JasperFx.Documents;

namespace Wolverine.Persistence.Sagas;

/// <summary>
///     GH-6596. Orders a query by its identity members with a typed key selector, <c>x =&gt; x.Id</c>, that the store's own
///     LINQ provider translates, so a listing with no filter or ordering of its own never needs the dynamic query engine
///     (the <c>JasperFx.DynamicLinq</c> package). The selector is the expression Dynamic LINQ built from the text "Id",
///     built once per element type and member and cached.
/// </summary>
internal static class IdentityOrdering
{
    /// <summary>
    ///     <paramref name="source" /> ordered by <paramref name="members" />, in that order: <c>OrderBy</c> on the first,
    ///     <c>ThenBy</c> on the rest. Unchanged when there are none.
    /// </summary>
    /// <exception cref="DocumentCriteriaNotSupportedException">
    ///     <typeparamref name="T" /> has no public property or field by one of those names.
    /// </exception>
    public static IQueryable<T> OrderBy<T>(IQueryable<T> source, IReadOnlyList<string> members)
    {
        for (var i = 0; i < members.Count; i++)
        {
            source = IdentityOrdering<T>.For(members[i])(source, i > 0);
        }

        return source;
    }
}

/// <summary>
///     GH-6596. The cached identity orderings of <typeparamref name="T" />, one per member name.
/// </summary>
internal static class IdentityOrdering<T>
{
    private static ImHashMap<string, Func<IQueryable<T>, bool, IQueryable<T>>> _orderings =
        ImHashMap<string, Func<IQueryable<T>, bool, IQueryable<T>>>.Empty;

    /// <summary>
    ///     The ordering by <paramref name="member" />: given a query and whether it is already ordered (so the ordering is
    ///     a <c>ThenBy</c>), the query ordered by that member.
    /// </summary>
    public static Func<IQueryable<T>, bool, IQueryable<T>> For(string member)
    {
        if (_orderings.TryFind(member, out var ordering)) return ordering;

        ordering = build(member);
        _orderings = _orderings.AddOrUpdate(member, ordering);
        return ordering;
    }

    private static Func<IQueryable<T>, bool, IQueryable<T>> build(string memberName)
    {
        var member = findMember(memberName) ?? throw new DocumentCriteriaNotSupportedException(
            nameof(DocumentQueryOptions.OrderBy),
            $"{typeof(T).FullNameInCode()} has no public property or field '{memberName}' to order by");

        var parameter = Expression.Parameter(typeof(T), "x");
        var access = Expression.MakeMemberAccess(parameter, member);

        // The identity types a saga or document can have, closed here at compile time, so a Native AOT image has the
        // code for them: a Queryable operator closed at runtime over a value-type key may have none
        return access.Type switch
        {
            var t when t == typeof(Guid) => typed<Guid>(access, parameter),
            var t when t == typeof(string) => typed<string>(access, parameter),
            var t when t == typeof(int) => typed<int>(access, parameter),
            var t when t == typeof(long) => typed<long>(access, parameter),
            var t when t == typeof(short) => typed<short>(access, parameter),
            var t when t == typeof(Guid?) => typed<Guid?>(access, parameter),
            var t when t == typeof(int?) => typed<int?>(access, parameter),
            var t when t == typeof(long?) => typed<long?>(access, parameter),
            _ => untyped(access, parameter)
        };
    }

    private static Func<IQueryable<T>, bool, IQueryable<T>> typed<TKey>(Expression access, ParameterExpression parameter)
    {
        var selector = Expression.Lambda<Func<T, TKey>>(access, parameter);
        return (source, thenBy) => thenBy && source is IOrderedQueryable<T> ordered
            ? ordered.ThenBy(selector)
            : source.OrderBy(selector);
    }

    // Any other identity type, a strong-typed id above all: the same expression, with the Queryable operator closed over
    // the key type at runtime
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Only an identity type other than Guid, string, int, long or short reaches this, such as a strong-typed id. The JIT closes it; Native AOT has it when the application's own code uses the same instantiation.")]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Queryable.OrderBy and ThenBy are public methods of System.Linq.Queryable, which LINQ keeps.")]
    [UnconditionalSuppressMessage("Trimming", "IL2060",
        Justification = "Queryable.OrderBy and ThenBy are public methods of System.Linq.Queryable, which LINQ keeps.")]
    private static Func<IQueryable<T>, bool, IQueryable<T>> untyped(Expression access, ParameterExpression parameter)
    {
        var selector = Expression.Quote(Expression.Lambda(
            Expression.GetFuncType(typeof(T), access.Type), access, parameter));

        return (source, thenBy) =>
        {
            var method = thenBy && source is IOrderedQueryable<T>
                ? nameof(Queryable.ThenBy)
                : nameof(Queryable.OrderBy);

            return source.Provider.CreateQuery<T>(Expression.Call(typeof(Queryable), method, [typeof(T), access.Type],
                source.Expression, selector));
        };
    }

    // The member Dynamic LINQ resolved from the same text: a public instance property or field, by exact name first and
    // then ignoring case, the most derived declaration when a member is redeclared with 'new'
    [UnconditionalSuppressMessage("Trimming", "IL2090",
        Justification = "Saga state types are rooted by handler discovery, and EF Core entity types by their DbContext's model.")]
    private static MemberInfo? findMember(string name)
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance;
        var members = typeof(T).GetProperties(flags).Where(x => x.GetIndexParameters().Length == 0)
            .Cast<MemberInfo>()
            .Concat(typeof(T).GetFields(flags))
            .ToArray();

        return mostDerived(members.Where(x => x.Name == name))
               ?? mostDerived(members.Where(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)));
    }

    private static MemberInfo? mostDerived(IEnumerable<MemberInfo> candidates)
        => candidates.OrderByDescending(x => depthOf(x.DeclaringType)).FirstOrDefault();

    private static int depthOf(Type? type)
    {
        var depth = 0;
        for (; type != null; type = type.BaseType) depth++;
        return depth;
    }
}
