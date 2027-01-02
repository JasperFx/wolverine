using BenchmarkDotNet.Attributes;
using Wolverine;
using Wolverine.Persistence;
using Wolverine.Runtime.Serialization;

namespace Benchmarks;

/// <summary>
/// A file that goes with a message, each way there is to send one: as a <see cref="BlobAttribute"/> property, whose
/// value is in memory from end to end, and as an attachment. Measured from a file on disk, through serializing the
/// message and reading it back, to the content having been read by the handler. Nothing is sent, since the transport
/// would be given the same small message in every case.
///
/// <para>Run: <c>dotnet run -c Release -f net10.0 --project src/Testing/Benchmarks -- --filter '*MessageAttachment*'</c></para>
/// </summary>
[MemoryDiagnoser]
[SimpleJob(warmupCount: 3, iterationCount: 10)]
public class MessageAttachmentBenchmarks
{
    private const string Name = "report.pdf";

    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"wolverine-bench-{Guid.NewGuid():N}");

    private string _source = null!;
    private FileSystemClaimCheckStore _store = null!;
    private IAsyncMessageSerializer _serializer = null!;

    [Params(100 * 1024, 1024 * 1024, 10 * 1024 * 1024)]
    public int Size;

    [GlobalSetup]
    public async Task Setup()
    {
        var content = new byte[Size];
        new Random(Size).NextBytes(content);

        Directory.CreateDirectory(_directory);
        _source = Path.Combine(_directory, "source");
        await File.WriteAllBytesAsync(_source, content);

        _store = new FileSystemClaimCheckStore(Path.Combine(_directory, "store"));

        var options = new WolverineOptions();
        options.UseClaimCheck(x => x.Store = _store);
        _serializer = (IAsyncMessageSerializer)options.DefaultSerializer;
    }

    [GlobalCleanup]
    public void Cleanup() => Directory.Delete(_directory, recursive: true);

    [Benchmark(Baseline = true)]
    public async Task BlobBytes()
    {
        var (received, envelope) = await sendAsync(new BytesMessage(await File.ReadAllBytesAsync(_source)));
        await Stream.Null.WriteAsync(received.Content);
        await deleteAsync(envelope);
    }

    [Benchmark]
    public async Task BlobStream()
    {
        await using var source = open();
        var (received, envelope) = await sendAsync(new StreamMessage(source));
        await received.Content.CopyToAsync(Stream.Null);
        await deleteAsync(envelope);
    }

    [Benchmark]
    public async Task Attachment()
    {
        var options = new DeliveryOptions();
        await using (var source = open())
        {
            await _store.AttachAsync(options, Name, source);
        }

        var (_, envelope) = await sendAsync(new PlainMessage(Guid.Empty), options);

        var attachments = MessageAttachments.For(envelope.Headers, _store);
        await using (var content = await attachments.OpenAsync(Name))
        {
            await content.CopyToAsync(Stream.Null);
        }

        await _store.DeleteAsync(attachments.Files[0].Token);
    }

    private FileStream open() => new(_source, FileMode.Open, FileAccess.Read, FileShare.Read, 4096,
        FileOptions.Asynchronous | FileOptions.SequentialScan);

    /// <summary>
    /// What a transport does at its two ends: the message and headers of one envelope become those of another.
    /// </summary>
    private async Task<(T Message, Envelope Envelope)> sendAsync<T>(T message, DeliveryOptions? options = null)
        where T : notnull
    {
        var outgoing = new Envelope(message);
        options?.Override(outgoing);

        var incoming = new Envelope { Data = await _serializer.WriteAsync(outgoing) };
        foreach (var header in outgoing.Headers)
        {
            incoming.Headers[header.Key] = header.Value;
        }

        return ((T)(await _serializer.ReadFromDataAsync(typeof(T), incoming))!, incoming);
    }

    private Task deleteAsync(Envelope envelope)
        => _store.DeleteAsync(ClaimCheckToken.Parse(envelope.Headers["claim-check.Content"]!));

    public record BytesMessage([property: Blob] byte[] Content);

    public record StreamMessage([property: Blob] Stream Content);

    public record PlainMessage(Guid Id);
}

/// <summary>
/// What attachments cost a message beyond the files themselves: writing the header that lists them, and reading it in
/// the handler. <see cref="ReadNone"/> is the one that matters to an application that has never heard of them, and is
/// only paid by a handler that asks for its message's files.
///
/// <para>Run: <c>dotnet run -c Release -f net10.0 --project src/Testing/Benchmarks -- --filter '*AttachmentsHeader*'</c></para>
/// </summary>
[MemoryDiagnoser]
[SimpleJob(warmupCount: 3, iterationCount: 10)]
public class AttachmentsHeaderBenchmarks
{
    private readonly FileSystemClaimCheckStore _store = new(Path.GetTempPath());
    private readonly Dictionary<string, string?> _none = new();
    private MessageAttachment[] _files = null!;
    private DeliveryOptions _options = null!;

    [Params(1, 10)] public int Files;

    [GlobalSetup]
    public void Setup()
    {
        _files = Enumerable.Range(0, Files)
            .Select(i => new MessageAttachment($"Quarterly report {i}.pdf",
                new ClaimCheckToken(Guid.NewGuid().ToString("N"), "application/pdf", 1_234_567)))
            .ToArray();
        _options = Write();
    }

    [Benchmark]
    public DeliveryOptions Write()
    {
        var options = new DeliveryOptions();
        foreach (var file in _files)
        {
            options.Attach(file);
        }

        return options;
    }

    [Benchmark]
    public IReadOnlyList<MessageAttachment> Read() => MessageAttachments.For(_options.Headers, _store).Files;

    [Benchmark]
    public IReadOnlyList<MessageAttachment> ReadNone() => MessageAttachments.For(_none, _store).Files;
}
