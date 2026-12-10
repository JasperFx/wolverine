using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;

namespace Wolverine.Http.Resources;

/// <summary>
///     GH-6406. Finds the OpenAPI generators registered in an application that cannot describe several union cases on
///     one status code. Microsoft.AspNetCore.OpenApi can, through <c>UnionSharedStatusResponseTransformer</c>.
///     Swashbuckle and NSwag would document only one of the cases, so while either is registered such a union is
///     refused (GH-6413). Wolverine.Http references neither package, so they are found by type name.
/// </summary>
internal static class OpenApiGeneratorDetection
{
    // The service each generator's registration method adds: AddSwaggerGen(), and AddOpenApiDocument() or
    // AddSwaggerDocument()
    private static readonly (string ServiceTypeName, string Generator)[] _generators =
    [
        ("Swashbuckle.AspNetCore.Swagger.ISwaggerProvider", "Swashbuckle"),
        ("NSwag.AspNetCore.OpenApiDocumentRegistration", "NSwag")
    ];

    /// <summary>
    ///     The names of the registered generators that cannot describe several cases on one status code, such as
    ///     "Swashbuckle", or null when there are none
    /// </summary>
    public static string? WithoutUnionOneOf(IServiceProvider services)
    {
        var isService = services.GetService<IServiceProviderIsService>();
        if (isService == null) return null;

        var found = _generators
            .Where(generator => findTypes(generator.ServiceTypeName).Any(isService.IsService))
            .Select(x => x.Generator)
            .ToArray();

        return found.Length == 0 ? null : string.Join(" and ", found);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Looks for Swashbuckle or NSwag service types by name only to decide whether to refuse a union at startup. A trimmed application that lost the type does not have that generator registered either.")]
    private static IEnumerable<Type> findTypes(string fullName)
    {
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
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
