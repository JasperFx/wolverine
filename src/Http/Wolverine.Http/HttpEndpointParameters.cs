using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using ImTools;

namespace Wolverine.Http;

/// <summary>
///     GH-6276. The <see cref="ParameterInfo" /> of an endpoint method's parameter, for a
///     <c>BindAsync(HttpContext, ParameterInfo)</c> binder. Public only because generated code calls it.
/// </summary>
/// <remarks>
///     GH-6567. A class of its own rather than a static method of <see cref="HttpHandler" />, which every generated
///     endpoint class derives from. The generated <c>HttpAotRoots</c> roots each of those with
///     <c>[DynamicDependency(DynamicallyAccessedMemberTypes.All)]</c>, and that reached the inherited static method, whose
///     parameter carries <c>[DynamicallyAccessedMembers]</c>: ILC reported IL2111 once per endpoint in every Native AOT
///     publish of a Wolverine.Http application. Here nothing roots the class by reflection, and the generated call passes
///     <c>typeof()</c> of the endpoint class, which satisfies the annotation statically.
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class HttpEndpointParameters
{
    private static ImHashMap<string, ParameterInfo> _parameters = ImHashMap<string, ParameterInfo>.Empty;

    /// <summary>
    ///     The parameter at <paramref name="position" /> of the method named <paramref name="methodName" /> on
    ///     <paramref name="handlerType" />. Cached after the first lookup.
    /// </summary>
    public static ParameterInfo Find(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicMethods | DynamicallyAccessedMemberTypes.NonPublicMethods)]
        Type handlerType, string methodName, int position)
    {
        var key = $"{handlerType.FullName}.{methodName}.{position}";
        if (_parameters.TryFind(key, out var parameter)) return parameter;

        parameter = handlerType
            .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance)
            .Where(x => x.Name == methodName && x.GetParameters().Length > position)
            .Select(x => x.GetParameters()[position])
            .First();

        _parameters = _parameters.AddOrUpdate(key, parameter);
        return parameter;
    }
}
