using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using Bobcat;
using Bobcat.Engine;

namespace Wolverine.Bobcat.Tests;

// JasperFx/wolverine#6026: a read model keyed by a strong-typed identity, of exactly the shape `--strong-typed-ids`
// writes, is loaded by that identity. Marten, Polecat and Fisher load one through LoadAsync<T>(object id, ct), and the
// document load path stopped at the overload taking the id's own type, which no session has.
[JsonConverter(typeof(VisitId.VisitIdJsonConverter))]
public readonly record struct VisitId(Guid Value) : IParsable<VisitId>
{
    public static VisitId Parse(string s, IFormatProvider? provider) => new(Guid.Parse(s, provider));

    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out VisitId result)
    {
        var parsed = Guid.TryParse(s, provider, out var value);
        result = new VisitId(value);
        return parsed;
    }

    public override string ToString() => Value.ToString();

    public sealed class VisitIdJsonConverter : JsonConverter<VisitId>
    {
        public override VisitId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => new(reader.GetGuid());

        public override void Write(Utf8JsonWriter writer, VisitId value, JsonSerializerOptions options)
            => writer.WriteStringValue(value.Value);

        public override VisitId ReadAsPropertyName(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => new(Guid.Parse(reader.GetString()!));

        public override void WriteAsPropertyName(Utf8JsonWriter writer, VisitId value, JsonSerializerOptions options)
            => writer.WritePropertyName(value.Value.ToString());
    }
}

public record VisitStarted(VisitId VisitId, string Patient);

public record VisitEnded(VisitId VisitId);

// A single-stream snapshot keyed by the stream's strong-typed identity (Snapshot<T> in the host)
public class Visit
{
    public VisitId Id { get; set; }
    public string Patient { get; set; } = "";
    public bool Ended { get; set; }

    public void Apply(VisitStarted e) => Patient = e.Patient;

    public void Apply(VisitEnded e) => Ended = true;
}

[Collection(nameof(AppointmentsCollection))]
public class strong_typed_read_models(AppointmentsHost app) : WolverineSpec(app.Host)
{
    [Fact]
    public async Task a_read_model_keyed_by_a_strong_typed_id_is_loaded_by_that_id()
    {
        var theVisit = new VisitId(Guid.NewGuid());
        await GivenEvents<Visit>(theVisit, new VisitStarted(theVisit, "Ann"), new VisitEnded(theVisit));

        var visit = await ThenReadModel<Visit>(theVisit,
            Specify<Visit>().With(x => x.Id, theVisit).With(x => x.Patient, "Ann").With(x => x.Ended, true));

        visit.Id.ShouldBe(theVisit);
    }

    [Fact]
    public async Task then_document_takes_a_strong_typed_id_too()
    {
        var theVisit = new VisitId(Guid.NewGuid());
        await GivenEvents<Visit>(theVisit, new VisitStarted(theVisit, "Bob"));

        (await ThenDocument<Visit>(theVisit)).Patient.ShouldBe("Bob");
    }

    [Fact]
    public async Task no_read_model_for_a_strong_typed_id_nothing_created()
    {
        var theVisit = new VisitId(Guid.NewGuid());
        await GivenEvents<Visit>(theVisit, new VisitStarted(theVisit, "Cat"));

        await ThenNoReadModel<Visit>(new VisitId(Guid.NewGuid()));
    }

    [Fact]
    public async Task a_strong_typed_read_model_that_disagrees_names_the_member()
    {
        var theVisit = new VisitId(Guid.NewGuid());
        await GivenEvents<Visit>(theVisit, new VisitStarted(theVisit, "Dee"));

        var recording = await Recordings.RecordAsync(async () =>
        {
            await ThenReadModel<Visit>(theVisit, Specify<Visit>().With(x => x.Ended, true));
        });

        var then = recording.Steps.Last();
        then.Status.ShouldBe(ResultStatus.failed);
        then.Cells.Single(x => x.Name == nameof(Visit.Ended)).Status.ShouldBe(ResultStatus.failed);
    }
}
