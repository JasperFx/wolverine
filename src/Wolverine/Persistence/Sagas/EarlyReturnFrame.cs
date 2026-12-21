using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;

namespace Wolverine.Persistence.Sagas;

/// <summary>
///     Leaves a generated saga handler early (a timeout for a saga that no longer exists, the start of a retained saga
///     that already completed). JasperFx's <see cref="ReturnFrame" /> always writes a bare <c>return;</c>, which does
///     not compile in a handler that is entirely synchronous, such as one over the in-memory saga storage, because that
///     method is not <c>async</c> and has to return a <see cref="Task" />. Found by GH-6821's saga timeout test.
/// </summary>
internal class EarlyReturnFrame : SyncFrame
{
    private readonly ReturnFrame _inner = new();

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.Write(method.AsyncMode is AsyncMode.AsyncTask or AsyncMode.None
            ? "return;"
            : $"return {typeof(Task).FullName}.{nameof(Task.CompletedTask)};");
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        _inner.GenerateFSharpCode(method, writer);
    }
}
