#if NET10_0
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Shouldly;

namespace Wolverine.Bobcat.EventModel.Tests;

/// <summary>
/// GH-6669, the board half of GH-6666: <c>write-specs</c> puts a board chapter's specifications in
/// <c>{SpecsRoot}.{Chapter}</c> and its stubs and definition in <c>{Root}.{Chapter}</c>, so the chapter <c>Cart</c>
/// beside the aggregate <c>Cart</c> made a bare <c>Cart</c> the namespace, not the type (CS0118), in every specification
/// that arranges or starts the stream and in another chapter's definition. Such a reference is written
/// <c>global::</c>-qualified, and only such a one.
/// </summary>
public sealed class Bug_6669_board_chapter_named_after_its_aggregate : IDisposable
{
    /// <summary>The chapter <c>Cart</c>, whose aggregate is <c>Cart</c>, and the chapter <c>Checkout</c>, against the same stream.</summary>
    internal const string CartBoard =
        """
        slices:
          Cart:
            steps:
              - c: Shopper / Open cart
              - e: Shopper / Cart opened
              - c: Shopper / Add item
              - e: Shopper / Item added
            tests:
              Opened:
                when:
                  - c: Open cart
                then:
                  - e: Cart opened
              Added:
                given:
                  - e: Cart opened
                when:
                  - c: Add item
                then:
                  - e: Item added
          Checkout:
            steps:
              - c: Shopper / Check out
              - e: Shopper / Checked out
            tests:
              CheckedOut:
                given:
                  - e: Cart opened
                when:
                  - c: Check out
                then:
                  - e: Checked out
        """;

    private static readonly string[] CartOverrides = ["--starts-stream", "OpenCart=Cart", "--aggregate", "AddItem=Cart", "--aggregate", "CheckOut=Cart"];

    private readonly string _root = Directory.CreateTempSubdirectory("wolverine-6669-").FullName;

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

    private string app => Path.Combine(_root, "Shop");
    private string specs => Path.Combine(_root, "Shop.Specs");

    private async Task<bool> writeSpecs(string board, bool strongTypedIds = false, bool singleDefinition = false)
    {
        var path = Path.Combine(_root, "shop.yaml");
        await File.WriteAllTextAsync(path, board);

        Directory.CreateDirectory(app);
        var project = Path.Combine(app, "Shop.csproj");
        if (!File.Exists(project)) await File.WriteAllTextAsync(project, "<Project Sdk=\"Microsoft.NET.Sdk.Web\" />\n");

        var input = new WriteSpecsInput
        {
            FilePath = path,
            ModelFlag = "Shop",
            OutFlag = app,
            StoreFlag = "marten",
            StrongTypedIdsFlag = strongTypedIds,
            SingleDefinitionFlag = singleDefinition
        };

        if (board == CartBoard)
        {
            input.StartsStreamFlag.Add("OpenCart=Cart");
            input.AggregateFlag.AddRange(["AddItem=Cart", "CheckOut=Cart"]);
        }

        return await new WriteSpecsCommand().Execute(input);
    }

    private string read(params string[] path) => File.ReadAllText(Path.Combine(path));

    [Fact]
    public void the_specifications_name_the_aggregate_through_global_when_the_chapter_has_its_name()
    {
        var (written, _) = K9CrushBoards.Write(CartBoard, CartOverrides, strongTypedIds: false);
        string file(string path) => written.Files.Single(x => x.Path == path).Content;

        var open = file("Cart/OpenCart.cs");
        open.ShouldContain("namespace CritterCrush.Specs.Cart;");
        open.ShouldContain("await ThenStreamIsStartedWithEvents<global::CritterCrush.Cart.Cart>(Specify<CartOpened>());");

        // Only the colliding name is qualified
        open.ShouldContain("[BobcatSlice(SliceType = typeof(OpenCart))]");
        open.ShouldContain("await WhenReceived(Specify<OpenCart>());");

        file("Cart/AddItem.cs").ShouldContain("await GivenEvents<global::CritterCrush.Cart.Cart>(theCart, Specify<CartOpened>());");

        // Another chapter's specification: CritterCrush.Specs.Cart is a namespace beside CritterCrush.Specs.Checkout
        var checkOut = file("Checkout/CheckOut.cs");
        checkOut.ShouldContain("namespace CritterCrush.Specs.Checkout;");
        checkOut.ShouldContain("await GivenEvents<global::CritterCrush.Cart.Cart>(theCart, Specify<CartOpened>());");

        // A using is never qualified
        file(EmlangSpecWriter.GlobalUsingsFile).ShouldContain("global using CritterCrush.Cart;");
    }

    [Fact]
    public async Task another_chapters_definition_names_the_aggregate_through_global_and_the_chapters_own_does_not()
    {
        (await writeSpecs(CartBoard)).ShouldBeTrue();

        var checkout = read(app, "Features", "Checkout", "CheckoutModel.cs");
        checkout.ShouldContain(".Against<global::Shop.Cart.Cart>()");
        checkout.ShouldContain(".OnStream<global::Shop.Cart.Cart>()");
        checkout.ShouldContain("model.Command<CheckOut>()");

        // In Shop.Cart itself a bare Cart is the type, so nothing there changes
        read(app, "Features", "Cart", "CartModel.cs").ShouldNotContain("global::");
        Directory.GetFiles(Path.Combine(app, "Features"), "*.cs", SearchOption.AllDirectories)
            .Where(x => !x.EndsWith("Model.cs", StringComparison.Ordinal))
            .ShouldAllBe(x => !File.ReadAllText(x).Contains("global::"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task a_chapter_named_after_its_aggregate_compiles(bool strongTypedIds, bool singleDefinition)
    {
        (await writeSpecs(CartBoard, strongTypedIds, singleDefinition)).ShouldBeTrue();
        compiles();
    }

    // An eventmodelers.ai export whose chapter is named after the slice's command: the chapter AddItem beside AddItem
    [Fact]
    public async Task a_chapter_named_after_its_command_compiles()
    {
        (await writeSpecs(Boards.Config)).ShouldBeTrue();
        read(specs, "AddItem", "AddItem.cs").ShouldContain("Specify<global::Shop.AddItem.AddItem>()");
        compiles();
    }

    [Fact]
    public async Task a_second_run_changes_nothing()
    {
        (await writeSpecs(CartBoard)).ShouldBeTrue();
        var first = Directory.EnumerateFiles(_root, "*.cs", SearchOption.AllDirectories).ToDictionary(x => x, File.ReadAllText);

        (await writeSpecs(CartBoard)).ShouldBeTrue();

        Directory.EnumerateFiles(_root, "*.cs", SearchOption.AllDirectories).ToDictionary(x => x, File.ReadAllText).ShouldBe(first);
    }

    [Fact]
    public async Task nothing_is_qualified_when_no_chapter_collides()
    {
        (await writeSpecs(Boards.Shelter)).ShouldBeTrue();

        Directory.EnumerateFiles(_root, "*.cs", SearchOption.AllDirectories)
            .Where(x => !x.EndsWith(EmlangSpecWriter.GlobalUsingsFile, StringComparison.Ordinal))
            .ShouldAllBe(x => !File.ReadAllText(x).Contains("global::"));
    }

    /// <summary>Everything the run wrote -- stubs, definitions, specifications and the spec project's own files -- in one compilation.</summary>
    private void compiles()
    {
        var sources = Directory.GetFiles(_root, "*.cs", SearchOption.AllDirectories)
            .Select(x => (Path: Path.GetRelativePath(_root, x), Content: File.ReadAllText(x)))
            .Append((Path: "Shop/Program.cs", Content: "public class Program;\n"))
            .ToList();

        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(PendingSpecCompilationTests).Assembly.Location)
            .Distinct(StringComparer.Ordinal)
            .Select(x => MetadataReference.CreateFromFile(x));

        var compilation = CSharpCompilation.Create("Shop.Specs",
            sources.Select(x => CSharpSyntaxTree.ParseText(x.Content, new CSharpParseOptions(LanguageVersion.Preview), x.Path)),
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        using var assembly = new MemoryStream();
        var emitted = compilation.Emit(assembly);
        var errors = emitted.Diagnostics.Where(x => x.Severity == DiagnosticSeverity.Error).Select(x => x.ToString()).ToList();
        errors.ShouldBeEmpty(string.Join("\n", errors) + "\n\n" + string.Join("\n\n", sources.Select(x => $"// {x.Path}\n{x.Content}")));
    }
}
#endif
