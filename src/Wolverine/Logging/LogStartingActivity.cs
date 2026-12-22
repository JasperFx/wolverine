using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Microsoft.Extensions.Logging;
using Wolverine.Configuration;
using Wolverine.Util;

namespace Wolverine.Logging;

internal class LogStartingActivity : SyncFrame
{
    private readonly Type _inputType;
    private readonly IChain _chain;
    private readonly List<AuditedMember> _members;
    private Variable? _envelope;
    private Variable? _input;
    private Variable? _logger;

    public LogStartingActivity(LogLevel level, IChain chain)
    {
        Level = level;
        _chain = chain;
        _inputType = chain.InputType()!;
        _members = chain.AuditedMembers;
    }

    public LogLevel Level { get; set; }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _envelope = chain.FindVariable(typeof(Envelope));
        yield return _envelope;

        _input = chain.FindVariable(_inputType);
        yield return _input;

        _logger = chain.FindVariable(typeof(ILogger));
        yield return _logger;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment("Application specific auditing");
        var template = _members.Any(x => x.Member.Name.EqualsIgnoreCase("id")) ? $"Starting to process {_inputType.FullNameInCode()} ({{EnvelopeId}})" : $"Starting to process {_inputType.FullNameInCode()} ({{Id}})" ;
        if (_members.Count != 0)
        {
            template += " with " + _members.Select(m => $"{m.MemberName}: {{{m.Member.Name}}}").Join(", ");
        }

        var args = new[] { $"{_envelope!.Usage}.{nameof(Envelope.Id)}" };
        args = args.Concat(_members.Select(x => $"{_input!.Usage}.{x.Member.Name}")).ToArray();

        writer.WriteLine(
            $"{_logger!.Usage}.{nameof(ILogger.Log)}({typeof(LogLevel).FullNameInCode()}.{Level.ToString()}, {template.ToStringLiteral()}, {args.Join(", ")});");
        
        Next?.GenerateCode(method, writer);
    }

    /// <summary>
    ///     GH-6753. The F# form of <see cref="GenerateCode" />. C# reaches <c>LoggerExtensions.Log</c> as an extension
    ///     method with a <c>params</c> array, which F# calls by name with the arguments boxed into the array
    /// </summary>
    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment("Application specific auditing");

        var args = new[] { $"box {_envelope!.FSharpUsage}.{nameof(Envelope.Id)}" }
            .Concat(_members.Select(x => $"box {_input!.FSharpUsage}.{x.Member.Name}"))
            .Join("; ");

        writer.WriteLine(
            $"{typeof(LoggerExtensions).FSharpName()}.{nameof(LoggerExtensions.Log)}({_logger!.FSharpUsage}, {typeof(LogLevel).FSharpName()}.{Level.ToString()}, {buildTemplate().ToStringLiteral()}, [| {args} |])");

        Next?.GenerateFSharpCode(method, writer);
    }

    private string buildTemplate()
    {
        var template = _members.Any(x => x.Member.Name.EqualsIgnoreCase("id")) ? $"Starting to process {_inputType.FullNameInCode()} ({{EnvelopeId}})" : $"Starting to process {_inputType.FullNameInCode()} ({{Id}})" ;
        if (_members.Count != 0)
        {
            template += " with " + _members.Select(m => $"{m.MemberName}: {{{m.Member.Name}}}").Join(", ");
        }

        return template;
    }
}