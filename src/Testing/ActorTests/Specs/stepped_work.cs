using Bobcat;
using Bobcat.Xunit;
using Wolverine.Bobcat;

namespace ActorTests.Specs;

[BobcatFeature("Long-running work: stepped work")]
public class stepped_work(ActorSpecHost app) : ActorSpec(app), IClassFixture<ActorSpecHost>, IAsyncDisposable
{
    private readonly Guid theImport = Guid.NewGuid();

    public ValueTask DisposeAsync() => CleanUpLongRunningWorkAsync();

    [BobcatSpec(Rule = "The actor handles one chunk per message, and the cursor is saved with that chunk's work")]
    public async Task the_cursor_is_saved_with_each_chunk()
    {
        await WhenImportGetsToTheMiddleOfAChunk(theImport, chunks: 3, chunk: 3);

        await ThenImportCursor(theImport, cursor: 2, chunks: "1, 2");
    }

    [BobcatSpec(Rule = "The actor sends itself the next step until the last chunk, and then it completes")]
    public async Task the_import_sends_itself_the_next_step_until_the_last_chunk()
    {
        await WhenReceived(new StartFileImport(theImport, Chunks: 3));

        ThenHandled<ImportNextChunk>();
        await ThenCompletedAndGone(typeof(FileImport), theImport);
    }

    [BobcatSpec(Rule = "Pause and resume messages wait in the same mailbox, so the actor answers them between two steps")]
    public async Task a_pause_sent_in_the_middle_of_a_chunk_takes_effect_before_the_next_step()
    {
        await GivenImportInTheMiddleOfAChunk(theImport, chunks: 3, chunk: 1);

        await WhenSentInTheMiddleOfTheChunk(new PauseFileImport(theImport), theImport);

        await ThenImportCursor(theImport, cursor: 1, chunks: "1");
        await ThenImportPausedWithAParkedStep(theImport);
    }

    [BobcatSpec(Rule = "A paused import carries on from its saved cursor when it is resumed")]
    public async Task a_resumed_import_carries_on_from_its_cursor_to_the_last_chunk()
    {
        await GivenImportInTheMiddleOfAChunk(theImport, chunks: 3, chunk: 1);
        await GivenSentInTheMiddleOfTheChunk(new PauseFileImport(theImport), theImport);

        await WhenReceived(new ResumeFileImport(theImport));

        ThenHandled<ImportNextChunk>();
        await ThenCompletedAndGone(typeof(FileImport), theImport);
    }
}
