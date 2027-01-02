using Wolverine.Persistence;
using Xunit;

namespace CoreTests.Persistence.ClaimCheck;

public class file_system_store_streams : StreamingClaimCheckStoreCompliance, IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "wolverine-claim-check-tests-" + Guid.NewGuid().ToString("N"));

    private readonly FileSystemClaimCheckStore _store;

    public file_system_store_streams()
    {
        _store = new FileSystemClaimCheckStore(_directory);
    }

    public void Dispose()
    {
        Directory.Delete(_directory, recursive: true);
    }

    protected override IStreamingClaimCheckStore theStore => _store;

    // Every file, so that a content type left behind without its payload is counted too
    protected override Task<int> countPayloadsAsync() => Task.FromResult(Directory.GetFiles(_directory).Length);

    [Fact]
    public async Task a_payload_can_be_deleted_while_somebody_reads_it()
    {
        var token = await _store.StoreAsync(new ForwardOnlyStream(new byte[50_000]), "application/pdf",
            TestContext.Current.CancellationToken);

        await using (var stream = await _store.OpenReadAsync(token, TestContext.Current.CancellationToken))
        {
            await _store.DeleteAsync(token, TestContext.Current.CancellationToken);

            await stream.ReadExactlyAsync(new byte[50_000], TestContext.Current.CancellationToken);
        }

        (await countPayloadsAsync()).ShouldBe(0);
    }
}
