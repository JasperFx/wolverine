using Shouldly;

namespace Wolverine.Bobcat.EventModel.Tests;

/// <summary>
/// GH-6086: a <c>write-specs</c> re-run merges into the stubs only the members a specification names. The board's
/// <c>xRequestId</c> duplicates the aggregate's identity, so the review deletes it from the stub and from the
/// definition's <c>Shape</c>; the re-run with the same flags leaves it out, says why, and changes nothing else.
/// </summary>
[Collection(ConsoleOutputCollection.Name)]
public sealed class Bug_6086_rerun_restores_removed_member : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("wolverine-6086-").FullName;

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

    private const string Board =
        """
        {
          "slices": [
            {
              "title": "Do X",
              "commands": [ { "title": "Do X", "fields": [
                { "name": "xRequestId", "type": "UUID" },
                { "name": "note", "type": "String" } ] } ],
              "events": [ { "title": "X Done", "fields": [
                { "name": "note", "type": "String" } ] } ],
              "specifications": [
                { "title": "Does x",
                  "given": [],
                  "when": [ { "title": "Do X", "type": "SPEC_COMMAND", "fields": [ { "name": "note", "example": "hello" } ] } ],
                  "then": [ { "title": "X Done", "type": "SPEC_EVENT", "fields": [ { "name": "note", "example": "hello" } ] } ] }
              ]
            }
          ]
        }
        """;

    private string app => Path.Combine(_root, "Xs");
    private string specs => Path.Combine(_root, "Xs.Specs");

    private async Task<StringWriter> run()
    {
        var board = Path.Combine(_root, "xs.json");
        if (!File.Exists(board)) await File.WriteAllTextAsync(board, Board);

        Directory.CreateDirectory(app);
        var project = Path.Combine(app, "Xs.csproj");
        if (!File.Exists(project)) await File.WriteAllTextAsync(project, "<Project Sdk=\"Microsoft.NET.Sdk.Web\" />\n");

        var output = new StringWriter();
        var input = new WriteSpecsInput
        {
            FilePath = board,
            ModelFlag = "Xs",
            OutFlag = app,
            StoreFlag = "marten",
            StrongTypedIdsFlag = true,
            AggregateFlag = ["DoX=X"]
        };

        var original = Console.Out;
        Console.SetOut(output);
        try
        {
            (await new WriteSpecsCommand().Execute(input)).ShouldBeTrue();
        }
        finally
        {
            Console.SetOut(original);
        }

        return output;
    }

    private string stubPath => Directory.EnumerateFiles(Path.Combine(app, "Features"), "DoX.cs", SearchOption.AllDirectories).Single();

    private string definitionPath => Directory.EnumerateFiles(Path.Combine(app, "Features"), "*.cs", SearchOption.AllDirectories)
        .Single(x => File.ReadAllText(x).Contains("EventModelDefinition"));

    [Fact]
    public async Task a_member_removed_by_hand_that_no_specification_names_stays_removed()
    {
        await run();

        var stub = await File.ReadAllTextAsync(stubPath);
        stub.ShouldContain("XRequestId");

        // The review: the board's prop duplicates the identity, so it goes from the record and from the Shape
        var reviewed = stub.Replace(", Guid XRequestId", "").Replace("Guid XRequestId, ", "");
        reviewed.ShouldNotContain("XRequestId");
        await File.WriteAllTextAsync(stubPath, reviewed);

        var definition = await File.ReadAllTextAsync(definitionPath);
        var withoutField = string.Join('\n', definition.Split('\n').Where(x => !x.Contains("\"XRequestId\"")));
        await File.WriteAllTextAsync(definitionPath, withoutField);

        var before = Directory.EnumerateFiles(_root, "*.*", SearchOption.AllDirectories).ToDictionary(x => x, File.ReadAllText);

        var output = (await run()).ToString();

        (await File.ReadAllTextAsync(stubPath)).ShouldBe(reviewed);
        Directory.EnumerateFiles(_root, "*.*", SearchOption.AllDirectories).ToDictionary(x => x, File.ReadAllText).ShouldBe(before);

        output.ShouldNotContain("merged the members the specifications need");
        output.ShouldContain("field-removed-in-code");
        output.ShouldContain("XRequestId");
    }

    [Fact]
    public async Task a_member_a_specification_names_is_still_merged()
    {
        await run();

        // The review removes Note, which the board's example names, so the specification needs it back
        var stub = await File.ReadAllTextAsync(stubPath);
        var reviewed = stub.Replace("public record DoX(XId Id, Guid XRequestId, string Note);", "public record DoX(XId Id, Guid XRequestId);");
        reviewed.ShouldNotBe(stub);
        await File.WriteAllTextAsync(stubPath, reviewed);

        await run();

        (await File.ReadAllTextAsync(stubPath)).ShouldContain("public record DoX(XId Id, Guid XRequestId, string Note);");
    }
}
