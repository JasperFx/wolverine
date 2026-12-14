namespace Wolverine.Persistence;

/// <summary>
///     GH-6551. Marks a generated code frame that commits a chain's unit of work, such as Marten's
///     <c>SaveChangesAsync()</c> or the commit of an EF Core transaction. A chain's <c>OnCommitFailed</c> methods run in a
///     catch block around these frames, and only around these frames.
/// </summary>
public interface ICommitFrame;
