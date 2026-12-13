using System.Diagnostics.CodeAnalysis;
using JasperFx.Core.Reflection;

namespace Wolverine.Http;

public partial class HttpChain
{
    /// <summary>
    ///     GH-6284. The status endpoint Wolverine generated for this endpoint, which returns
    ///     <see cref="AcceptedOperation{TOperation}" />. Null for any other endpoint
    /// </summary>
    public HttpChain? OperationStatusChain { get; internal set; }

    /// <summary>
    ///     GH-6284. On a generated status endpoint, the endpoint that starts the saga or actor it reports on. Null for
    ///     any other endpoint
    /// </summary>
    public HttpChain? OperationStatusOf { get; internal set; }

    /// <summary>
    ///     GH-6284. Does this endpoint answer with <see cref="AcceptedOperation{TOperation}" />, and for which saga or
    ///     actor type? Read from the declared response type only
    /// </summary>
    internal bool TryFindAcceptedOperation([NotNullWhen(true)] out Type? operationType)
    {
        operationType = null;
        if (ResourceType == null || !ResourceType.Closes(typeof(AcceptedOperation<>))) return false;

        var type = ResourceType;
        while (type != null && !(type.IsGenericType && type.GetGenericTypeDefinition() == typeof(AcceptedOperation<>)))
        {
            type = type.BaseType;
        }

        operationType = type?.GetGenericArguments()[0];
        return operationType != null;
    }
}
