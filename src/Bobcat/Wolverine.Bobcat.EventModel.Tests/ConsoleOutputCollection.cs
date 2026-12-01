namespace Wolverine.Bobcat.EventModel.Tests;

/// <summary>
/// The tests that read what <c>write-specs</c> writes to <see cref="Console.Out" /> by swapping it for a buffer. The
/// console is process-wide, so they run one at a time, apart from every other test (GH-6086).
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public class ConsoleOutputCollection
{
    public const string Name = "Console output";
}
