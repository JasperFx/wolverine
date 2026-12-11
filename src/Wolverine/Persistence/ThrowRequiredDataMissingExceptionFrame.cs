using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Wolverine.Util;

namespace Wolverine.Persistence;

internal class ThrowRequiredDataMissingExceptionFrame : SyncFrame
{
    public Variable Entity { get; }

    /// <summary>
    /// Null when the entity was not addressed by a single identity value, which
    /// <c>AddStopConditionIfNull</c> allows for. The message is then used as it stands instead of
    /// being substituted into.
    /// </summary>
    public Variable? Identity { get; }

    public string Message { get; }
    
    public ThrowRequiredDataMissingExceptionFrame(Variable entity, Variable? identity, string message)
    {
        Entity = entity;
        Identity = identity;
        Message = message;
        
        uses.Add(Entity);
        if (Identity != null)
        {
            uses.Add(Identity);
        }
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment("Write ProblemDetails if this required object is null");
        writer.Write($"BLOCK:if ({Entity.Usage} == null)");

        // The message can come straight from an [Entity(MissingMessage = "...")], so it is only ever
        // emitted as an escaped literal — see ToStringLiteral for why Constant.For will not do.
        var literal = Message.ToStringLiteral();
        var exceptionType = typeof(RequiredDataMissingException).FullNameInCode();

        if (Identity != null && Message.Contains("{0}"))
        {
            writer.Write($"throw new {exceptionType}(string.Format({literal}, {Identity.Usage}));");
        }
        else if (Identity != null && Message.Contains("{Id}"))
        {
            var toStringExpression = Identity.VariableType.IsValueType
                ? $"{Identity.Usage}.ToString()"
                : $"{Identity.Usage}?.ToString() ?? \"\"";

            writer.Write($"throw new {exceptionType}({literal}.Replace(\"{{Id}}\", {toStringExpression}));");
        }
        else
        {
            // Either there is no identity to substitute, or the message never asked for one, so it
            // goes out as it stands.
            writer.Write($"throw new {exceptionType}({literal});");
        }

        writer.FinishBlock();
        Next?.GenerateCode(method, writer);
    }

    /// <summary>
    ///     GH-6438. The F# form of <see cref="GenerateCode" />. <c>raise</c> leaves the method, so the rest of the
    ///     chain follows the <c>if</c> as it does in C#.
    /// </summary>
    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment("Throw RequiredDataMissingException if this required object is null");
        writer.Write($"BLOCK:if isNull (box {Entity.FSharpUsage}) then");

        var literal = Message.ToStringLiteral();
        var exceptionType = typeof(RequiredDataMissingException).FSharpName();

        if (Identity != null && Message.Contains("{0}"))
        {
            writer.Write($"raise ({exceptionType}(System.String.Format({literal}, box {Identity.FSharpUsage})))");
        }
        else if (Identity != null && Message.Contains("{Id}"))
        {
            var toStringExpression = Identity.VariableType.IsValueType
                ? $"{Identity.FSharpUsage}.ToString()"
                : $"(if isNull (box {Identity.FSharpUsage}) then \"\" else {Identity.FSharpUsage}.ToString())";

            writer.Write($"raise ({exceptionType}({literal}.Replace(\"{{Id}}\", {toStringExpression})))");
        }
        else
        {
            writer.Write($"raise ({exceptionType}({literal}))");
        }

        writer.FinishBlock();
        Next?.GenerateFSharpCode(method, writer);
    }
}
