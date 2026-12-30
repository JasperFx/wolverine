using System.Net;
using System.Runtime.CompilerServices;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Microsoft.Azure.Cosmos;
using Wolverine.Persistence.Sagas;
using Wolverine.Runtime;

namespace Wolverine.CosmosDb.Internals;

/// <summary>
///     GH-6951. Called by the generated handler code of actor types stored in CosmosDB. Not meant for application code.
///     <para>
///         An actor's slot keeps a copy of it in memory between messages. A CosmosDB write is only conditional when it
///         carries the ETag the document was read at, so the ETag of every saved copy is kept with it here and handed back
///         to the next write. A copy whose ETag is unknown is not used: the message reads the actor from CosmosDB instead
///     </para>
/// </summary>
public static class CosmosDbActorMemory
{
    private static readonly ConditionalWeakTable<object, string> _etags = new();

    /// <summary>
    ///     The copy of the actor its slot keeps in memory, with the ETag it was last saved at, or null when there is no
    ///     copy to use
    /// </summary>
    public static T? TakeInMemory<T>(MessageContext context, out string? etag) where T : Saga
    {
        etag = null;
        var copy = Wolverine.Actors.ActorMemory.TakeInMemory<T>(context);
        if (copy == null || !_etags.TryGetValue(copy, out var known)) return null;

        etag = known;
        return copy;
    }

    /// <summary>
    ///     Create a new actor's document. A document already there is a <see cref="SagaConcurrencyException" />, and
    ///     the ETag it was written at is kept with the actor
    /// </summary>
    public static async Task CreateAsync<T>(Container container, T actor, bool partitionById, string identity,
        CancellationToken cancellation) where T : notnull
    {
        try
        {
            var etag = partitionById
                ? await CosmosSagaStorage.CreateReturningETagAsync(container, actor, cancellation).ConfigureAwait(false)
                : (await container.CreateItemAsync(actor, cancellationToken: cancellation).ConfigureAwait(false)).ETag;

            remember(actor, etag);
        }
        catch (CosmosException e) when (e.StatusCode == HttpStatusCode.Conflict)
        {
            _etags.Remove(actor);
            throw new SagaConcurrencyException(
                $"Actor {typeof(T).FullNameInCode()} with id {identity} cannot be started because one with that id already exists",
                e);
        }
    }

    /// <summary>
    ///     Write an actor's document if it is still at <paramref name="etag" />. One that was written since, or (GH-7110)
    ///     deleted because another node completed the actor, is a <see cref="SagaConcurrencyException" />, which the actor
    ///     runtime retries once against a fresh read. The ETag the document was written at is kept with the actor.
    ///     <para>
    ///         With an ETag the document is replaced, not upserted: an upsert creates a document that is not there, whatever
    ///         ETag it was given, so an actor that was completed elsewhere came back
    ///     </para>
    /// </summary>
    public static async Task UpsertAsync<T>(Container container, T actor, string? etag, bool partitionById,
        string identity, CancellationToken cancellation) where T : notnull
    {
        try
        {
            string? written;
            if (etag == null)
            {
                written = partitionById
                    ? await CosmosSagaStorage.UpsertReturningETagAsync(container, actor, null, cancellation).ConfigureAwait(false)
                    : (await container.UpsertItemAsync(actor, cancellationToken: cancellation).ConfigureAwait(false)).ETag;
            }
            else
            {
                written = partitionById
                    ? await CosmosSagaStorage.ReplaceReturningETagAsync(container, actor, etag, cancellation).ConfigureAwait(false)
                    : (await container.ReplaceItemAsync(actor, identity,
                        requestOptions: new ItemRequestOptions { IfMatchEtag = etag },
                        cancellationToken: cancellation).ConfigureAwait(false)).ETag;
            }

            remember(actor, written);
        }
        catch (CosmosException e) when (e.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound)
        {
            _etags.Remove(actor);
            throw new SagaConcurrencyException(
                $"Actor {typeof(T).FullNameInCode()} with id {identity} was saved or completed by another writer since this copy of it was read",
                e);
        }
    }

    /// <summary>Keep the ETag an actor was read at with it, for the eager load of a slot's actors</summary>
    internal static void Remember(object actor, string? etag) => remember(actor, etag);

    private static void remember(object actor, string? etag)
    {
        if (etag == null)
        {
            _etags.Remove(actor);
        }
        else
        {
            _etags.AddOrUpdate(actor, etag);
        }
    }

    /// <summary>For tests: the ETag kept with a copy, if any</summary>
    internal static string? ETagFor(object actor) => _etags.TryGetValue(actor, out var etag) ? etag : null;
}

/// <summary>
///     GH-6951. Writes an actor: a conditional create for a new one, or a write conditional on the ETag its copy was read
///     or last saved at
/// </summary>
internal class CosmosDbActorWriteFrame : AsyncFrame
{
    private readonly Variable _actor;
    private readonly bool _isNew;
    private readonly bool _partitionById;
    private Variable? _cancellation;
    private Variable? _container;

    public CosmosDbActorWriteFrame(Variable actor, bool isNew, bool partitionById)
    {
        _actor = actor;
        _isNew = isNew;
        _partitionById = partitionById;
        uses.Add(actor);
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _container = chain.FindVariable(typeof(Container));
        yield return _container;

        _cancellation = chain.FindVariable(typeof(CancellationToken));
        yield return _cancellation;
    }

    private string identityExpression(string usage)
    {
        var member = SagaChain.DetermineSagaIdMember(_actor.VariableType, _actor.VariableType);
        return member == null ? "\"(unknown)\"" : $"{usage}.{member.Name}?.ToString()";
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        var memory = typeof(CosmosDbActorMemory).FullNameInCode();
        var partition = _partitionById ? "true" : "false";

        writer.WriteComment(_isNew
            ? "Create the actor's document, and keep the ETag it was written at with the copy its slot holds in memory"
            : "Write the actor's document if no other writer changed it, and keep the new ETag with the copy its slot holds in memory");

        writer.Write(_isNew
            ? $"await {memory}.{nameof(CosmosDbActorMemory.CreateAsync)}({_container!.Usage}, {_actor.Usage}, {partition}, {identityExpression(_actor.Usage)}, {_cancellation!.Usage}).ConfigureAwait(false);"
            : $"await {memory}.{nameof(CosmosDbActorMemory.UpsertAsync)}({_container!.Usage}, {_actor.Usage}, {LoadDocumentFrame.EtagVariableName(_actor)}, {partition}, {identityExpression(_actor.Usage)}, {_cancellation!.Usage}).ConfigureAwait(false);");

        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        var memory = typeof(CosmosDbActorMemory).FSharpName();
        var partition = _partitionById ? "true" : "false";
        var identity = identityExpression(_actor.FSharpUsage).Replace("?.ToString()", ".ToString()");

        writer.Write(_isNew
            ? $"do! {memory}.{nameof(CosmosDbActorMemory.CreateAsync)}({_container!.FSharpUsage}, {_actor.FSharpUsage}, {partition}, {identity}, {_cancellation!.FSharpUsage})"
            : $"do! {memory}.{nameof(CosmosDbActorMemory.UpsertAsync)}({_container!.FSharpUsage}, {_actor.FSharpUsage}, {LoadDocumentFrame.EtagVariableName(_actor)}, {partition}, {identity}, {_cancellation!.FSharpUsage})");

        Next?.GenerateFSharpCode(method, writer);
    }
}
