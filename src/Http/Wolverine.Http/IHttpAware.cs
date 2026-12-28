using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Wolverine.Configuration;
using Wolverine.Http.Resources;
using Wolverine.Runtime;

namespace Wolverine.Http;

/// <summary>
/// Interface for resource types in Wolverine.Http that need to modify
/// how the HTTP response is formatted. Use this for additional headers
/// or customized status codes
/// </summary>
public interface IHttpAware : IEndpointMetadataProvider
{
    void Apply(HttpContext context);
}

internal class HttpAwarePolicy : IHttpPolicy
{
    public void Apply(IReadOnlyList<HttpChain> chains, GenerationRules rules, IServiceContainer container)
    {
        var matching = chains.Where(x => x.ResourceType != null && x.ResourceType.CanBeCastTo(typeof(IHttpAware)));
        foreach (var chain in matching)
        {
            var resource = chain.Method.Creates.FirstOrDefault(x => x.VariableType == chain.ResourceType);
            if (resource == null)
            {
                return;
            }

            var apply = new ApplyHttpAware(resource);

            // This will have to run before any kind of resource writing
            chain.Postprocessors.Insert(0, apply);
        }
    }
}

internal class ApplyHttpAware : SyncFrame
{
    private readonly Variable _target;
    private Variable? _httpContext;

    public ApplyHttpAware(Variable target)
    {
        _target = target;
        uses.Add(target);
    }

    /// <summary>The response the endpoint returned</summary>
    public Variable Target => _target;

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _httpContext = chain.FindVariable(typeof(HttpContext));
        yield return _httpContext;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment("This response type customizes the HTTP response");
        writer.Write($"{nameof(HttpHandler.ApplyHttpAware)}({_target.Usage}, {_httpContext!.Usage});");
        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        // GH-6753. CreationResponse, AcceptResponse and the other IHttpAware responses. ApplyHttpAware is an inherited
        // instance method on HttpHandler, so it needs the generated member's `this` self identifier (jasperfx#393)
        writer.WriteComment("This response type customizes the HTTP response");
        writer.Write($"this.{nameof(HttpHandler.ApplyHttpAware)}({_target.FSharpUsage}, {_httpContext!.FSharpUsage})");
        Next?.GenerateFSharpCode(method, writer);
    }
}

/// <summary>
///     GH-7035. The first thing a catch clause of an endpoint's <c>OnCommitFailed</c> methods does: the response type set
///     the status and the <c>Location</c> of what it created before the commit, and nothing was created
/// </summary>
[FSharpEmit(Skip = true,
    Reason = "Only generated inside the C# catch clauses of CommitFailureFrame, which F# chains do not support yet.")]
internal class ResetHttpAwareAfterFailedCommit : SyncFrame
{
    private readonly Variable _target;
    private Variable? _httpContext;

    public ResetHttpAwareAfterFailedCommit(Variable target)
    {
        _target = target;
        uses.Add(target);
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _httpContext = chain.FindVariable(typeof(HttpContext));
        yield return _httpContext;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment("GH-7035. Nothing was created, so the response loses what its response type set");
        writer.Write(
            $"{typeof(HttpHandler).FullNameInCode()}.{nameof(HttpHandler.ResetHttpAwareAfterFailedCommit)}({_target.Usage}, {_httpContext!.Usage});");
        Next?.GenerateCode(method, writer);
    }
}

public static class EndpointBuilderExtensions
{
    public static EndpointBuilder RemoveStatusCodeResponse(this EndpointBuilder builder, int statusCode)
    {
        builder.Metadata.RemoveAll(x => x is IProducesResponseTypeMetadata m && m.StatusCode == statusCode);
        return builder;
    }
}

#region sample_creationresponse
/// <summary>
/// Base class for resource types that denote some kind of resource being created
/// in the system. Wolverine specific, and more efficient, version of Created<T> from ASP.Net Core
/// </summary>
public record CreationResponse([StringSyntax("Route")]string Url) : IHttpAware
{
    public static void PopulateMetadata(MethodInfo method, EndpointBuilder builder)
    {
        builder.RemoveStatusCodeResponse(200);

        var create = new MethodCall(method.DeclaringType!, method).Creates.FirstOrDefault()?.VariableType;
        var metadata = new WolverineProducesResponseTypeMetadata { Type = create, StatusCode = 201 };
        builder.Metadata.Add(metadata);
    }

    void IHttpAware.Apply(HttpContext context)
    {
        context.Response.Headers.Location = Url;
        context.Response.StatusCode = 201;
    }

    public static CreationResponse<T> For<T>(T value, string url) => new CreationResponse<T>(url, value);
}

#endregion

public record CreationResponse<T>(string Url, T Value) : CreationResponse(Url);


#region sample_acceptresponse
/// <summary>
/// Base class for resource types that denote some kind of request being accepted in the system.
/// </summary>
public record AcceptResponse(string Url) : IHttpAware
{
    /// <summary>
    ///     The <c>Location</c> of the accepted request. Virtual so <see cref="AcceptedOperation{TOperation}" /> can
    ///     fill it in from its generated status endpoint (GH-6284)
    /// </summary>
    public virtual string Url { get; init; } = Url;

    public static void PopulateMetadata(MethodInfo method, EndpointBuilder builder)
    {
        builder.RemoveStatusCodeResponse(200);

        var create = new MethodCall(method.DeclaringType!, method).Creates.FirstOrDefault()?.VariableType;
        var metadata = new WolverineProducesResponseTypeMetadata { Type = create, StatusCode = 202 };
        builder.Metadata.Add(metadata);
    }

    void IHttpAware.Apply(HttpContext context)
    {
        context.Response.Headers.Location = Url;
        context.Response.StatusCode = 202;
    }

    public static AcceptResponse<T> For<T>(T value, string url) => new AcceptResponse<T>(url, value);
}

#endregion

public record AcceptResponse<T>(string Url, T Value) : AcceptResponse(Url);