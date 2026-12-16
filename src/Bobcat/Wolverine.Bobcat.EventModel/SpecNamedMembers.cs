using Bobcat.EventModel;
using Bobcat.EventModel.Emlang;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Wolverine.Bobcat.EventModel;

/// <summary>
/// GH-6086: what <c>write-specs</c> lets Bobcat.EventModel's stub merge add to a stub that already exists. That merge
/// appends every board member a stub lacks (bobcat#851), which cannot tell a member new on the board from one the
/// review deleted. <c>write-specs</c> promises only the members the specifications need, so before the merge sees the
/// generated stubs, a member an existing stub lacks is taken out of them unless a specification names it: one this
/// run writes, or one already in the spec project. What is left out is reported, never added.
/// </summary>
internal static class SpecNamedMembers
{
    /// <summary>
    /// A board member a stub lacks and neither its definition's <c>model.Shape</c> nor any specification names:
    /// removed from the code by hand, or new on the board with nothing yet that needs it. Nothing is added.
    /// </summary>
    public const string FieldRemovedInCode = "field-removed-in-code";

    private static readonly CSharpParseOptions parse = new(LanguageVersion.Preview);

    /// <summary>
    /// Every identifier and identifier-like string literal the specifications name: the existing spec project's
    /// files whole, and of the generated specifications only the methods the spec project does not already have,
    /// which are the ones a merge or a new file writes.
    /// </summary>
    public static HashSet<string> NamedBySpecifications(IEnumerable<GeneratedFile> generated, string specsDirectory)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in sourceFiles(specsDirectory))
        {
            addNames(CSharpSyntaxTree.ParseText(File.ReadAllText(file), parse).GetRoot(), names);
        }

        var index = SourceIndex.Scan(specsDirectory);
        foreach (var file in generated)
        {
            var root = CSharpSyntaxTree.ParseText(file.Content, parse).GetCompilationUnitRoot();

            // GH-6685: a Given factory names the identity member it sets, which the specifications calling it no longer do
            if (file.Path.StartsWith(GivenVocabulary.Folder + "/", StringComparison.Ordinal))
            {
                addNames(root, names);
                continue;
            }

            foreach (var type in root.DescendantNodes().OfType<ClassDeclarationSyntax>())
            {
                if (ImportMerge.FeatureOf(type) is not { } feature) continue;
                foreach (var method in type.Members.OfType<MethodDeclarationSyntax>())
                {
                    if (!index.HasSpec(feature, method.Identifier.ValueText)) addNames(method, names);
                }
            }
        }

        return names;
    }

    /// <summary>
    /// The generated stubs with every member taken out that an existing stub in the same file lacks and no
    /// specification names, and a callout for each. A type the code has grown behaviour on is left alone: the
    /// stub merge reports its missing members and adds none.
    /// </summary>
    public static IReadOnlyList<GeneratedFile> Filter(IReadOnlyList<GeneratedFile> stubs, string directory, SourceIndex index,
        IReadOnlySet<string> named, List<ImportCallout> callouts)
    {
        var shapes = new Lazy<Dictionary<string, HashSet<string>>>(() => shapeFields(directory));
        var filtered = new List<GeneratedFile>(stubs.Count);

        foreach (var file in stubs)
        {
            var path = Path.GetFullPath(Path.Combine(directory, file.Path.Replace('/', Path.DirectorySeparatorChar)));
            if (!File.Exists(path))
            {
                filtered.Add(file);
                continue;
            }

            var root = CSharpSyntaxTree.ParseText(file.Content, parse).GetCompilationUnitRoot();
            var removals = new List<SyntaxNode>();

            foreach (var type in ImportMerge.TopLevelTypes(root))
            {
                var name = type.Identifier.ValueText;
                var existing = index.TypesNamed(name)
                    .FirstOrDefault(x => string.Equals(Path.GetFullPath(x.Path), path, StringComparison.Ordinal)).Declaration;
                if (existing is null || !isStub(existing)) continue;

                var have = membersOf(existing).Select(x => x.Name).ToHashSet(StringComparer.Ordinal);
                foreach (var (member, memberType, node) in membersOf(type))
                {
                    if (have.Contains(member) || named.Contains(member)) continue;

                    removals.Add(node);
                    callouts.Add(leftOut(name, member, memberType, node.ToString(), path,
                        shapes.Value.TryGetValue(name, out var fields) && fields.Contains(member)));
                }
            }

            filtered.Add(removals.Count == 0
                ? file
                : file with { Content = root.RemoveNodes(removals, SyntaxRemoveOptions.KeepNoTrivia)!.ToFullString() });
        }

        return filtered;
    }

    private static ImportCallout leftOut(string type, string member, string memberType, string text, string path, bool shaped)
    {
        var file = Path.GetFileName(path);

        // JEREMY: the two messages below are factual drafts; reword them in your voice
        var message = shaped
            ? $"The board names {memberType} {member} on {type}, and the definition's model.Shape<{type}>() declares it, but {type} in {file} does not "
              + "and no specification names it. Nothing was added: write-specs merges only the members a specification names."
            : $"The board names {memberType} {member} on {type}, which neither {type} in {file}, its model.Shape<{type}>() nor any specification names. "
              + "Nothing was added: write-specs merges only the members a specification names. If it was removed by hand, nothing more to do.";

        return new ImportCallout("", shaped ? ImportCalloutCodes.FieldDiffersFromBoard : FieldRemovedInCode, [], message, null)
        {
            File = path, Type = type, Field = member, Fix = $"Add {text} to {type} in {file} if the board is right."
        };
    }

    /// <summary>Bobcat.EventModel's rule (bobcat#851): a record of nothing but its positional parameters, or a class of nothing but auto-properties.</summary>
    private static bool isStub(BaseTypeDeclarationSyntax declaration) => declaration switch
    {
        RecordDeclarationSyntax record => record.Members.Count == 0,
        ClassDeclarationSyntax type => type.Members.All(x => x is PropertyDeclarationSyntax
        {
            AccessorList: { } accessors, ExpressionBody: null
        } && accessors.Accessors.All(a => a.Body is null && a.ExpressionBody is null)),
        _ => false
    };

    /// <summary>A type's members as the stub merge compares them: a record's positional parameters, then its properties.</summary>
    private static IEnumerable<(string Name, string Type, SyntaxNode Node)> membersOf(BaseTypeDeclarationSyntax type)
    {
        if (type is RecordDeclarationSyntax { ParameterList: { } parameters })
        {
            foreach (var parameter in parameters.Parameters)
            {
                if (parameter.Type is not null) yield return (parameter.Identifier.ValueText, parameter.Type.ToString(), parameter);
            }
        }

        if (type is TypeDeclarationSyntax declaration)
        {
            foreach (var property in declaration.Members.OfType<PropertyDeclarationSyntax>())
                yield return (property.Identifier.ValueText, property.Type.ToString(), property);
        }
    }

    /// <summary>The fields each <c>model.Shape&lt;T&gt;()</c> statement under <paramref name="directory"/> declares, by type.</summary>
    private static Dictionary<string, HashSet<string>> shapeFields(string directory)
    {
        var shapes = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var file in sourceFiles(directory))
        {
            var text = File.ReadAllText(file);
            if (!text.Contains("Shape<", StringComparison.Ordinal)) continue;

            var root = CSharpSyntaxTree.ParseText(text, parse).GetRoot();
            foreach (var statement in root.DescendantNodes().OfType<ExpressionStatementSyntax>())
            {
                var shape = statement.DescendantNodes().OfType<GenericNameSyntax>()
                    .FirstOrDefault(x => x.Identifier.ValueText == "Shape" && x.TypeArgumentList.Arguments.Count == 1);
                if (shape is null) continue;

                var type = shape.TypeArgumentList.Arguments[0].ToString().Split('.').Last();
                if (!shapes.TryGetValue(type, out var fields)) shapes[type] = fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var invocation in statement.DescendantNodes().OfType<InvocationExpressionSyntax>())
                {
                    if (invocation.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Field" }
                        && invocation.ArgumentList.Arguments.FirstOrDefault()?.Expression is LiteralExpressionSyntax literal
                        && literal.IsKind(SyntaxKind.StringLiteralExpression))
                    {
                        fields.Add(literal.Token.ValueText);
                    }
                }
            }
        }

        return shapes;
    }

    private static void addNames(SyntaxNode node, HashSet<string> names)
    {
        foreach (var token in node.DescendantTokens())
        {
            if (token.IsKind(SyntaxKind.IdentifierToken)) names.Add(token.ValueText);
            else if (token.IsKind(SyntaxKind.StringLiteralToken) && SyntaxFacts.IsValidIdentifier(token.ValueText)) names.Add(token.ValueText);
        }
    }

    private static IEnumerable<string> sourceFiles(string directory)
    {
        if (!Directory.Exists(directory)) yield break;

        foreach (var file in Directory.EnumerateFiles(directory, "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(directory, file).Split(Path.DirectorySeparatorChar);
            if (relative.SkipLast(1).Any(x => x is "bin" or "obj" || x.StartsWith('.'))) continue;
            yield return file;
        }
    }
}
