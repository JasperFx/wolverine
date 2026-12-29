using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;

namespace Wolverine.SignalR.Internals;

/// <summary>
///     GH-7089. Makes <see cref="SignalRCaller" /> a parameter that handler and middleware methods can take
/// </summary>
internal class SignalRCallerVariableSource : IVariableSource
{
    public bool Matches(Type type) => type == typeof(SignalRCaller);

    public Variable Create(Type type) => new SignalRCallerFrame().Caller;
}

internal class SignalRCallerFrame : SyncFrame
{
    private Variable? _context;

    public SignalRCallerFrame()
    {
        Caller = new Variable(typeof(SignalRCaller), "signalRCaller", this);
    }

    public Variable Caller { get; }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _context = chain.FindVariable(typeof(IMessageContext));
        yield return _context;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteLine(
            $"var {Caller.Usage} = {typeof(SignalRWolverineExtensions).FullNameInCode()}.{nameof(SignalRWolverineExtensions.GetSignalRCaller)}({_context!.Usage});");
        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteLine(
            $"let {Caller.FSharpUsage} = {typeof(SignalRWolverineExtensions).FSharpName()}.{nameof(SignalRWolverineExtensions.GetSignalRCaller)}({_context!.FSharpUsage})");
        Next?.GenerateFSharpCode(method, writer);
    }
}
