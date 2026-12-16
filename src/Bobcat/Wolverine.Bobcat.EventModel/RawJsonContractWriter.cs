using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Bobcat.EventModel;
using Bobcat.EventModel.Emlang;
using JasperFx.Events.EventModeling;
using Wolverine.Configuration.EventModeling.Scaffolding;

namespace Wolverine.Bobcat.EventModel;

/// <summary>
/// GH-6685. The pending raw-JSON contract tests <c>scaffold --pending-specs</c> writes to
/// <see cref="PendingSpecScaffolder.ContractsFile"/>: one per translation whose listener reads each message as one type
/// (<c>ReceiveRawJson&lt;T&gt;()</c>), because the other system is not a Wolverine application and its wire format is a
/// contract no Event Model step states. Each test holds a literal sample of what the system sends, built from the
/// model's example values where it gives them and a TODO where it does not, and reads it the way the listener does.
/// </summary>
/// <remarks>
/// Wolverine has no public way yet to push a raw record through a listener's own mapper (wolverine#6688), so the tests
/// share a helper that does what the listener does: the endpoint's message type, read by the endpoint's serializer.
/// </remarks>
internal static class RawJsonContractWriter
{
    /// <summary>The tests planned, and the file holding them; no file when no translation reads raw JSON.</summary>
    public sealed record Planned(IReadOnlyList<ContractTest> Tests, GeneratedFile? File);

    public static Planned Plan(PendingSpecRequest request, IReadOnlyList<EventModelSliceDescriptor> slices, string specsNamespace)
    {
        var tests = new List<ContractTest>();
        var blocks = new List<string>();
        var methods = new HashSet<string>(StringComparer.Ordinal);

        foreach (var slice in slices.Where(x => x.Pattern == SlicePattern.Translation))
        {
            if ((slice.CommandType ?? slice.ConsumedEvents.FirstOrDefault()) is not { } message) continue;
            if (request.RawJsonListeners.FirstOrDefault(x => PendingSpecScaffolder.SameMessage(message, x.MessageType, request.ResolveType)) is not
                { } listener) continue;
            if (request.ResolveType(message) is not { } type) continue;

            var system = listener.ExternalSystem
                         ?? slice.ExternalSystems.Select(x => x.Name).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));
            var method = EmlangSpecWriter.MethodName(system is null ? $"{message.Name} is read from raw json" : $"the {system} sends {message.Name}");
            for (var i = 2; !methods.Add(method); i++) method = EmlangSpecWriter.MethodName($"{method} {i}");

            var (block, unvalued) = test(slice, message, type, listener, system, method);
            blocks.Add(block);
            tests.Add(new ContractTest(slice.Name, method, listener.Uri.ToString(), message.Name, unvalued));
        }

        if (tests.Count == 0) return new Planned([], null);

        var modelName = CSharpModelWriter.Identifiers.Sanitize(request.Model.Name);
        if (modelName.Length == 0) modelName = "Imported";

        return new Planned(tests, new GeneratedFile(PendingSpecScaffolder.ContractsFile, file(specsNamespace, modelName, blocks)));
    }

    private static string file(string specsNamespace, string modelName, IReadOnlyList<string> blocks)
    {
        var builder = new StringBuilder();
        builder.Append("using System.Text;\n");
        builder.Append("using Microsoft.Extensions.DependencyInjection;\n");
        builder.Append("using Wolverine;\n");
        builder.Append("using Wolverine.Runtime;\n\n");
        builder.Append($"namespace {specsNamespace}.Contracts;\n\n");
        builder.Append("// The contracts with the systems that send this application raw JSON: each sample is what the system puts on\n");
        builder.Append("// the wire, and each test reads it the way the listener does, as the type its ReceiveRawJson<T>() names\n");
        builder.Append($"[Collection(\"{modelName}\")]\n");
        builder.Append("public class raw_json_contracts(AppFixture app)\n{\n");
        foreach (var block in blocks)
        {
            builder.Append(block);
            builder.Append('\n');
        }

        builder.Append("""
                           // TODO: read with the endpoint's ReadRawMessageAsync<T>(json), through the listener's own envelope mapper, once
                           // Wolverine has it (wolverine#6688). Until then: the endpoint's message type, read by the endpoint's serializer
                           private object ReadAsTheListenerDoes(string uri, string json)
                           {
                               var runtime = app.Host.Services.GetRequiredService<IWolverineRuntime>();
                               var endpoint = runtime.Endpoints.EndpointFor(new Uri(uri))
                                              ?? throw new InvalidOperationException($"No listener is configured at {uri}");

                               var messageType = endpoint.MessageType
                                                 ?? throw new InvalidOperationException($"{uri} has no default incoming message type (ReceiveRawJson<T>())");

                               var envelope = new Envelope { Data = Encoding.UTF8.GetBytes(json) };
                               var serializer = endpoint.DefaultSerializer ?? runtime.Options.DetermineSerializer(envelope);

                               return serializer.ReadFromData(messageType, envelope);
                           }

                       """);
        builder.Append("}\n");
        return builder.ToString();
    }

    [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = "Design-time scaffold: the application's own types, read to write code against them.")]
    private static (string Block, IReadOnlyList<string> Unvalued) test(EventModelSliceDescriptor slice, JasperFx.Descriptors.TypeDescriptor message,
        Type type, RawJsonListener listener, string? system, string method)
    {
        // The model's first example that gives the message values
        var values = slice.Specifications
            .Select(x => x.Body?.Act)
            .FirstOrDefault(x => x is not null && string.Equals(x.Subject, message.Name, StringComparison.Ordinal) && x.Values is { Count: > 0 })?.Values;
        var given = (values ?? new Dictionary<string, string>())
            .GroupBy(x => CSharpModelWriter.Identifiers.Sanitize(EmlangImport.PascalName(x.Key)), StringComparer.Ordinal)
            .ToDictionary(x => x.Key, x => x.First().Value, StringComparer.Ordinal);

        var members = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(x => x.CanRead && x.GetIndexParameters().Length == 0)
            .ToList();

        var json = new List<string>();
        var asserts = new List<string>();
        var unvalued = new List<string>();
        foreach (var member in members)
        {
            var key = JsonNamingPolicy.CamelCase.ConvertName(member.Name);
            var memberType = Nullable.GetUnderlyingType(member.PropertyType) ?? member.PropertyType;
            var value = given.GetValueOrDefault(member.Name) is { } text ? render(memberType, text.Trim()) : null;
            if (value is null)
            {
                unvalued.Add(member.Name);
                json.Add($"\"{key}\": {placeholder(memberType)}");
                continue;
            }

            json.Add($"\"{key}\": {value.Value.Json}");
            asserts.Add($"Assert.Equal({value.Value.Expected}, received.{member.Name});");
        }

        var who = system is null ? "the other system" : $"the {system}";
        var lines = new List<string>
        {
            $"    [Fact(Skip = \"Pending: check the sample is what {who} sends, then remove Skip\")]",
            $"    public void {method}()",
            "    {"
        };

        if (unvalued.Count > 0)
        {
            lines.Add($"        // TODO: what {who} sends for {string.Join(", ", unvalued)}; the model's examples give no value");
        }

        lines.Add("        const string sent = \"\"\"");
        lines.Add("            {");
        for (var i = 0; i < json.Count; i++) lines.Add($"              {json[i]}{(i < json.Count - 1 ? "," : "")}");
        lines.Add("            }");
        lines.Add("            \"\"\";");
        lines.Add("");
        lines.Add($"        var received = Assert.IsType<{message.Name}>(ReadAsTheListenerDoes({quote(listener.Uri.ToString())}, sent));");
        lines.Add("");
        if (asserts.Count == 0)
        {
            lines.Add($"        // TODO: assert the {message.Name} the sample becomes");
        }
        else
        {
            lines.AddRange(asserts.Select(x => "        " + x));
        }

        lines.Add("    }");
        return (string.Join("\n", lines) + "\n", unvalued);
    }

    private static string quote(string text) => "\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    // A member's value as JSON, and as the C# a test expects it to read back as; null for a value that does not read as the type
    private static (string Json, string Expected)? render(Type type, string text)
    {
        var invariant = CultureInfo.InvariantCulture;
        if (type == typeof(string)) return (JsonSerializer.Serialize(text), quote(text));
        if (type == typeof(Guid)) return Guid.TryParse(text, out var guid) ? ($"\"{guid}\"", $"Guid.Parse(\"{guid}\")") : null;
        if (type == typeof(bool)) return bool.TryParse(text, out var flag) ? (flag ? ("true", "true") : ("false", "false")) : null;
        if (type == typeof(int)) return int.TryParse(text, NumberStyles.Integer, invariant, out var i) ? (i.ToString(invariant), i.ToString(invariant)) : null;
        if (type == typeof(long)) return long.TryParse(text, NumberStyles.Integer, invariant, out var l) ? (l.ToString(invariant), l.ToString(invariant) + "L") : null;
        if (type == typeof(decimal))
        {
            return decimal.TryParse(text, NumberStyles.Number, invariant, out var d) ? (d.ToString(invariant), d.ToString(invariant) + "m") : null;
        }

        if (type == typeof(double))
        {
            return double.TryParse(text, NumberStyles.Float, invariant, out var d) ? (d.ToString("R", invariant), d.ToString("R", invariant) + "d") : null;
        }

        if (type == typeof(DateTimeOffset))
        {
            return DateTimeOffset.TryParse(text, invariant, DateTimeStyles.AssumeUniversal, out var at)
                ? ($"\"{at.ToString("O", invariant)}\"", $"DateTimeOffset.Parse(\"{at.ToString("O", invariant)}\")")
                : null;
        }

        if (type == typeof(DateOnly))
        {
            return DateOnly.TryParse(text, invariant, out var date)
                ? ($"\"{date.ToString("yyyy-MM-dd", invariant)}\"", $"DateOnly.Parse(\"{date.ToString("yyyy-MM-dd", invariant)}\")")
                : null;
        }

        return null;
    }

    // What a member the examples give no value is written as: the type's default, so the sample still reads
    private static string placeholder(Type type)
    {
        if (type == typeof(string)) return "\"\"";
        if (type == typeof(Guid)) return $"\"{Guid.Empty}\"";
        if (type == typeof(bool)) return "false";
        if (type.IsEnum || type == typeof(int) || type == typeof(long) || type == typeof(short) || type == typeof(decimal)
            || type == typeof(double) || type == typeof(float)) return "0";
        if (type == typeof(DateTimeOffset) || type == typeof(DateTime)) return "\"2026-01-01T00:00:00+00:00\"";
        if (type == typeof(DateOnly)) return "\"2026-01-01\"";
        return "null";
    }
}
