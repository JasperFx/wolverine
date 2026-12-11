using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Util;

namespace Wolverine.Http.Policies;

internal class WriteProblemDetailsIfNull : AsyncFrame
{
    private readonly Type _entityType;
    private Variable? _entity;
    private Variable? _httpContext;

    public WriteProblemDetailsIfNull(Variable entity, Variable? identity, string message, int statusCode = 400)
    {
        _entity = entity;
        _entityType = entity.VariableType;
        Identity = identity;
        Message = message;
        StatusCode = statusCode;

        uses.Add(entity);
        if (Identity != null)
        {
            uses.Add(Identity);
        }
    }

    /// <summary>
    ///     GH-6275. For a value that is found by its type when the code is generated, as a <c>[Required]</c>
    ///     parameter is
    /// </summary>
    public WriteProblemDetailsIfNull(Type entityType, string message, int statusCode)
    {
        _entityType = entityType;
        Message = message;
        StatusCode = statusCode;
    }

    public Variable Entity => _entity ?? throw new InvalidOperationException("The entity variable is not resolved yet");

    /// <summary>
    /// Null when the entity was not addressed by a single identity value, which
    /// <c>AddStopConditionIfNull</c> allows for. <c>WriteMissingResourceProblem</c> already accepts a null
    /// identity.
    /// </summary>
    public Variable? Identity { get; }

    /// <summary>
    ///     GH-6275. True when this frame answers in place of the empty 404 of
    ///     <see cref="SetStatusCodeAndReturnIfEntityIsNullFrame" />, under
    ///     <see cref="WolverineHttpOptions.MissingResourceBody" />, so it keeps that frame's exact condition
    /// </summary>
    public bool InPlaceOfEmpty404 { get; init; }

    public string Message { get; }
    public int StatusCode { get; }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        // As SetStatusCodeAndReturnIfEntityIsNullFrame: a load method that returned (entity, ProblemDetails) and
        // already answered with a 404 problem of its own takes no further action
        ValueTypeReturnVariable.TupleVariable? problemDetailsVariable = null;
        if (InPlaceOfEmpty404 && _entity!.Creator is MethodCall { ReturnVariable: ValueTypeReturnVariable vrv })
            problemDetailsVariable = vrv.Inners.FirstOrDefault(v => v.Inner.VariableType == typeof(ProblemDetails));

        writer.WriteComment("Write ProblemDetails if this required object is null");
        writer.Write(
            $"BLOCK:if ({_entity!.Usage} == null{(problemDetailsVariable == null ? "" : $" && {problemDetailsVariable.Inner.Usage}.Status != 404")})");

        var identity = Identity?.Usage ?? "null";

        // The message can come straight from an [Entity(MissingMessage = "...")], so it is only ever
        // emitted as an escaped literal — see ToStringLiteral for why Constant.For will not do.
        var literal = Message.ToStringLiteral();
        var resourceType = $"typeof({_entityType.FullNameInCode()})";

        if (Identity != null && Message.Contains("{0}"))
        {
            writer.Write($"await {nameof(HttpHandler.WriteMissingResourceProblem)}({_httpContext!.Usage}, {StatusCode}, string.Format({literal}, {identity}), {identity}, {resourceType});");
        }
        else
        {
            writer.Write($"await {nameof(HttpHandler.WriteMissingResourceProblem)}({_httpContext!.Usage}, {StatusCode}, {literal}, {identity}, {resourceType});");
        }

        writer.Write("return;");

        writer.FinishBlock();

        Next?.GenerateCode(method, writer);

    }

    /// <summary>
    ///     GH-6438. The F# form of <see cref="GenerateCode" />. F# has no early <c>return</c>, so the rest of the chain
    ///     goes in the <c>else</c> branch.
    /// </summary>
    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        ValueTypeReturnVariable.TupleVariable? problemDetailsVariable = null;
        if (InPlaceOfEmpty404 && _entity!.Creator is MethodCall { ReturnVariable: ValueTypeReturnVariable vrv })
            problemDetailsVariable = vrv.Inners.FirstOrDefault(v => v.Inner.VariableType == typeof(ProblemDetails));

        var abort = Wolverine.Configuration.FSharpEmitHelpers.AbortExpression(method);

        writer.WriteComment("Write ProblemDetails if this required object is null");

        var condition = $"isNull (box {_entity!.FSharpUsage})";
        if (problemDetailsVariable != null)
        {
            var status = $"{problemDetailsVariable.Inner.FSharpUsage}.{nameof(ProblemDetails.Status)}";
            condition += $" && not ({status}.HasValue && {status}.Value = 404)";
        }

        writer.Write($"BLOCK:if {condition} then");

        var identity = Identity == null ? "null" : $"box {Identity.FSharpUsage}";
        var literal = Message.ToStringLiteral();
        var resourceType = $"typeof<{_entityType.FSharpName()}>";
        var message = Identity != null && Message.Contains("{0}")
            ? $"System.String.Format({literal}, {identity})"
            : literal;

        writer.Write(
            $"do! this.{nameof(HttpHandler.WriteMissingResourceProblem)}({_httpContext!.FSharpUsage}, {StatusCode}, {message}, {identity}, {resourceType})");
        writer.FinishBlock();

        writer.Write("BLOCK:else");
        if (Next != null)
        {
            Next.GenerateFSharpCode(method, writer);
        }
        else
        {
            writer.Write(abort);
        }

        writer.FinishBlock();
    }


    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        if (_entity == null)
        {
            _entity = chain.FindVariable(_entityType);
            yield return _entity;
        }

        _httpContext = chain.FindVariable(typeof(HttpContext));
        yield return _httpContext;
    }
}
