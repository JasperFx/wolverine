using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using JasperFx.Events;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApiExplorer;

namespace Wolverine.Http.Resources;

internal enum UnionCaseKind
{
    /// <summary>An <see cref="IResult" />: it writes itself</summary>
    Result,

    /// <summary>An <see cref="IHttpAware" />: applied to the response, then written as JSON</summary>
    HttpAware,

    /// <summary>A <see cref="ProblemDetails" />, written as application/problem+json with its own status</summary>
    Problem,

    /// <summary>An <c>int</c>: the status code of an empty response</summary>
    StatusCode,

    /// <summary>Written as text/plain</summary>
    Text,

    /// <summary>Anything else: written as JSON</summary>
    Json
}

internal record UnionCase(Type CaseType, UnionCaseKind Kind, int? DeclaredStatusCode)
{
    public int StatusCode => DeclaredStatusCode ?? (Kind == UnionCaseKind.Problem ? 400 : 200);

    /// <summary>Is the status code of this case known from its type alone?</summary>
    public bool HasStaticStatusCode => Kind is UnionCaseKind.Json or UnionCaseKind.Text or UnionCaseKind.Problem;
}

/// <summary>
///     GH-6266. Reads a C# union resource type as a set of HTTP responses, one per case. Everything here comes
///     from the union's case types and the attributes on them, never from a method body.
/// </summary>
internal static class UnionResponse
{
    /// <summary>
    ///     The cases of a union resource type, when at least one of them carries HTTP meaning of its own: it is
    ///     an <see cref="IResult" />, an <see cref="IEndpointMetadataProvider" /> (which covers
    ///     <see cref="IHttpAware" />), a <see cref="ProblemDetails" />, or its type is marked with an ASP.NET Core
    ///     response metadata attribute such as <see cref="ProducesResponseTypeAttribute" />. A union of plain
    ///     types is left to the JSON writer, as before. Always false before .NET 11.
    /// </summary>
    /// <remarks>
    ///     The cases come back in the order the generated <c>switch</c> has to test them: a case type that
    ///     another case type derives from goes after it, or its arm would swallow the more specific one.
    /// </remarks>
    public static bool TryRead(Type? resourceType, out IReadOnlyList<UnionCase> cases)
        => TryRead(resourceType, null, out cases);

    /// <param name="sharedStatusCodesRefusedBy">
    ///     GH-6406. The OpenAPI generators in the application that cannot describe several cases on one status
    ///     code, or null when there are none. See <see cref="OpenApiGeneratorDetection" />
    /// </param>
    public static bool TryRead(Type? resourceType, string? sharedStatusCodesRefusedBy, out IReadOnlyList<UnionCase> cases)
    {
        cases = [];
        if (resourceType == null || !resourceType.IsUnion()) return false;

        // A union that writes or describes itself has taken charge already
        if (resourceType.CanBeCastTo<IResult>() || resourceType.CanBeCastTo(typeof(IEndpointMetadataProvider)))
        {
            return false;
        }

        var list = resourceType.CaseTypes().Select(read).ToList();
        if (!list.Any(hasHttpMeaning)) return false;

        assertNoCaseIsItselfAUnion(resourceType, list);
        assertSharedStatusCodesCanBeDescribed(resourceType, list, sharedStatusCodesRefusedBy);

        cases = list
            .OrderBy(x => list.Count(other => other != x && x.CaseType.IsAssignableFrom(other.CaseType)))
            .ToList();

        return true;
    }

    private static UnionCase read(Type caseType)
    {
        var declared = declaredStatusCode(caseType);

        if (caseType.CanBeCastTo<IResult>()) return new UnionCase(caseType, UnionCaseKind.Result, declared);
        if (caseType.CanBeCastTo(typeof(IHttpAware))) return new UnionCase(caseType, UnionCaseKind.HttpAware, declared);
        if (caseType.CanBeCastTo<ProblemDetails>()) return new UnionCase(caseType, UnionCaseKind.Problem, declared);
        if (caseType == typeof(int)) return new UnionCase(caseType, UnionCaseKind.StatusCode, declared);
        if (caseType == typeof(string)) return new UnionCase(caseType, UnionCaseKind.Text, declared);

        return new UnionCase(caseType, UnionCaseKind.Json, declared);
    }

    private static bool hasHttpMeaning(UnionCase @case)
    {
        return @case.Kind is UnionCaseKind.Result or UnionCaseKind.HttpAware or UnionCaseKind.Problem
               || @case.DeclaredStatusCode.HasValue
               || @case.CaseType.CanBeCastTo(typeof(IEndpointMetadataProvider));
    }

    private static int? declaredStatusCode(Type caseType)
    {
        // The type's own attribute first: a derived case may restate the status its base type declares
        for (var type = caseType; type != null && type != typeof(object); type = type.BaseType)
        {
            foreach (var attribute in type.GetCustomAttributes(false))
            {
                switch (attribute)
                {
                    case IProducesResponseTypeMetadata produces:
                        return produces.StatusCode;
                    case IApiResponseMetadataProvider provider:
                        return provider.StatusCode;
                }
            }
        }

        return null;
    }

    private static void assertNoCaseIsItselfAUnion(Type unionType, IReadOnlyList<UnionCase> cases)
    {
        var nested = cases.FirstOrDefault(x => x.CaseType.IsUnion());
        if (nested != null)
        {
            throw new InvalidUnionResponseException(
                $"The union {unionType.FullNameInCode()} cannot be used as an HTTP response: its case {nested.CaseType.FullNameInCode()} is a union itself. " +
                "List the cases of the inner union on the outer one instead.");
        }
    }

    /// <summary>
    ///     GH-6406. The cases whose status code is known from their type, grouped by status code, where more than one
    ///     case shares it. Each case is written as it is, and Microsoft.AspNetCore.OpenApi describes the group as
    ///     <c>oneOf</c> (<c>UnionSharedStatusResponseTransformer</c>)
    /// </summary>
    public static IEnumerable<IGrouping<int, UnionCase>> SharedStatusCodes(IEnumerable<UnionCase> cases)
    {
        // The status of an IResult, IHttpAware or int case is its own business and is not known from its type
        return cases
            .Where(x => x.HasStaticStatusCode)
            .GroupBy(x => x.StatusCode)
            .Where(x => x.Count() > 1);
    }

    private static void assertSharedStatusCodesCanBeDescribed(Type unionType, IReadOnlyList<UnionCase> cases,
        string? refusedBy)
    {
        var shared = SharedStatusCodes(cases).FirstOrDefault();
        if (shared == null) return;

        var caseNames = string.Join(", ", shared.Select(x => x.CaseType.FullNameInCode()));

        // Only plain cases written as JSON share a status code: one content type, and a schema per case type
        if (shared.Any(x => x.Kind != UnionCaseKind.Json))
        {
            throw new InvalidUnionResponseException(
                $"The union {unionType.FullNameInCode()} cannot be used as an HTTP response: its cases {caseNames} " +
                $"would all be written with status code {shared.Key}, and only cases written as JSON can share a status code, " +
                "not a string or a ProblemDetails. Mark the case types with different [ProducesResponseType] status codes.");
        }

        if (refusedBy != null)
        {
            throw new InvalidUnionResponseException(
                $"The union {unionType.FullNameInCode()} cannot be used as an HTTP response in this application: its cases {caseNames} " +
                $"would all be written with status code {shared.Key}, and {refusedBy} cannot describe several bodies for one status code. " +
                "Microsoft.AspNetCore.OpenApi (AddOpenApi()) describes them as oneOf by itself. For Swashbuckle or NSwag, copy the oneOf " +
                "filter from the guide, register it, and set WolverineHttpOptions.UnionOneOfFiltersRegistered (GH-6413). Or mark each case " +
                $"type with a different [ProducesResponseType] status code, or make them one case: a base type marked [ProducesResponseType({shared.Key})] with a [JsonDerivedType] " +
                "for each body, which is written as whichever body it holds. " +
                "See https://wolverinefx.net/guide/http/endpoints#several-bodies-for-one-status-code");
        }
    }
}

internal class UnionResponseWriterPolicy : IResourceWriterPolicy
{
    /// <summary>Set by <see cref="HttpGraph.UseNewtonsoftJson" /></summary>
    internal bool UsesNewtonsoft { get; set; }

    public bool TryApply(HttpChain chain)
    {
        if (!UnionResponse.TryRead(chain.ResourceType, chain.UnionSharedStatusCodesRefusedBy, out var cases)) return false;

        if (UsesNewtonsoft && cases.Any(x => x.Kind is UnionCaseKind.Json or UnionCaseKind.HttpAware))
        {
            throw new InvalidUnionResponseException(
                $"{chain.Description} returns the union {chain.ResourceType!.FullNameInCode()}, and a union response is only written with System.Text.Json. " +
                "This application uses Newtonsoft.Json for HTTP serialization.");
        }

        var resource = chain.ResourceVariable ?? chain.Method.Creates.First();
        chain.Postprocessors.Add(new WriteUnionResponseFrame(resource, cases, chain.MissingResponseBodyStatusCode));

        return true;
    }
}

internal class WriteUnionResponseFrame : AsyncFrame
{
    private readonly Variable _union;
    private readonly IReadOnlyList<UnionCase> _cases;
    private readonly int _missingStatusCode;

    public WriteUnionResponseFrame(Variable union, IReadOnlyList<UnionCase> cases, int missingStatusCode)
    {
        _union = union;
        _cases = cases;
        _missingStatusCode = missingStatusCode;
        uses.Add(union);
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        // Switching on Value with ordinary type patterns keeps the generated code free of C# 15 syntax
        writer.WriteComment("The response is a union: each case is written as its own kind of HTTP response");
        writer.Write($"BLOCK:switch ({_union.Usage}.Value)");

        for (var i = 0; i < _cases.Count; i++)
        {
            var @case = _cases[i];
            var name = $"{_union.Usage}_case{i + 1}";

            writer.Write($"BLOCK:case {@case.CaseType.FullNameInCode()} {name}:");

            switch (@case.Kind)
            {
                case UnionCaseKind.Result:
                    writer.Write($"await (({typeof(IResult).FullNameInCode()}){name}).{nameof(IResult.ExecuteAsync)}(httpContext);");
                    break;

                case UnionCaseKind.HttpAware:
                    writer.Write($"{nameof(HttpHandler.ApplyHttpAware)}({name}, httpContext);");
                    writer.Write($"await {nameof(HttpHandler.WriteJsonAsync)}(httpContext, {name}, {_missingStatusCode});");
                    break;

                case UnionCaseKind.Problem:
                    writer.Write($"await {nameof(HttpHandler.WriteProblems)}({name}, httpContext);");
                    break;

                case UnionCaseKind.StatusCode:
                    writer.Write($"httpContext.{nameof(HttpContext.Response)}.{nameof(HttpResponse.StatusCode)} = {name};");
                    break;

                case UnionCaseKind.Text:
                    writeStatusCode(writer, @case);
                    writer.Write($"await {nameof(HttpHandler.WriteString)}(httpContext, {name}, {_missingStatusCode});");
                    break;

                default:
                    writeStatusCode(writer, @case);
                    writer.Write($"await {nameof(HttpHandler.WriteJsonAsync)}(httpContext, {name}, {_missingStatusCode});");
                    break;
            }

            writer.Write("break;");
            writer.FinishBlock();
        }

        // default(TUnion) holds no case at all, and the compiler does not warn about it
        writer.Write("BLOCK:default:");
        writer.Write($"httpContext.{nameof(HttpContext.Response)}.{nameof(HttpResponse.StatusCode)} = {_missingStatusCode};");
        writer.Write("break;");
        writer.FinishBlock();

        writer.FinishBlock();

        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        throw new NotSupportedException(
            $"A C# union ({_union.VariableType.FullNameInCode()}) as the response of an endpoint is not supported with F# code generation yet.");
    }

    private static void writeStatusCode(ISourceWriter writer, UnionCase @case)
    {
        if (@case.StatusCode != 200)
        {
            writer.Write($"httpContext.{nameof(HttpContext.Response)}.{nameof(HttpResponse.StatusCode)} = {@case.StatusCode};");
        }
    }
}
