using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Wolverine.Runtime;

namespace Wolverine.Persistence.ClaimCheck.Internal;

/// <summary>
/// Makes <see cref="IMessageAttachments"/> injectable into any message handler, built from the envelope of the message
/// being handled.
/// </summary>
internal class MessageAttachmentsVariableSource : IVariableSource
{
    public bool Matches(Type type)
    {
        return type == typeof(IMessageAttachments);
    }

    public Variable Create(Type type)
    {
        return new MessageAttachmentsFrame().Attachments;
    }
}

internal class MessageAttachmentsFrame : SyncFrame
{
    private Variable _context = null!;

    public MessageAttachmentsFrame()
    {
        Attachments = new Variable(typeof(IMessageAttachments), "messageAttachments", this);
    }

    public Variable Attachments { get; }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _context = chain.FindVariable(typeof(MessageContext));
        yield return _context;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteLine(
            $"var {Attachments.Usage} = {typeof(MessageAttachments).FullNameInCode()}.For({_context.Usage});");
        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteLine(
            $"let {Attachments.Usage} = {typeof(MessageAttachments).FSharpName()}.For({_context.FSharpUsage})");
        Next?.GenerateFSharpCode(method, writer);
    }
}
