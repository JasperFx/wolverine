using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;

namespace Wolverine.Http.Resources;

/// <summary>
///     Finds optional OpenAPI generators registered by the host.
/// </summary>
internal static class OpenApiGeneratorDetection
{
    // The service each generator's registration method adds: AddSwaggerGen(), and AddOpenApiDocument() or
    // AddSwaggerDocument()
    private static readonly (string ServiceTypeName, string Generator, OpenApiGenerators Flag)[] _generators =
    [
        ("Swashbuckle.AspNetCore.Swagger.ISwaggerProvider", "Swashbuckle", OpenApiGenerators.Swashbuckle),
        ("NSwag.AspNetCore.OpenApiDocumentRegistration", "NSwag", OpenApiGenerators.NSwag)
    ];

    // Null means this container cannot report registrations.
    public static OpenApiGenerators? Registered(IServiceProvider services)
    {
        var isService = services.GetService<IServiceProviderIsService>();
        if (isService == null) return null;

        var registered = OpenApiGenerators.None;
        var assemblies = AppDomain.CurrentDomain.GetAssemblies();
        foreach (var generator in _generators)
        {
            if (findTypes(generator.ServiceTypeName, assemblies).Any(isService.IsService))
            {
                registered |= generator.Flag;
            }
        }

        return registered;
    }

    /// <summary>
    ///     The names of the registered generators that cannot describe several cases on one status code, such as
    ///     "Swashbuckle", or null when there are none. A generator the application registered its own
    ///     <c>oneOf</c> filter for (<see cref="WolverineHttpOptions.UnionOneOfFiltersRegistered" />, GH-6413) is left out
    /// </summary>
    public static string? WithoutUnionOneOf(OpenApiGenerators registered,
        OpenApiGenerators filtersRegistered = OpenApiGenerators.None)
    {
        var withoutFilter = registered & ~filtersRegistered;
        var found = _generators
            .Where(generator => withoutFilter.HasFlag(generator.Flag))
            .Select(x => x.Generator)
            .ToArray();

        return found.Length == 0 ? null : string.Join(" and ", found);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Looks for Swashbuckle or NSwag service types by name to determine generator capabilities at startup. A trimmed application that lost the type does not have that generator registered either.")]
    private static IEnumerable<Type> findTypes(string fullName, Assembly[] assemblies)
    {
        foreach (var assembly in assemblies)
        {
            if (assembly.IsDynamic) continue;

            Type? type = null;
            try
            {
                type = assembly.GetType(fullName, throwOnError: false);
            }
            catch (Exception)
            {
                // An assembly that cannot be probed is not the generator's
            }

            if (type != null) yield return type;
        }
    }
}

/// <summary>
///     GH-6413. The OpenAPI generators that need an application's own filter to describe several union cases on one
///     status code as <c>oneOf</c>. See <see cref="WolverineHttpOptions.UnionOneOfFiltersRegistered" />
/// </summary>
[Flags]
public enum OpenApiGenerators
{
    None = 0,

    /// <summary>Swashbuckle, with an <c>IOperationFilter</c> registered through <c>AddSwaggerGen()</c></summary>
    Swashbuckle = 1,

    /// <summary>NSwag, with an <c>IOperationProcessor</c> registered through <c>AddOpenApiDocument()</c></summary>
    NSwag = 2
}
