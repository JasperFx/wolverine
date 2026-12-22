using Wolverine.Util;
using System.Data.Common;
using System.Reflection;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Configuration;
using Wolverine.Runtime;

namespace Wolverine.Http.CodeGen;

internal class ReadJsonBody : AsyncFrame
{
    public ReadJsonBody(ParameterInfo parameter)
    {
        var parameterName = parameter.Name!;
        if (parameterName == "_")
        {
            parameterName = Variable.DefaultArgName(parameter.ParameterType);
        }

        Variable = new Variable(parameter.ParameterType, parameterName, this);
    }

    public ReadJsonBody(Type requestType)
    {
        Variable = new Variable(requestType, this);
    }

    public Variable Variable { get; }

    /// <summary>
    /// When true the body is optional: a request with no body binds null and continues rather than
    /// returning 400. Set for a nullable body parameter (GH-4935) and for a nullable [FromBody] member
    /// inside an [AsParameters] type (GH-3135).
    /// </summary>
    public bool Optional { get; init; }

    /// <summary>
    /// When true a JSON <c>null</c> body answers 400 rather than binding null. Set for a non-nullable body when
    /// <see cref="WolverineHttpOptions.RejectNullRequestBodies"/> is on.
    /// </summary>
    public bool RejectNull { get; init; }

    private string readMethodName => RejectNull ? nameof(HttpHandler.ReadNonNullJsonAsync) : nameof(HttpHandler.ReadJsonAsync);

    /// <summary>
    ///     GH-6278. The [Reads] methods that read other content types, when the endpoint negotiates media types. JSON
    ///     is always the last reader offered
    /// </summary>
    internal IReadOnlyList<ContentNegotiation.ContentTypeReader> Readers { get; init; } = [];

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        if (Readers.Count > 0)
        {
            writeNegotiatedRead(method, writer);
            return;
        }

        writer.WriteComment("Reading the request body via JSON deserialization");
        var optionalArg = Optional ? ", true" : "";
        writer.Write(
            $"var ({Variable.Usage}, jsonContinue) = await {readMethodName}<{Variable.VariableType.FullNameInCode()}>(httpContext{optionalArg});");
        writer.Write(
            $"if (jsonContinue == {typeof(HandlerContinuation).FullNameInCode()}.{nameof(HandlerContinuation.Stop)}) return;");

        Next?.GenerateCode(method, writer);
    }

    private void writeNegotiatedRead(GeneratedMethod method, ISourceWriter writer)
    {
        var offered = string.Join("|", Readers.Select(x => x.ContentType).Append("application/json"));
        var typeName = Variable.VariableType.FullNameInCode();
        var index = $"{Variable.Usage}_reader";

        writer.WriteComment("GH-6278: the request Content-Type selects the reader, 415 when none reads it");
        writer.Write($"{typeName} {Variable.Usage} = default;");
        writer.Write(
            $"var {index} = {typeof(HttpHandler).FullNameInCode()}.{nameof(HttpHandler.NegotiateReader)}(httpContext, {offered.ToStringLiteral()});");

        for (var i = 0; i < Readers.Count; i++)
        {
            var reader = Readers[i];
            writer.Write($"BLOCK:{(i == 0 ? "if" : "else if")} ({index} == {i})");
            var call = $"{reader.HandlerType.FullNameInCode()}.{reader.Method.Name}(httpContext)";
            writer.Write(reader.IsAsync ? $"{Variable.Usage} = await {call};" : $"{Variable.Usage} = {call};");
            writer.FinishBlock();
        }

        writer.Write($"BLOCK:else if ({index} == {Readers.Count})");
        var optionalArg = Optional ? ", true" : "";
        writer.Write(
            $"var ({Variable.Usage}_json, jsonContinue) = await {readMethodName}<{typeName}>(httpContext{optionalArg});");
        writer.Write(
            $"if (jsonContinue == {typeof(HandlerContinuation).FullNameInCode()}.{nameof(HandlerContinuation.Stop)}) return;");
        writer.Write($"{Variable.Usage} = {Variable.Usage}_json;");
        writer.FinishBlock();

        writer.Write("BLOCK:else");
        writer.Write("httpContext.Response.StatusCode = 415;");
        writer.Write("return;");
        writer.FinishBlock();

        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        if (Readers.Count > 0)
        {
            throw new NotSupportedException("F# code generation does not support [Reads] content negotiation (GH-6278) yet");
        }

        writer.WriteComment("Reading the request body via JSON deserialization");

        // ReadJsonAsync is an inherited *instance* method on HttpHandler (qualified with the member's
        // `this` self identifier, jasperfx#393) returning (body, continuation). F# has no early
        // `return`, so the abort guard renders the rest of the chain inside its `else` branch.
        var optionalArg = Optional ? ", true" : "";
        // ReadJsonAsync returns ValueTask<(T?, HandlerContinuation)> — a struct (value) tuple.
        // F# requires `let! struct (a, b) =` for struct tuple destructuring.
        writer.Write(
            $"let! struct ({Variable.Usage}, jsonContinue) = this.{readMethodName}<{Variable.VariableType.FSharpName()}>(httpContext{optionalArg})");

        // GH-6753. Middleware that returns the request type replaces the request (`request <- Before(request)`), which
        // needs a mutable binding, and a value bound by a tuple pattern cannot be declared mutable
        if (Variable.Mutable)
        {
            writer.Write($"let mutable {Variable.Usage} = {Variable.Usage}");
        }

        var condition = $"jsonContinue = {typeof(HandlerContinuation).FSharpName()}.{nameof(HandlerContinuation.Stop)}";
        FSharpEmitHelpers.WriteAbortGuard(writer, method, condition, Next);
    }
}

internal class JsonBodyParameterStrategy : IParameterStrategy
{
    public bool TryMatch(HttpChain chain, IServiceContainer container, ParameterInfo parameter, out Variable? variable)
    {
        variable = default!;

        if (chain.HttpMethods.Contains("GET"))
        {
            return false;
        }

        if (parameter.HasAttribute<NotBodyAttribute>())
        {
            return false;
        }

        if (parameter.HasAttribute<FromFormAttribute>())
        {
            return false;
        }

        if (parameter.HasAttribute<AsParametersAttribute>())
        {
            return false;
        }

        // GH-3538: an injected EF Core DbContext (e.g. a Wolverine-managed / conjoined
        // tenant DbContext) is a concrete type, so when it is the only complex parameter on
        // a POST/PUT endpoint the body inference below would otherwise decide it *is* the
        // JSON request body and 400 with "Invalid JSON format". A DbContext is always a
        // service/builder-provided parameter, never the request body — leave it for the
        // service-resolution path. Checked by base-type name so Wolverine.Http need not
        // reference Microsoft.EntityFrameworkCore.
        if (IsDbContext(parameter.ParameterType))
        {
            return false;
        }

        // GH-6886: an NpgsqlConnection or SqlTransaction is concrete as well, and it is the server's to supply
        // ([SqlTransaction] or AutoApplySqlTransactions()), never the request body
        if (parameter.ParameterType.CanBeCastTo<DbConnection>() || parameter.ParameterType.CanBeCastTo<DbTransaction>())
        {
            return false;
        }

        if (chain.RequestType == null && parameter.ParameterType.IsConcrete())
        {
            // GH-5679: a value an earlier middleware frame already creates -- say the state a Before method hands to
            // its After and Finally -- belongs to the server and is never the request body. This only comes up when
            // middleware is installed while the endpoint's own parameters are still being matched, as a custom
            // IParameterStrategy can do, because the chain has not settled whether it has a request body yet
            if (chain.Middleware.Any(frame => frame.Creates.Any(x => x.VariableType == parameter.ParameterType)))
            {
                return false;
            }

            // GH-3863: a concrete type registered with the application container is a service
            // dependency, not an inferred JSON body. Keep [FromBody] as the explicit override for
            // applications that intentionally register a request body type as a service.
            // HasRegistrationFor() also includes concrete types JasperFx can construct on demand,
            // so inspect explicit registrations. Only unkeyed registrations suppress body
            // inference; a keyed-only registration leaves an unannotated parameter as a body.
            if (!parameter.HasAttribute<FromBodyAttribute>() &&
                container.FindMatchingServices(type => type == parameter.ParameterType)
                    .Any(x => !x.IsKeyedService))
            {
                return false;
            }

            // GH-4935 (question 2): a NULLABLE body parameter is an optional body, as it is in minimal
            // APIs -- a request with no body binds null and the endpoint runs, and OpenAPI reports the
            // request body as not required. This used to be true only of a nullable [FromBody] member
            // inside an [AsParameters] type (GH-3135); a top-level `Payload? body` was still required.
            chain.RequestBodyIsOptional = AsParametersBindingFrame.IsNullableMember(parameter);
            chain.RequestBodyIsNonNullable = AsParametersBindingFrame.IsNonNullableReferenceMember(parameter);

            // It *could* be used twice, so let's watch out for this!
            chain.RequestBodyVariable ??= Usage == JsonUsage.SystemTextJson
                ? new ReadJsonBody(parameter) { Optional = chain.RequestBodyIsOptional, RejectNull = chain.RequestBodyRejectsNull, Readers = chain.ContentTypeReaders(parameter.ParameterType) }.Variable
                : requireNewtonsoftCodeGen().CreateReadJsonBodyVariable(parameter);

            variable = chain.RequestBodyVariable;

            // Oh, this does NOT make me feel good!
            chain.RequestType = parameter.ParameterType;
            return true;
        }

        return false;
    }

    // Walks the base-type chain looking for Microsoft.EntityFrameworkCore.DbContext by full
    // name, so the core Wolverine.Http assembly doesn't take a dependency on EF Core. GH-3538.
    internal static bool IsDbContext(Type type)
    {
        var current = type;
        while (current != null && current != typeof(object))
        {
            if (current.FullName == "Microsoft.EntityFrameworkCore.DbContext")
            {
                return true;
            }

            current = current.BaseType;
        }

        return false;
    }

    public JsonUsage Usage { get; set; } = JsonUsage.SystemTextJson;

    /// <summary>
    ///     Set by <see cref="HttpGraph.UseNewtonsoftJson"/> when the WolverineFx.Http.Newtonsoft
    ///     companion package is wired up. Required when <see cref="Usage"/> is
    ///     <see cref="JsonUsage.NewtonsoftJson"/>.
    /// </summary>
    internal INewtonsoftHttpCodeGen? NewtonsoftCodeGen { get; set; }

    public bool TryBuildVariable(HttpChain chain, out Variable variable)
    {
        if (chain.RequestType.IsConcrete())
        {
            // It *could* be used twice, so let's watch out for this!
            chain.RequestBodyVariable ??= Usage == JsonUsage.SystemTextJson
                ? new ReadJsonBody(chain.RequestType!) { Optional = chain.RequestBodyIsOptional, RejectNull = chain.RequestBodyRejectsNull, Readers = chain.ContentTypeReaders(chain.RequestType!) }.Variable
                : requireNewtonsoftCodeGen().CreateReadJsonBodyVariable(chain.RequestType!);

            variable = chain.RequestBodyVariable;

            return true;
        }

        variable = default!;
        return false;
    }

    private INewtonsoftHttpCodeGen requireNewtonsoftCodeGen()
    {
        if (NewtonsoftCodeGen is null)
        {
            throw new InvalidWolverineHttpConfigurationException(
                $"{nameof(JsonUsage)}.{nameof(JsonUsage.NewtonsoftJson)} is selected for HTTP JSON serialization, " +
                "but no Newtonsoft codegen hook is registered. Install the WolverineFx.Http.Newtonsoft NuGet package " +
                "and call opts.UseNewtonsoftJsonForSerialization() inside MapWolverineEndpoints. " +
                "See https://wolverinefx.net/guide/http/json.html#using-newtonsoft-json.");
        }

        return NewtonsoftCodeGen;
    }
}
