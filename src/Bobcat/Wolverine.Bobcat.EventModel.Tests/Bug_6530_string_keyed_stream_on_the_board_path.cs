using Bobcat.EventModel;
using Bobcat.EventModel.Emlang;
using Shouldly;
#if NET10_0
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
#endif

namespace Wolverine.Bobcat.EventModel.Tests;

/// <summary>
/// GH-6530: <c>write-specs</c> from a board arranged a string-keyed stream with a <c>Guid</c> when no given event named its
/// identity, so the same stream was a string in one specification and a Guid in the next. The stream's key is now the
/// board's identity type for it, by the rule Bobcat types the aggregate stub's <c>Id</c> and, since Bobcat 1.4
/// (bobcat#957), the <c>Id</c> of a command against it.
/// </summary>
public class Bug_6530_string_keyed_stream_on_the_board_path
{
    // Customer is keyed by the email its first event marks. Rename Customer decides against that stream, and its example's
    // given event names only the name, never the identity
    private const string NaturalKey =
        """
        { "slices": [
          { "title": "Register", "aggregates": ["Customer"],
            "commands": [ { "title": "Register Customer", "aggregate": "Customer", "fields": [
              { "name": "name", "type": "String" } ] } ],
            "events": [ { "title": "Customer Registered", "aggregate": "Customer", "fields": [
              { "name": "email", "type": "String", "idAttribute": true },
              { "name": "name", "type": "String" } ] } ],
            "specifications": [ { "title": "Registers",
              "given": [],
              "when": [ { "title": "Register Customer", "type": "COMMAND", "fields": [ { "name": "name", "example": "Ann" } ] } ],
              "then": [ { "title": "Customer Registered", "type": "EVENT", "fields": [ { "name": "name", "example": "Ann" } ] } ] } ] },
          { "title": "Rename", "aggregates": ["Customer"],
            "commands": [ { "title": "Rename Customer", "aggregate": "Customer", "fields": [
              { "name": "name", "type": "String" } ] } ],
            "events": [ { "title": "Customer Renamed", "aggregate": "Customer", "fields": [
              { "name": "name", "type": "String" } ] } ],
            "specifications": [ { "title": "Renames",
              "given": [ { "title": "Customer Renamed", "type": "EVENT", "fields": [ { "name": "name", "example": "Ann" } ] } ],
              "when": [ { "title": "Rename Customer", "type": "COMMAND", "fields": [ { "name": "name", "example": "Bea" } ] } ],
              "then": [ { "title": "Customer Renamed", "type": "EVENT", "fields": [ { "name": "name", "example": "Bea" } ] } ] } ] } ] }
        """;

    private static (GeneratedSpecs Specs, CSharpModelWriter.Output Stubs) generate(string json)
    {
        var board = EventModelersJsonReader.Read(json);
        var model = EmlangImport.ToCurated(board, "Customers", "Customers").Model;
        var specs = EmlangSpecWriter.Write(board, model, "Customers");
        return (specs, CSharpModelWriter.Write(model, "Customers", specs.Additions));
    }

    private static string renameSpec(GeneratedSpecs specs)
        => specs.Files.Single(x => x.Content.Contains("Specify<RenameCustomer>()", StringComparison.Ordinal)).Content;

    [Fact]
    public void a_string_keyed_stream_whose_givens_name_no_identity_is_arranged_with_a_string()
    {
        var (specs, stubs) = generate(NaturalKey);
        var rename = renameSpec(specs);

        rename.ShouldContain("""var theCustomer = "customer-1";""");
        rename.ShouldNotContain("Guid.CreateVersion7()");
        rename.ShouldContain("await GivenEvents<Customer>(theCustomer,");
        rename.ShouldContain(".With(x => x.Id, theCustomer)");

        // Bobcat 1.4 (bobcat#957) types the command's Id from the same stream, so the local and the stub agree
        string.Join("\n", stubs.StubFiles.Select(x => x.Content))
            .ShouldContain("public record RenameCustomer(string Id, string Name);");
    }

    [Fact]
    public void a_guid_keyed_stream_whose_givens_name_no_identity_keeps_its_guid()
    {
        var guidKeyed = NaturalKey.Replace("""{ "name": "email", "type": "String", "idAttribute": true }""",
            """{ "name": "customerId", "type": "UUID", "idAttribute": true }""");
        var rename = renameSpec(generate(guidKeyed).Specs);

        rename.ShouldContain("var theCustomer = Guid.CreateVersion7();");
    }

#if NET10_0
    [Fact]
    public void the_specifications_compile_against_the_stubs_written_beside_them()
    {
        var (specs, stubs) = generate(NaturalKey);

        var sources = specs.Files.Select(x => (Path: x.Path, Content: x.Content))
            .Concat(stubs.StubFiles.Select(x => (Path: "App/" + x.Path, Content: x.Content)))
            .Append((Path: "App/Program.cs", Content: "public class Program;\n"))
            .ToList();

        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(PendingSpecCompilationTests).Assembly.Location)
            .Distinct(StringComparer.Ordinal)
            .Select(x => MetadataReference.CreateFromFile(x));

        var compilation = CSharpCompilation.Create("Customers.Specs",
            sources.Select(x => CSharpSyntaxTree.ParseText(x.Content, new CSharpParseOptions(LanguageVersion.Preview), x.Path)),
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        using var assembly = new MemoryStream();
        var errors = compilation.Emit(assembly).Diagnostics
            .Where(x => x.Severity == DiagnosticSeverity.Error).Select(x => x.ToString()).ToList();
        errors.ShouldBeEmpty(string.Join("\n", errors));
    }
#endif
}
