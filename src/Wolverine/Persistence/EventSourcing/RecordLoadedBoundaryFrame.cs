using System.ComponentModel;
using System.Diagnostics;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using JasperFx.Events.Tags;
using Wolverine.Runtime;

namespace Wolverine.Persistence.EventSourcing;

/// <summary>
///     GH-4940. Called by Wolverine's generated code for every Dynamic Consistency Boundary load, so a tracked
///     session can say which tag query a handler's decision was consistent over. Not for application code.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class DcbBoundaryTracking
{
    /// <summary>
    ///     Record that the work <paramref name="context" /> is handling loaded <paramref name="modelType" /> over
    ///     <paramref name="query" />. Does nothing unless a tracked session is active, which is only ever in a test.
    /// </summary>
    public static void Record(MessageContext context, Type modelType, EventTagQuery query)
    {
        if (context.Runtime is WolverineRuntime { ActiveSession: not null } runtime)
        {
            runtime.RecordLoadedBoundary(context, modelType, query);
        }
    }

    /// <summary>
    ///     GH-6054. Record that the work <paramref name="context" /> is handling (null for an HTTP endpoint with no
    ///     message context) loaded <paramref name="boundary" /> over <paramref name="query" />: an
    ///     <c>wolverine.dcb.boundary.loaded</c> event on the current activity, when one is listened to, and the
    ///     tracked session's record, when one is active.
    /// </summary>
    public static void Loaded<T>(MessageContext? context, EventTagQuery query, IEventBoundary<T> boundary)
        where T : class
    {
        Activity.Current.RecordDcbBoundaryLoaded(typeof(T), query, boundary.Events, boundary.LastSeenSequence);

        if (context != null)
        {
            Record(context, typeof(T), query);
        }
    }
}

/// <summary>
///     GH-4940. Added by <see cref="DcbModelAttribute" /> beside the store's own boundary load frame, so the
///     recording is one frame in core rather than one per store: it reads the same <see cref="EventTagQuery" />
///     variable the store's <c>FetchForWritingByTags</c> call does.
/// </summary>
internal class RecordLoadedBoundaryFrame : SyncFrame
{
    private readonly Variable _boundary;
    private Variable? _context;
    private Variable? _query;

    public RecordLoadedBoundaryFrame(Variable boundary)
    {
        _boundary = boundary;
        uses.Add(boundary);
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _query = chain.FindVariable(typeof(EventTagQuery));
        yield return _query;

        // Every message handler has one, and an HTTP endpoint that opens an outbox session has one too. A
        // chain without one has no tracked session to tell, but still has an activity to record on
        _context = chain.TryFindVariable(typeof(MessageContext), VariableSource.All);
        if (_context != null) yield return _context;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteLine(
            $"{typeof(DcbBoundaryTracking).FullNameInCode()}.{nameof(DcbBoundaryTracking.Loaded)}({_context?.Usage ?? "null"}, {_query!.Usage}, {_boundary.Usage});");

        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteLine(
            $"{typeof(DcbBoundaryTracking).FSharpName()}.{nameof(DcbBoundaryTracking.Loaded)}({_context?.FSharpUsage ?? "null"}, {_query!.FSharpUsage}, {_boundary.FSharpUsage})");

        Next?.GenerateFSharpCode(method, writer);
    }
}
