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
/// Each test reads the sample with the endpoint's <c>ReadRawMessageAsync&lt;T&gt;()</c> (GH-6688), through the listener's own
/// envelope mapper. An endpoint whose transport cannot read a raw payload that way yet keeps its test, which then reads the
/// sample with the endpoint's message type and serializer, with a TODO saying why.
/// </remarks>
internal static class RawJsonContractWriter
{
    /// <summary>The tests planned, and the file holding them; no file when no translation reads raw JSON.</summary>
    public sealed record Planned(IReadOnlyList<ContractTest> Tests, GeneratedFile? File);

    /// <param name="request">The scaffold's request: the listeners, and how to resolve a message's type.</param>
    /// <param name="slices">The slices to look at; only the translations among them whose message a raw-JSON listener reads get a test.</param>
    /// <param name="specsNamespace">The spec project's namespace.</param>
    /// <param name="typeName">
    /// GH-6703: how the tests name each message type. Its own name where the spec project's global usings bring its namespace
    /// in, its <c>global::</c> name where they do not -- a translation whose handler exists gets its test with no
    /// specification of this run beside it to bring the namespace in.
    /// </param>
    public static Planned Plan(PendingSpecRequest request, IEnumerable<EventModelSliceDescriptor> slices, string specsNamespace,
        Func<Type, string>? typeName = null)
    {
        typeName ??= x => x.Name;
        var tests = new List<ContractTest>();
        var blocks = new List<string>();
        var fallback = false;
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

            var (block, unvalued) = test(slice, message, type, typeName(type), listener, system, method);
            fallback |= !listener.SupportsRawMessageReading;
            blocks.Add(block);
            tests.Add(new ContractTest(slice.Name, method, listener.Uri.ToString(), message.Name, unvalued)
            {
                ReadsAsTheListener = listener.SupportsRawMessageReading
            });
        }

        if (tests.Count == 0) return new Planned([], null);

        var modelName = CSharpModelWriter.Identifiers.Sanitize(request.Model.Name);
        if (modelName.Length == 0) modelName = "Imported";

        return new Planned(tests, new GeneratedFile(PendingSpecScaffolder.ContractsFile, file(specsNamespace, modelName, blocks, fallback)));
    }

    private static string file(string specsNamespace, string modelName, IReadOnlyList<string> blocks, bool fallback)
    {
        var builder = new StringBuilder();
        if (fallback) builder.Append("using System.Text;\n");
        builder.Append("using Microsoft.Extensions.DependencyInjection;\n");
        if (fallback) builder.Append("using Wolverine;\n");
        builder.Append("using Wolverine.Configuration;\n");
        builder.Append("using Wolverine.Runtime;\n\n");
        builder.Append($"namespace {specsNamespace}.Contracts;\n\n");
        builder.Append("// The contracts with the systems that send this application raw JSON: each sample is what the system puts on\n");
        builder.Append("// the wire, and each test reads it the way the listener does, as the type its ReceiveRawJson<T>() names\n");
        builder.Append($"[Collection(\"{modelName}\")]\n");
        builder.Append("public class raw_json_contracts(AppFixture app)\n{\n");
        for (var i = 0; i < blocks.Count; i++)
        {
            if (i > 0) builder.Append('\n');
            builder.Append(blocks[i]);
        }

        // The listener's own reader (GH-6688)
        builder.Append('\n');
        builder.Append("""
                           private Endpoint Listener(string uri)
                               => app.Host.Services.GetRequiredService<IWolverineRuntime>().Endpoints.EndpointFor(new Uri(uri))
                                  ?? throw new InvalidOperationException($"No listener is configured at {uri}");

                       """);

        if (fallback)
        {
            builder.Append('\n');
            builder.Append("""
                           // For a transport that cannot read a raw payload as its listener would yet: the endpoint's message type,
                           // read by the endpoint's serializer, which is what ReceiveRawJson<T>() does without the transport's own mapper
                           private object ReadWithTheEndpointsSerializer(string uri, string json)
                           {
                               var runtime = app.Host.Services.GetRequiredService<IWolverineRuntime>();
                               var endpoint = Listener(uri);

                               var messageType = endpoint.MessageType
                                                 ?? throw new InvalidOperationException($"{uri} has no default incoming message type (ReceiveRawJson<T>())");

                               var envelope = new Envelope { Data = Encoding.UTF8.GetBytes(json) };
                               var serializer = endpoint.DefaultSerializer ?? runtime.Options.DetermineSerializer(envelope);

                               return serializer.ReadFromData(messageType, envelope);
                           }

                       """);
        }

        builder.Append("}\n");
        return builder.ToString();
    }

    [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = "Design-time scaffold: the application's own types, read to write code against them.")]
    private static (string Block, IReadOnlyList<string> Unvalued) test(EventModelSliceDescriptor slice, JasperFx.Descriptors.TypeDescriptor message,
        Type type, string typeName, RawJsonListener listener, string? system, string method)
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
        var supported = listener.SupportsRawMessageReading;
        var lines = new List<string>
        {
            $"    [Fact(Skip = \"Pending: check the sample is what {who} sends, then remove Skip\")]",
            $"    public {(supported ? "async Task" : "void")} {method}()",
            "    {"
        };

        if (!supported)
        {
            lines.Add($"        // TODO: {listener.Uri.Scheme} endpoints cannot read a raw payload as their listener would yet (ReadRawMessageAsync reads");
            lines.Add("        // Kafka, RabbitMQ, Azure Service Bus, Amazon SQS and NATS), so this reads it with the endpoint's serializer");
        }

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
        lines.Add(supported
            ? $"        var received = await Listener({quote(listener.Uri.ToString())}).ReadRawMessageAsync<{typeName}>(sent);"
            : $"        var received = Assert.IsType<{typeName}>(ReadWithTheEndpointsSerializer({quote(listener.Uri.ToString())}, sent));");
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
