using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

/// <summary>
///     GH-6569. Reads the trim and AOT warnings out of a Native AOT publish made with <c>TrimmerSingleWarn=false</c>, and
///     splits them into the ones whose origin is Wolverine's own -- its source, or the <c>Internal.Generated</c> code it
///     writes into an application -- and the ones that come from dependencies.
/// </summary>
/// <remarks>
///     ILC writes a warning as <c>file(line): Trim analysis warning IL2067: Origin.Member(Args): message</c>, or with
///     <c>ILC : </c> in place of the file when the origin has no sequence point (an attribute, as with the generated
///     <c>HttpAotRoots.Pin()</c>). The origin member is what decides, not the file: on CI the dependencies' paths and
///     Wolverine's own can both be the deterministic <c>/_/src/...</c>. The Roslyn analyzer's warnings for the smoke
///     project itself carry a file and no origin; Wolverine's own libraries build with TreatWarningsAsErrors, so an
///     analyzer warning there fails the build before ILC runs.
/// </remarks>
static class AotWarnings
{
    static readonly Regex IlcWarning = new(
        @"^(?:(?<file>.+?)\(\d+(?:,\d+)?\)|ILC) ?: (?:(?:Trim|AOT|Single-file) analysis )?warning (?<code>IL\d{4}): (?<rest>.*)$",
        RegexOptions.Compiled);

    // The project and target framework MSBuild appends to every warning it relays
    static readonly Regex ProjectSuffix = new(@"\s+\[[^\]]+\]$", RegexOptions.Compiled);

    public record Warning(string Code, string File, string Origin, string Text);

    public record Classified(IReadOnlyList<Warning> Wolverine, IReadOnlyList<Warning> Dependencies);

    /// <param name="lines">The publish output</param>
    /// <param name="sourceRoot">The repository's <c>src</c> folder, with a trailing separator</param>
    public static Classified Classify(IEnumerable<string> lines, string sourceRoot)
    {
        var warnings = lines
            .Select(x => ProjectSuffix.Replace(x.Trim(), ""))
            .Distinct()
            .Select(parse)
            .Where(x => x != null)
            .ToArray();

        var wolverine = warnings.Where(x => isWolverines(x, sourceRoot)).ToArray();
        return new Classified(wolverine, warnings.Except(wolverine).ToArray());
    }

    static Warning parse(string line)
    {
        var match = IlcWarning.Match(line);
        if (!match.Success) return null;

        var file = match.Groups["file"].Success ? match.Groups["file"].Value : null;
        var rest = match.Groups["rest"].Value;

        // An ILC warning names its origin member first -- "Trim analysis warning", "AOT analysis warning", or a bare
        // "ILC : warning" for the single-file codes such as IL3000. A Roslyn analyzer warning goes straight to
        // "Using member ..."
        var fromIlc = file == null || line.Contains(" analysis warning ", StringComparison.Ordinal);
        var separator = rest.IndexOf(": ", StringComparison.Ordinal);
        var origin = separator > 0 && fromIlc ? rest[..separator] : null;

        return new Warning(match.Groups["code"].Value, file, origin, line);
    }

    static bool isWolverines(Warning warning, string sourceRoot)
    {
        if (warning.Origin != null)
        {
            return warning.Origin.StartsWith("Wolverine.", StringComparison.Ordinal) ||
                   warning.Origin.StartsWith("Internal.Generated.", StringComparison.Ordinal);
        }

        // No origin: the analyzer, over a file. Wolverine's when it is under src/ and is not a test project's own
        // hand-written code
        if (warning.File == null) return false;

        var file = warning.File.Replace('\\', '/');
        if (!file.StartsWith(sourceRoot.Replace('\\', '/'), StringComparison.Ordinal)) return false;
        if (file.Contains("/Internal/Generated/", StringComparison.Ordinal)) return true;

        return !file[sourceRoot.Length..].StartsWith("Testing/", StringComparison.Ordinal);
    }

    public static string Describe(Classified classified)
    {
        static string list(IEnumerable<Warning> warnings) => string.Join(Environment.NewLine,
            warnings.OrderBy(x => x.Code).ThenBy(x => x.Text).Select(x => "    " + x.Text));

        static string counts(IEnumerable<Warning> warnings) => string.Join(", ",
            warnings.GroupBy(x => x.Code).OrderBy(x => x.Key).Select(x => $"{x.Key} x{x.Count()}"));

        return $"{classified.Wolverine.Count} trim/AOT warning(s) from Wolverine's own source or generated code" +
               (classified.Wolverine.Count == 0 ? "" : $" ({counts(classified.Wolverine)}):{Environment.NewLine}{list(classified.Wolverine)}") +
               $"{Environment.NewLine}{classified.Dependencies.Count} from dependencies or the application's own code, listed only" +
               (classified.Dependencies.Count == 0 ? "" : $" ({counts(classified.Dependencies)}):{Environment.NewLine}{list(classified.Dependencies)}");
    }
}
