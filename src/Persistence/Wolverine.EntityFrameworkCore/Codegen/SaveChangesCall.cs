using System.Reflection;
using JasperFx.CodeGeneration.Frames;
using Wolverine.Persistence;

namespace Wolverine.EntityFrameworkCore.Codegen;

/// <summary>
///     GH-6551. The EF Core transaction middleware's <c>SaveChangesAsync()</c>: the same call as before, marked as a commit
///     so an <c>OnCommitFailed</c> method catches a failure of it
/// </summary>
internal class SaveChangesCall : MethodCall, ICommitFrame
{
    public SaveChangesCall(Type dbContextType, MethodInfo saveChangesAsync) : base(dbContextType, saveChangesAsync)
    {
    }
}
