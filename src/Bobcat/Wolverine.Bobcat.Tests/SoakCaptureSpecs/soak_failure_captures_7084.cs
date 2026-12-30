using System.Text;
using Bobcat;
using Bobcat.CritterStack;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine.Runtime;

namespace Wolverine.Bobcat.Tests.SoakCaptureSpecs;

// GH-7084: a soak says that a specification fails 3 times in 100; a capture says what its stores held when it did. Each
// test runs a specification that really fails, inside a soak, and reads the files the failure left behind

[Collection(nameof(SoakCaptureCollection))]
public abstract class soak_failure_captures<THost>(THost app, SoakDirectory soak) : WolverineSpec(app.Host) where THost : ParcelsHost
{
    protected Task<CapturedAttempt> aFailedScan(Guid theParcel) => soak.FailAsync(async () =>
    {
        await GivenEvents<Parcel>(theParcel, new ParcelBooked(theParcel, ParcelHandlers.Recipient, "Leeds"));
        await WhenReceived(new ScanParcel(theParcel, "York"));

        // Wrong, and gathered on the step, as in any failing specification
        await ThenReadModel<Parcel>(theParcel, Specify<Parcel>().With(x => x.Depot, "Hull"));
        await ThenNoReadModel<Parcel>(Guid.Empty);
    });

    private async Task anEnvelopeWaitsInTheOutboxAsync(Guid id)
    {
        var runtime = Host.Services.GetRequiredService<IWolverineRuntime>();
        await runtime.Storage.Outbox.StoreOutgoingAsync(new Envelope
        {
            Id = id,
            MessageType = "parcel-manifest",
            Destination = new Uri("tcp://localhost:7084"),
            ContentType = "application/json",
            Data = Encoding.UTF8.GetBytes("""{"manifest":"a body nobody may read"}"""),
            Headers = { ["authorization"] = "Bearer a-token-nobody-may-read" }
        }, runtime.DurabilitySettings.AssignedNodeNumber);
    }

    [Fact]
    public async Task writes_the_streams_and_documents_the_attempt_touched()
    {
        var theParcel = Guid.NewGuid();

        var capture = await aFailedScan(theParcel);

        capture.Record.Error.ShouldBeNull();
        capture.Files.ShouldBe(["parcels.event-stores.json", "parcels.messages.json", "parcels.nodes.json"]);

        var file = capture.Read("event-stores.json");
        var store = file.Rows("stores").ShouldHaveSingleItem();
        store.Text("problems").ShouldBeNull();

        var stream = store.Rows("streams").Single(x => x.Text("id") == theParcel.ToString());
        stream.Text("found").ShouldBe("true");
        stream.Text("version").ShouldBe("2");
        // The newest first
        stream.Rows("events").Select(x => x.Text("version")).ShouldBe(["2", "1"]);
        stream.Rows("events")[0].Text("type").ShouldNotBeNull().ShouldContain("scanned");

        store.Rows("newestEvents")[0].Text("stream").ShouldBe(theParcel.ToString());

        file.Rows("documents").Select(x => (x.Text("type"), x.Text("id"), x.Text("found"))).ShouldBe(
        [
            ("Parcel", theParcel.ToString(), "true"),
            ("Parcel", Guid.Empty.ToString(), "false")
        ]);
    }

    [Fact]
    public async Task writes_how_far_behind_each_projection_is()
    {
        var capture = await aFailedScan(Guid.NewGuid());

        var database = capture.Read("event-stores.json").Rows("stores")[0].Rows("databases").ShouldHaveSingleItem();
        var highest = long.Parse(database.Text("highestEventSequence")!);
        highest.ShouldBeGreaterThanOrEqualTo(2);

        // The host runs no daemon, so the async view has never run
        var projection = database.Rows("projections").Single(x => x.Text("shard")!.StartsWith("ParcelScans:"));
        projection.Text("sequence").ShouldBe("0");
        projection.Text("behind").ShouldBe(highest.ToString());
    }

    [Fact]
    public async Task writes_the_envelopes_in_wolverines_message_storage()
    {
        var waiting = Guid.NewGuid();
        await anEnvelopeWaitsInTheOutboxAsync(waiting);

        var capture = await aFailedScan(Guid.NewGuid());

        var store = capture.Read("messages.json").Rows("stores").ShouldHaveSingleItem();
        store.Text("role").ShouldBe("Main");
        store.Text("problems").ShouldBeNull();
        int.Parse(store["counts"].Text("deadLetters")!).ShouldBeGreaterThan(0);

        var outgoing = store.Rows("outgoing").Single(x => x.Text("id") == waiting.ToString());
        outgoing.Text("type").ShouldBe("parcel-manifest");
        outgoing.Text("destination").ShouldBe("tcp://localhost:7084/");

        // What the act itself sent comes before what earlier attempts left
        var letter = store.Rows("deadLetters")[0];
        letter.Text("fromTheAct").ShouldBe("true");
        letter.Text("type")!.ShouldContain(nameof(TextRecipient));
        letter.Text("exception")!.ShouldContain(nameof(InvalidOperationException));
    }

    [Fact]
    public async Task writes_the_nodes()
    {
        var capture = await aFailedScan(Guid.NewGuid());

        var file = capture.Read("nodes.json");
        file.Text("problems").ShouldBeNull();
        file["thisNode"].Text("mode").ShouldBe("Solo");
        file["nodes"].ShouldNotBeNull();
        capture.AllText().ShouldNotContain($"\"{Environment.MachineName}\"");
    }

    [Fact]
    public async Task writes_no_data_no_body_and_no_header_value()
    {
        await anEnvelopeWaitsInTheOutboxAsync(Guid.NewGuid());

        var text = (await aFailedScan(Guid.NewGuid())).AllText();

        text.ShouldNotContain(ParcelHandlers.Recipient);
        text.ShouldNotContain(ParcelHandlers.PhoneNumber);
        text.ShouldNotContain("York");
        text.ShouldNotContain("nobody-may-read");
        text.ShouldNotContain("a body nobody may read");
        text.ShouldNotContain("password", Case.Insensitive);
    }

    [Fact]
    public async Task writes_data_with_pii_masked_when_asked_to()
    {
        Host.CaptureSoakFailures(includeData: true);
        try
        {
            var theParcel = Guid.NewGuid();
            var capture = await aFailedScan(theParcel);

            var file = capture.Read("event-stores.json");
            var events = file.Rows("stores")[0].Rows("streams").Single(x => x.Text("id") == theParcel.ToString()).Rows("events");
            events[0]["data"].Text("Depot").ShouldBe("York");
            events[1]["data"].Text("Depot").ShouldBe("Leeds");
            events[1]["data"].Text("Recipient").ShouldBe("***");

            var document = file.Rows("documents")[0]["data"];
            document.Text("Depot").ShouldBe("York");
            document.Text("Recipient").ShouldBe("***");

            capture.Read("messages.json").Rows("stores")[0].Rows("deadLetters")[0].Text("message")!.ShouldContain("does not take texts");
            capture.AllText().ShouldNotContain(ParcelHandlers.Recipient);
        }
        finally
        {
            Host.CaptureSoakFailures();
        }
    }
}

public sealed class soak_failure_captures_on_marten(MartenParcels app, SoakDirectory soak)
    : soak_failure_captures<MartenParcels>(app, soak), IClassFixture<MartenParcels>
{
    private readonly SoakDirectory _soak = soak;

    [Fact]
    public async Task stays_under_the_caps_and_says_what_it_left_out()
    {
        var theParcel = Guid.NewGuid();

        await SoakDirectory.WithAsync(new SoakCaptureLimits { MaxBytesPerFile = 6_000, MaxBytes = 15_000 }, null, async () =>
        {
            var capture = await _soak.FailAsync(async () =>
            {
                await GivenEvents<Parcel>(theParcel, Enumerable.Range(1, 150).Select(object (i) => new ParcelScanned(theParcel, $"Depot {i}")).ToArray());
                await ThenReadModel<Parcel>(theParcel, Specify<Parcel>().With(x => x.Depot, "Hull"));
            });

            // Every file written, whole and under the caps: Bobcat would have left out one that was over
            capture.Record.Files.ShouldAllBe(x => x.Omitted == null);
            capture.Files.Count.ShouldBe(3);
            foreach (var file in capture.Files) capture.Size(file).ShouldBeLessThanOrEqualTo(6_000);
            capture.Files.Sum(capture.Size).ShouldBeLessThanOrEqualTo(15_000);

            var written = capture.Read("event-stores.json");
            written.Lines("leftOut").ShouldContain(x => x.Contains(theParcel.ToString()) && x.Contains("of 150"));

            // The newest survive
            written.Rows("stores")[0].Rows("streams")[0].Rows("events")[0].Text("version").ShouldBe("150");
        });
    }

    [Fact]
    public async Task says_which_files_the_file_cap_left_out()
    {
        await SoakDirectory.WithAsync(new SoakCaptureLimits { MaxFiles = 2 }, null, async () =>
        {
            var capture = await aFailedScan(Guid.NewGuid());

            capture.Record.Files.ShouldAllBe(x => x.Omitted == null);
            capture.Files.ShouldBe(["left-out.json", "parcels.event-stores.json"]);
            capture.Read("left-out.json").Lines("leftOut").ShouldBe(
                ["parcels.messages.json: over the 2-file cap", "parcels.nodes.json: over the 2-file cap"]);
        });
    }

    [Fact]
    public async Task two_nodes_of_one_service_keep_their_own_files()
    {
        await using var second = new MartenParcels();
        await second.InitializeAsync();

        var theParcel = Guid.NewGuid();
        var capture = await aFailedScan(theParcel);

        // The host the specification used comes first
        capture.Files.Where(x => x.EndsWith("event-stores.json")).ShouldBe(["parcels-2.event-stores.json", "parcels.event-stores.json"]);
        capture.Read("parcels.event-stores.json").Rows("documents")[0].Text("id").ShouldBe(theParcel.ToString());
        capture.Read("parcels-2.event-stores.json")["documents"].ShouldBeNull();
    }

    [Fact]
    public async Task an_attempt_that_ran_no_step_gets_the_newest_events()
    {
        await aFailedScan(Guid.NewGuid());

        var capture = await _soak.FailAsync(() =>
        {
            ScenarioRecorder.Current!.FailureDescription = "a plain assertion failed";
            return Task.CompletedTask;
        });

        var file = capture.Read("event-stores.json");
        file.Rows("stores")[0].Rows("newestEvents").ShouldNotBeEmpty();
        file.Lines("leftOut").ShouldContain(x => x.StartsWith("what the attempt touched"));
    }

    [Fact]
    public async Task a_passing_attempt_writes_nothing_and_is_forgotten()
    {
        var before = directories();

        var recording = await Recordings.RecordAsync(() => GivenEvents<Parcel>(Guid.NewGuid(), new ParcelScanned(Guid.NewGuid(), "Leeds")));

        directories().ShouldBe(before);
        SoakAttempt.For(recording.Uid).ShouldBeNull();

        int directories() => Directory.Exists(_soak.Path) ? Directory.GetDirectories(_soak.Path).Length : 0;
    }
}

public sealed class soak_failure_captures_on_polecat(PolecatParcels app, SoakDirectory soak)
    : soak_failure_captures<PolecatParcels>(app, soak), IClassFixture<PolecatParcels>;

public sealed class soak_failure_captures_on_fisher(FisherParcels app, SoakDirectory soak)
    : soak_failure_captures<FisherParcels>(app, soak), IClassFixture<FisherParcels>;
