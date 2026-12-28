using System.Reflection;

namespace Wolverine.Http.AspVersioning;

/// <summary>Options for the Asp.Versioning integration, set through <c>UseAspVersioning()</c>.</summary>
public sealed class WolverineAspVersioningOptions
{
    private readonly List<(string Name, string Namespace)> _namespaceApiNames = [];

    /// <summary>
    /// Name the API that every Wolverine HTTP endpoint whose handler type is in the specified namespace (or a
    /// child namespace) belongs to. The most specific namespace wins, and <see cref="ApiNameAttribute"/> on the
    /// handler type wins over any namespace.
    /// </summary>
    /// <param name="name">The name of the API, compared without regard to case.</param>
    /// <param name="forEndpointsInNamespace">The namespace to match against endpoint handler types.</param>
    public void ApiName(string name, string forEndpointsInNamespace)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(forEndpointsInNamespace);
        _namespaceApiNames.Add((name, forEndpointsInNamespace));
    }

    // Same precedence as RoutePrefixPolicy: the attribute, then the longest matching namespace.
    internal string? DetermineApiName(HttpChain chain)
    {
        var handlerType = chain.Method.HandlerType;

        if (handlerType.GetCustomAttribute<ApiNameAttribute>(inherit: false) is { } attribute)
            return attribute.Name;

        if (handlerType.Namespace is not { } handlerNamespace)
            return null;

        return _namespaceApiNames
            .Where(x =>
                handlerNamespace == x.Namespace
                || handlerNamespace.StartsWith(x.Namespace + ".", StringComparison.Ordinal)
            )
            .OrderByDescending(x => x.Namespace.Length)
            .Select(x => x.Name)
            .FirstOrDefault();
    }
}
