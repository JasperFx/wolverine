using Bobcat.EventModel.Emlang;
using JasperFx.Events.EventModeling;
using Shouldly;
using Wolverine.Bobcat.EventModel.Tests.Clinic;
using Wolverine.Configuration.EventModeling;

namespace Wolverine.Bobcat.EventModel.Tests;

/// <summary>
/// GH-6047 (jasperfx#1308): a hint the application's compiled definitions mark <c>.Inferred()</c> is reported by
/// <c>write-specs</c> under the import's code, once, and named in a pending specification <c>scaffold --pending-specs</c>
/// writes from it. Neither stops anything being written.
/// </summary>
[Collection(ConsoleOutputCollection.Name)]
public sealed class InferredHintTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("wolverine-inferred-hints-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // the temp folder is the OS's to clear
        }
    }

    private static EventModelDescriptor guessed() => PendingSpecScaffolderTests.declared(m =>
    {
        m.Slice("BookAppointment").InChapter("Scheduling").TriggeredBy(TriggerKind.MessageHandler)
            .Command<BookAppointment>().StartsStream<Appointment>().Inferred().Emits<AppointmentBooked>();

        m.Slice("ConfirmAppointment").InChapter("Scheduling").TriggeredBy(TriggerKind.MessageHandler).Inferred()
            .Command<ConfirmAppointment>().Against<Appointment>().Inferred().Emits<AppointmentConfirmed>();
    });

    [Fact]
    public void each_guess_on_a_written_slice_is_a_callout_under_the_import_code()
    {
        var callouts = WriteSpecsCommand.InferredHintCallouts([guessed()], ["BookAppointment", "ConfirmAppointment"], []);

        callouts.Select(x => (x.Slice, x.Code)).ShouldBe([
            ("BookAppointment", EventModelInferredHints.InferredStreamStart),
            ("ConfirmAppointment", EventModelInferredHints.InferredTrigger),
            ("ConfirmAppointment", EventModelInferredHints.InferredAgainst),
        ]);

        var against = callouts.Single(x => x.Code == EventModelInferredHints.InferredAgainst);
        against.Aggregates.ShouldBe(["Appointment"]);
        against.Message.ShouldContain("slice 'ConfirmAppointment': 'decides against Appointment' is marked .Inferred() on the model");
        against.Message.ShouldContain("Its specifications were written as the definition declares it.");
    }

    [Fact]
    public void a_slice_this_run_did_not_write_is_not_reported()
    {
        WriteSpecsCommand.InferredHintCallouts([guessed()], ["ConfirmAppointment"], [])
            .ShouldNotContain(x => x.Slice == "BookAppointment");
    }

    [Fact]
    public void a_guess_the_board_already_called_out_is_not_said_twice()
    {
        var board = new ImportCallout("ConfirmAppointment", ImportCalloutCodes.InferredAgainst, ["Appointment"], "from the board", null);

        WriteSpecsCommand.InferredHintCallouts([guessed()], ["ConfirmAppointment"], [board])
            .Select(x => x.Code).ShouldBe([EventModelInferredHints.InferredTrigger]);
    }

    [Fact]
    public async Task write_specs_reports_the_compiled_guesses_and_writes_the_specifications_anyway()
    {
        var board = Path.Combine(_root, "shelter.yaml");
        await File.WriteAllTextAsync(board, Boards.Shelter);
        var app = Path.Combine(_root, "Shelter");
        Directory.CreateDirectory(app);
        await File.WriteAllTextAsync(Path.Combine(app, "Shelter.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk.Web\" />\n");

        // As the application's compiled definition would say it: the board's ConfirmAppointment, its trigger a guess
        var compiled = PendingSpecScaffolderTests.declared(m => m.Slice("ConfirmAppointment").TriggeredBy(TriggerKind.Http).Inferred()
            .Command<ConfirmAppointment>().Emits<AppointmentConfirmed>());
        WriteSpecsCommand.CompiledModelsForTesting.Value = () => [compiled];

        var output = new StringWriter();
        var original = Console.Out;
        Console.SetOut(output);
        try
        {
            (await new WriteSpecsCommand().Execute(new WriteSpecsInput
            {
                FilePath = board, ModelFlag = "Shelter", OutFlag = app, StoreFlag = "marten", JsonFlag = true
            })).ShouldBeTrue();
        }
        finally
        {
            Console.SetOut(original);
            WriteSpecsCommand.CompiledModelsForTesting.Value = null;
        }

        output.ToString().ShouldContain("\"code\": \"inferred-trigger\"");
        File.Exists(Path.Combine(_root, "Shelter.Specs", "Booking", "ConfirmAppointment.cs")).ShouldBeTrue();
    }

    [Fact]
    public void a_pending_specification_written_from_a_guess_names_it()
    {
        var output = Path.Combine(_root, "Clinic");
        var plan = PendingSpecScaffolder.Plan(PendingSpecScaffolderTests.request(guessed(), output));

        var file = plan.Files.Single(x => x.Path.EndsWith("ConfirmAppointment.cs", StringComparison.Ordinal)).Content;
        file.ShouldContain("// TODO: inferred: is triggered by MessageHandler -- a guess on the model. Decide it, then delete .Inferred()");
        file.ShouldContain("// TODO: inferred: decides against Appointment -- a guess on the model. Decide it, then delete .Inferred()");
        file.ShouldContain("[BobcatSpec(Pending = true)]");
    }
}
