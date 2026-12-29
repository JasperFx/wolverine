using System.Collections.Concurrent;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Persistence.Sagas;

namespace ActorTests.Specs;

// The actors of the long-running work specifications: an import that is stepped work, and a reindex that is one
// long-running step. Both keep what a specification asserts in their own state

/// <summary>
///     How a specification holds a piece of work open: an import in the middle of a chunk, a step just after a page.
///     Work nobody holds passes straight through
/// </summary>
public static class HeldWork
{
    private sealed record Hold(int At, TaskCompletionSource Reached, TaskCompletionSource Released);

    private static readonly ConcurrentDictionary<Guid, Hold> Holds = new();

    /// <summary>The work of this actor stops at this chunk or page until it is released</summary>
    public static void HoldAt(Guid id, int at) =>
        Holds[id] = new Hold(at, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

    public static bool IsReached(Guid id) => Holds.TryGetValue(id, out var hold) && hold.Reached.Task.IsCompleted;

    public static void Release(Guid id)
    {
        if (Holds.TryRemove(id, out var hold)) hold.Released.TrySetResult();
    }

    /// <summary>Let the work go on from where it is held, and hold it again at this later chunk or page</summary>
    public static void GoOnTo(Guid id, int at)
    {
        Holds.TryGetValue(id, out var held);
        HoldAt(id, at);
        held?.Released.TrySetResult();
    }

    /// <summary>Called by the actor: waits here while a specification holds this chunk or page</summary>
    public static async Task PassAsync(Guid id, int at, CancellationToken cancellation = default)
    {
        if (!Holds.TryGetValue(id, out var hold) || hold.At != at) return;

        hold.Reached.TrySetResult();
        await hold.Released.Task.WaitAsync(cancellation);
    }
}

public record StartFileImport([property: SagaIdentity] Guid ImportId, int Chunks);

public record ImportNextChunk([property: SagaIdentity] Guid ImportId);

public record PauseFileImport([property: SagaIdentity] Guid ImportId);

public record ResumeFileImport([property: SagaIdentity] Guid ImportId);

/// <summary>
///     Stepped work: one chunk of a file per message. The cursor is saved with the chunk, the next step is a message
///     the import sends itself, and its own pause and resume messages wait in the same mailbox between two steps
/// </summary>
[WolverineIgnore]
[Actor("file-import")]
public class FileImport : Actor
{
    public Guid Id { get; set; }
    public int Chunks { get; set; }
    public int Cursor { get; set; }
    public List<int> Imported { get; set; } = [];
    public bool Paused { get; set; }
    public bool HasParkedStep { get; set; }

    public static (FileImport, ImportNextChunk) Start(StartFileImport command) =>
        (new FileImport { Id = command.ImportId, Chunks = command.Chunks }, new ImportNextChunk(command.ImportId));

    public void Handle(PauseFileImport command) => Paused = true;

    public ImportNextChunk? Handle(ResumeFileImport command)
    {
        Paused = false;
        if (!HasParkedStep) return null;

        HasParkedStep = false;
        return new ImportNextChunk(Id);
    }

    public async Task<ImportNextChunk?> Handle(ImportNextChunk step)
    {
        if (Paused)
        {
            HasParkedStep = true;
            return null;
        }

        // Importing one chunk of the file
        await HeldWork.PassAsync(Id, Cursor + 1);
        Cursor++;
        Imported.Add(Cursor);

        if (Cursor < Chunks) return new ImportNextChunk(Id);

        MarkCompleted();
        return null;
    }
}

public record StartReindex([property: SagaIdentity] Guid ReindexId);

/// <summary>Index this many pages in one step. A page can be empty (skipped) or broken (failed without failing the step)</summary>
public record RunReindex([property: SagaIdentity] Guid ReindexId, int Pages, int EmptyPage = 0, int BrokenPage = 0);

/// <summary>The same step, with an explicit one second limit on its handler</summary>
public record RunReindexWithinOneSecond([property: SagaIdentity] Guid ReindexId, int Pages);

/// <summary>One run of a reindex's step: where it started from, and which attempt of its message it was</summary>
public record ReindexRun(Guid ReindexId, int FromPage, int Attempt);

/// <summary>
///     A long-running step: one handler call that indexes page after page, reports progress while it runs, and gives up
///     quietly when it is cancelled
/// </summary>
[WolverineIgnore]
[Actor("reindex")]
public class Reindex : Actor
{
    // The step's own checkpoints, kept outside the actor's state as a real step keeps them (a table, a cursor, a file
    // on shared storage), and every run of the step, saved or not
    public static readonly ConcurrentDictionary<Guid, int> Checkpoints = new();
    public static readonly ConcurrentQueue<ReindexRun> Runs = new();

    public Guid Id { get; set; }
    public int PagesIndexed { get; set; }
    public bool Finished { get; set; }

    // The runs of the step that were saved with the actor
    public int SavedRuns { get; set; }

    public static Reindex Start(StartReindex command) => new() { Id = command.ReindexId };

    public Task Handle(RunReindex command, ActorStep step, Envelope envelope) =>
        indexAsync(command.Pages, command.EmptyPage, command.BrokenPage, step, envelope);

    [MessageTimeout(1)]
    public Task Handle(RunReindexWithinOneSecond command, ActorStep step, Envelope envelope) =>
        indexAsync(command.Pages, 0, 0, step, envelope);

    private async Task indexAsync(int pages, int emptyPage, int brokenPage, ActorStep step, Envelope envelope)
    {
        var from = Checkpoints.GetValueOrDefault(Id);
        Runs.Enqueue(new ReindexRun(Id, from, envelope.Attempts));
        SavedRuns++;

        // A page should never take longer than this
        step.ExpectProgressWithin(TimeSpan.FromMinutes(2));

        for (var page = from + 1; page <= pages; page++)
        {
            if (step.IsCancellationRequested) return;

            if (page == emptyPage) step.Skip();
            else if (page == brokenPage) step.Fail();
            else step.Count("documents", 100);

            PagesIndexed = page;
            Checkpoints[Id] = page;
            step.Report(page, pages, $"page {page}");

            try
            {
                await HeldWork.PassAsync(Id, page, step.Cancellation);
            }
            catch (OperationCanceledException)
            {
                // Cancelled, interrupted or timed out: give up quietly
                return;
            }
        }

        Finished = true;
    }
}

/// <summary>What the application's <see cref="IActorProgressObserver" /> was told about every step</summary>
public class StepReports : IActorProgressObserver
{
    private static readonly ConcurrentQueue<ActorProgress> Told = new();

    public static ActorProgress[] For(Uri actor) => Told.Where(x => x.ActorUri == actor.ToString()).ToArray();

    public ValueTask OnProgressAsync(ActorProgress progress)
    {
        Told.Enqueue(progress);
        return ValueTask.CompletedTask;
    }
}

/// <summary>
///     The application's second <see cref="IActorProgressObserver" />, which a specification can hold up in the middle of a
///     report (GH-7094). What it keeps is what it finished with, as a client it forwards to would see it
/// </summary>
public class SlowStepReports : IActorProgressObserver
{
    private static readonly ConcurrentQueue<ActorProgress> FinishedWith = new();
    private static readonly ConcurrentDictionary<string, TaskCompletionSource> Holds = new();

    public static ActorProgress[] For(Uri actor) => FinishedWith.Where(x => x.ActorUri == actor.ToString()).ToArray();

    public static void HoldUp(Uri actor) =>
        Holds[actor.ToString()] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    public static void LetGo(Uri actor)
    {
        if (Holds.TryRemove(actor.ToString(), out var hold)) hold.TrySetResult();
    }

    public async ValueTask OnProgressAsync(ActorProgress progress)
    {
        if (Holds.TryGetValue(progress.ActorUri, out var hold)) await hold.Task;
        FinishedWith.Enqueue(progress);
    }
}
