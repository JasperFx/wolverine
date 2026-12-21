using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;

namespace Wolverine.Runtime.Handlers;

/// <summary>
///     GH-6739. Supplies the built-in <c>DateTimeOffset now</c> (or <c>DateTime now</c>) handler and endpoint argument
///     from the registered <see cref="TimeProvider" />, so that a test's <c>FakeTimeProvider</c> or Bobcat's shared
///     spec clock controls it, as it already controls Wolverine's scheduling (<c>DurabilitySettings.Clock</c>). It used
///     to be <c>DateTimeOffset.UtcNow</c>, which no test clock could reach.
///
///     <para>
///         Wolverine always registers <see cref="TimeProvider.System" /> when the application registers no
///         <see cref="TimeProvider" /> of its own (GH-6449), so without one the value is the real clock, as before.
///         The provider is a singleton, so the generated handler takes it once, as a constructor argument, and the per
///         message cost is the one <see cref="TimeProvider.GetUtcNow" /> call.
///     </para>
/// </summary>
internal class ApplicationClockVariableSource : IVariableSource
{
    public bool Matches(Type type)
    {
        return type == typeof(DateTimeOffset) || type == typeof(DateTime);
    }

    public Variable Create(Type type)
    {
        return new CurrentTimeFromClockFrame(type).Variable;
    }
}

internal class CurrentTimeFromClockFrame : SyncFrame
{
    private Variable? _clock;

    public CurrentTimeFromClockFrame(Type type)
    {
        Variable = new Variable(type, this);
    }

    public Variable Variable { get; }

    private string suffix => Variable.VariableType == typeof(DateTime) ? $".{nameof(DateTimeOffset.UtcDateTime)}" : "";

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _clock = chain.FindVariable(typeof(TimeProvider));
        yield return _clock;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.Write($"var {Variable.Usage} = {_clock!.Usage}.{nameof(TimeProvider.GetUtcNow)}(){suffix};");
        Next?.GenerateCode(method, writer);
    }

    /// <summary>GH-6414. The F# form of <see cref="GenerateCode" /></summary>
    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.Write($"let {Variable.Usage} = {_clock!.FSharpUsage}.{nameof(TimeProvider.GetUtcNow)}(){suffix}");
        Next?.GenerateFSharpCode(method, writer);
    }
}
