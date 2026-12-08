using System.Text.RegularExpressions;
using JasperFx.Core.Reflection;

namespace Wolverine.Http;

/// <summary>
///     GH-6291. How Wolverine.Http names its endpoints in an OpenAPI document: the <c>operationId</c>, the
///     <c>summary</c> and <c>description</c> when the endpoint gives none, and the default tag.
/// </summary>
public enum OpenApiNamingStyle
{
    /// <summary>
    ///     The Wolverine 7.0 default. The <c>operationId</c> is the endpoint method's name when no other endpoint in the
    ///     application has a method of that name and it is more than an HTTP verb or a handler convention
    ///     (<c>Search</c>), and otherwise the class and method names (<c>PlaceOrderEndpoint_Post</c>). There is no
    ///     <c>summary</c> or <c>description</c> unless the endpoint supplies one, and the default tag is the endpoint
    ///     class's name without its namespace. Only the OpenAPI document changes: the endpoint name that
    ///     <c>LinkGenerator</c> looks endpoints up by is still the generated code file name.
    /// </summary>
    HandlerNames,

    /// <summary>
    ///     The Wolverine 6.x behaviour: the generated code file name (<c>POST_orders</c>) is the <c>operationId</c>,
    ///     the <c>summary</c> and the <c>description</c> of an endpoint that names none of them, and the default tag is
    ///     the endpoint class's full name.
    /// </summary>
    GeneratedFileNames
}

/// <summary>
///     GH-6291. Assigns every chain's <see cref="HttpChain.OpenApiOperationId" />: unique across the application, and
///     the same whatever order the endpoints were discovered in.
/// </summary>
internal static class OpenApiOperationIds
{
    private static readonly Regex NonIdentifier = new("[^A-Za-z0-9_]", RegexOptions.Compiled);

    // A method name that says nothing on its own in a generated client: PostAsync(), HandleAsync()
    private static readonly HashSet<string> GenericMethodNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Get", "Post", "Put", "Patch", "Delete", "Head", "Options", "Query",
        "Handle", "Consume", "Execute", "Invoke"
    };

    public static void Assign(IReadOnlyList<HttpChain> chains)
    {
        var built = chains.Where(x => x.Endpoint != null).ToArray();

        // Names somebody chose: they keep them, and nothing generated may take them
        var taken = new HashSet<string>(StringComparer.Ordinal);
        var pending = new List<(HttpChain Chain, string[] Candidates)>();
        foreach (var chain in built)
        {
            var chosen = chain.ChosenOperationId();
            if (chosen != null)
            {
                chain.OpenApiOperationId = chosen;
                taken.Add(chosen);
            }
            else
            {
                pending.Add((chain, candidatesFor(chain)));
            }
        }

        // Discovery order is not stable across builds or machines, so settle every tie by a key of the chain's own
        pending = pending.OrderBy(x => sortKey(x.Chain), StringComparer.Ordinal).ToList();

        var levels = pending.Count == 0 ? 0 : pending.Max(x => x.Candidates.Length);
        for (var level = 0; level < levels && pending.Count > 0; level++)
        {
            var counts = pending
                .Where(x => x.Candidates.Length > level)
                .GroupBy(x => x.Candidates[level], StringComparer.Ordinal)
                .ToDictionary(x => x.Key, x => x.Count(), StringComparer.Ordinal);

            var unassigned = new List<(HttpChain Chain, string[] Candidates)>();
            foreach (var item in pending)
            {
                if (item.Candidates.Length > level)
                {
                    var candidate = item.Candidates[level];
                    if (counts[candidate] == 1 && taken.Add(candidate))
                    {
                        item.Chain.OpenApiOperationId = candidate;
                        continue;
                    }
                }

                unassigned.Add(item);
            }

            pending = unassigned;
        }

        // Still colliding, such as one method mapped to several routes: number them in the order of the sort key
        foreach (var (chain, candidates) in pending)
        {
            var root = candidates[^1];
            var number = 2;
            while (!taken.Add($"{root}_{number}")) number++;
            chain.OpenApiOperationId = $"{root}_{number}";
        }
    }

    private static string[] candidatesFor(HttpChain chain)
    {
        var suffix = chain.ApiVersion == null
            ? string.Empty
            : "_v" + NonIdentifier.Replace(chain.ApiVersion.ToString(), "_");

        string[] names;
        if (chain.OpenApiNameHint is { } hint)
        {
            names = [hint.Name, hint.QualifiedName];
        }
        else
        {
            var method = methodName(chain);
            var type = chain.Method.HandlerType;
            var className = TypeName(type);
            var qualified = type.Namespace is { Length: > 0 } ns
                ? $"{ns.Replace('.', '_')}_{className}_{method}"
                : $"{className}_{method}";

            names = GenericMethodNames.Contains(method)
                ? [$"{className}_{method}", qualified]
                : [method, $"{className}_{method}", qualified];
        }

        return names.Select(x => Identifier(x) + suffix).Distinct(StringComparer.Ordinal).ToArray();
    }

    private static string methodName(HttpChain chain)
    {
        var name = chain.Method.Method.Name;
        return name.Length > "Async".Length && name.EndsWith("Async", StringComparison.Ordinal)
            ? name[..^"Async".Length]
            : name;
    }

    /// <summary>
    ///     The name of a type without its namespace or generic arity; a nested type keeps its outer type's name
    /// </summary>
    internal static string TypeName(Type type)
    {
        var name = type.Name;
        var tick = name.IndexOf('`');
        if (tick > 0) name = name[..tick];

        return type.DeclaringType == null || type.IsGenericParameter
            ? name
            : $"{TypeName(type.DeclaringType)}_{name}";
    }

    /// <summary>
    ///     The default OpenAPI tag of an endpoint class: its name without the namespace or generic arity, with the outer
    ///     type's name in front of a nested type's
    /// </summary>
    internal static string TagName(Type type)
    {
        var name = type.Name;
        var tick = name.IndexOf('`');
        if (tick > 0) name = name[..tick];

        return type.DeclaringType == null || type.IsGenericParameter
            ? name
            : $"{TagName(type.DeclaringType)}.{name}";
    }

    internal static string Identifier(string text) => NonIdentifier.Replace(text, "_");

    private static string sortKey(HttpChain chain)
    {
        return $"{chain.Method.HandlerType.FullNameInCode()}.{chain.Method.Method.Name} " +
               $"{chain.RoutePattern?.RawText} {string.Join(",", chain.HttpMethods)} {chain.ApiVersion}";
    }
}

/// <summary>
///     GH-6291. The OpenAPI name of a chain Wolverine builds itself, such as <c>PublishMessage&lt;T&gt;()</c>, whose handler
///     method is the same for every message type
/// </summary>
internal sealed record OpenApiNameHint(string Name, string QualifiedName)
{
    public static OpenApiNameHint For(string verb, Type messageType)
    {
        var name = OpenApiOperationIds.TypeName(messageType);
        var qualified = messageType.Namespace is { Length: > 0 } ns ? $"{ns.Replace('.', '_')}_{name}" : name;
        return new OpenApiNameHint(verb + name, $"{verb}_{qualified}");
    }
}
