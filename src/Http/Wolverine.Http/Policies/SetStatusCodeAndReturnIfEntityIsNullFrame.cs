using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Wolverine.Http.Policies;

internal class SetStatusCodeAndReturnIfEntityIsNullFrame : SyncFrame
{
    private readonly Type _entityType;
    private readonly int _statusCode;
    private Variable? _httpResponse;
    private Variable? _entity;

    public SetStatusCodeAndReturnIfEntityIsNullFrame(Type entityType, int statusCode = 404)
    {
        _entityType = entityType;
        _statusCode = statusCode;
    }

    public SetStatusCodeAndReturnIfEntityIsNullFrame(Variable entity, int statusCode = 404)
    {
        _entity = entity;
        _entityType = entity.VariableType;
        _statusCode = statusCode;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        ValueTypeReturnVariable.TupleVariable? problemDetailsVariable = null;
        if (_entity?.Creator is MethodCall { ReturnVariable: ValueTypeReturnVariable vrv })
            problemDetailsVariable = vrv.Inners.FirstOrDefault(v => v.Inner.VariableType == typeof(ProblemDetails));
        writer.WriteComment($"{_statusCode} if this required object is null");
        if (problemDetailsVariable != null)
            writer.WriteComment($"Take no action if {problemDetailsVariable.Inner.Usage}.Status == 404");
        writer.Write(
            $"BLOCK:if ({_entity!.Usage} == null{(problemDetailsVariable == null ? "" : $" && {problemDetailsVariable.Inner.Usage}.Status != 404")})");
        writer.Write($"{_httpResponse!.Usage}.{nameof(HttpResponse.StatusCode)} = {_statusCode};");
        if (method.AsyncMode == AsyncMode.ReturnCompletedTask)
            writer.Write($"return {typeof(Task).FullNameInCode()}.{nameof(Task.CompletedTask)};");
        else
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
        if (_entity?.Creator is MethodCall { ReturnVariable: ValueTypeReturnVariable vrv })
            problemDetailsVariable = vrv.Inners.FirstOrDefault(v => v.Inner.VariableType == typeof(ProblemDetails));

        var abort = Wolverine.Configuration.FSharpEmitHelpers.AbortExpression(method);

        writer.WriteComment($"{_statusCode} if this required object is null");
        if (problemDetailsVariable != null)
            writer.WriteComment($"Take no action if {problemDetailsVariable.Inner.Usage}.Status == 404");

        var condition = $"isNull (box {_entity!.FSharpUsage})";
        if (problemDetailsVariable != null)
        {
            var status = $"{problemDetailsVariable.Inner.FSharpUsage}.{nameof(ProblemDetails.Status)}";
            condition += $" && not ({status}.HasValue && {status}.Value = 404)";
        }

        writer.Write($"BLOCK:if {condition} then");
        writer.Write($"{_httpResponse!.FSharpUsage}.{nameof(HttpResponse.StatusCode)} <- {_statusCode}");
        writer.Write(abort);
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
        _entity ??= chain.FindVariable(_entityType);
        yield return _entity;

        _httpResponse = chain.FindVariable(typeof(HttpResponse));
        yield return _httpResponse;
    }
}