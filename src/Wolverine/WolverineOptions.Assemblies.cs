using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using JasperFx;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Microsoft.Extensions.Hosting;
using Wolverine.Attributes;

namespace Wolverine;

public sealed partial class WolverineOptions
{
    /// <summary>
    ///     You may use this to "help" Wolverine in testing scenarios to force
    ///     it to consider this assembly as the main application assembly rather
    ///     that assuming that the IDE or test runner assembly is the application assembly
    /// </summary>
    public static Assembly? RememberedApplicationAssembly;

    /// <summary>
    ///     Clears <see cref="RememberedApplicationAssembly"/> and JasperFx's own
    ///     <c>JasperFxOptions.RememberedApplicationAssembly</c>, so the next host to start without an explicit
    ///     application assembly resolves its own again. For test fixtures that start several hosts in one process.
    /// </summary>
    public static void ResetRememberedApplicationAssembly()
    {
        RememberedApplicationAssembly = null;
        JasperFxOptions.ResetRememberedApplicationAssembly();
    }

    /// <summary>
    ///     Whether this host takes part in the process-wide <see cref="RememberedApplicationAssembly"/> (and JasperFx's
    ///     twin). The default is true: the first host to start records its application assembly, and every later host
    ///     that doesn't name one reuses it. Set this to false and the host neither records nor reuses the remembered
    ///     assembly; without an explicit <see cref="ApplicationAssembly"/> it uses the assembly that called
    ///     <c>UseWolverine()</c> or <c>AddWolverine()</c>. Useful in a test suite where handler discovery would
    ///     otherwise depend on which test ran first (GH-3521).
    /// </summary>
    public bool RememberApplicationAssembly { get; set; } = true;

    // GH-3521: the assembly this host's registration seeded JasperFxOptions.RememberedApplicationAssembly with, so a
    // host that turns RememberApplicationAssembly off (which the registration can't see yet) can take it back
    internal Assembly? SeededRememberedApplicationAssembly { get; set; }

    internal void ForgetSeededRememberedApplicationAssembly()
    {
        var seeded = SeededRememberedApplicationAssembly;
        if (seeded == null) return;

        // Only if no other host has replaced it since
        Interlocked.CompareExchange(ref JasperFxOptions.RememberedApplicationAssembly, null, seeded);
        SeededRememberedApplicationAssembly = null;
    }

    // GH-3521: a warning buffered during options configuration (before any logger exists) and emitted at
    // WolverineRuntime startup when an implicit host silently inherited a different host's scanned assembly.
    internal string? ApplicationAssemblyReuseWarning { get; private set; }

    private Assembly? _applicationAssembly;

    /// <summary>
    ///     The main application assembly for this Wolverine system. You may need or want to explicitly set this in automated
    ///     test harness
    ///     scenarios. Defaults to the application entry assembly
    /// </summary>
    public Assembly? ApplicationAssembly
    {
        get => _applicationAssembly;
        set
        {
            _applicationAssembly = value;

            if (value != null)
            {
                HandlerGraph.Discovery.Assemblies.Fill(value);

                // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
                if (CodeGeneration != null)
                {
                    CodeGeneration.ApplicationAssembly = value;
                    CodeGeneration.ReferenceAssembly(value);
                }
            }
        }
    }

    /// <summary>
    ///     All of the assemblies that Wolverine is searching for message handlers and
    ///     other Wolverine items
    /// </summary>
    public IEnumerable<Assembly> Assemblies => HandlerGraph.Discovery.Assemblies;


    // determineCallingAssembly is a best-effort fallback that runs only when the
    // caller didn't pass an assemblyName to UseWolverine, the cached
    // RememberedApplicationAssembly is empty, AND jasperfx.ApplicationAssembly is
    // also empty. AOT-clean apps avoid this path entirely: they explicitly set
    // ApplicationAssembly (or pass assemblyName to UseWolverine) — see the AOT
    // publishing guide. The StackFrame.GetMethod() reflection is only used to
    // identify which calling assembly *registered* Wolverine; the call doesn't
    // need full method metadata, just DeclaringType.Assembly. Trim removal of
    // method bodies still leaves the declaring-type metadata intact for normally-
    // reachable methods, so the practical risk is low even outside the AOT path.
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Best-effort caller-assembly resolution; AOT-clean apps set ApplicationAssembly explicitly. See AOT guide.")]
    private static Assembly? determineCallingAssembly()
    {
        var stack = new StackTrace();
        var frames = stack.GetFrames();

        // Anchor at the end of the INNERMOST contiguous run of Wolverine frames — the call chain that
        // led here — never at the last Wolverine frame anywhere in the stack. The stack does not always
        // end at the registering caller: any Wolverine frame deeper in the stack (a callback invoked
        // from Wolverine code, or an async continuation chain a completing Wolverine task ran inline)
        // pulled a whole-stack anchor past the real caller, so the walk resolved whoever invoked the
        // OUTER Wolverine code instead. Captured live in a full CoreTests run: a prior test's
        // TrackedSession.ExecuteAndTrackAsync completed and ran its continuations inline on the
        // thread-pool thread, straight through xunit and into the next test's synchronous UseWolverine —
        // leaving that stale Wolverine frame 200+ frames down, where LastOrDefault anchored, found only
        // thread-pool frames beyond it, and fell through to Assembly.GetEntryAssembly(). That is why
        // Module1-registered hosts resolved "CoreTests" in full-suite runs while passing in isolation.
        var index = -1;
        for (var i = 0; i < frames.Length; i++)
        {
            if (!frames[i].HasMethod() || frames[i].GetMethod() is not { } method)
            {
                // A native transition or metadata-less frame neither extends nor ends the run
                continue;
            }

            if (method.DeclaringType?.Assembly.GetName().Name == "Wolverine")
            {
                index = i;
                continue;
            }

            // First method-bearing frame outside Wolverine: the contiguous run has ended
            break;
        }

        // GH-4287. Under Native AOT no stack frame carries method metadata at all, so the anchor
        // search above finds nothing and index stays -1 -- and this walk's whole-stack predecessor
        // then read frames[-1], an IndexOutOfRangeException out of EVERY public bootstrap entry
        // point. With no Wolverine frame visible there is nothing to walk out from; the entry
        // assembly is the best -- and in an AOT/single-file publish, the correct -- answer.
        if (index < 0)
        {
            return Assembly.GetEntryAssembly();
        }

        for (var i = index + 1; i < frames.Length; i++)
        {
            var candidate = frames[i];
            var assembly = candidate.GetMethod()?.DeclaringType?.Assembly;

            if (assembly is null)
            {
                continue;
            }

            if (assembly.HasAttribute<WolverineIgnoreAttribute>())
            {
                continue;
            }

            var assemblyName = assembly.GetName().Name;

            if (assemblyName is null)
            {
                continue;
            }

            if (assemblyName.StartsWith("System") || assemblyName.StartsWith("Microsoft") ||
                IsTestRunnerAssembly(assemblyName) || IsNeverAnApplicationAssembly(assembly) ||
                ReferencesNoWolverineAssembly(assembly))
            {
                continue;
            }

            return assembly;
        }

        return Assembly.GetEntryAssembly();
    }

    // GH-3776: a test-runner assembly is never the application assembly. determineCallingAssembly walks the
    // stack for the first frame outside Wolverine that isn't System*/Microsoft*, but under an async test
    // fixture the frames between Wolverine and the test class belong to the RUNNER, not the test assembly —
    // so xUnit v3's own "xunit.v3.core" was adopted for handler discovery. Discovery then scanned an assembly
    // with no handlers in it and every conventionally-discovered handler in the test assembly vanished, with
    // only a downstream IndeterminateRoutesException ("Could not determine any valid subscribers or local
    // handlers") to show for it. Skipping the runner lets the walk continue out to the test assembly; if
    // nothing else matches, the Assembly.GetEntryAssembly() fallback is the test assembly anyway.
    //
    // Prefix matching is deliberate: it covers xunit.v3.core / xunit.execution.dotnet / nunit.framework and
    // the runner hosts, without needing to track exact assembly names across runner versions.
    internal static bool IsTestRunnerAssembly(string assemblyName)
    {
        return assemblyName.StartsWith("xunit", StringComparison.OrdinalIgnoreCase)
               || assemblyName.StartsWith("nunit", StringComparison.OrdinalIgnoreCase)
               || assemblyName.StartsWith("TUnit", StringComparison.OrdinalIgnoreCase)
               || assemblyName.StartsWith("MSTest", StringComparison.OrdinalIgnoreCase)
               || assemblyName.StartsWith("testhost", StringComparison.OrdinalIgnoreCase)
               || assemblyName.StartsWith("ReSharperTestRunner", StringComparison.OrdinalIgnoreCase)
               || assemblyName.StartsWith("JetBrains.", StringComparison.OrdinalIgnoreCase);
    }

    // GH-3778: assemblies that cannot be the application, whatever the stack says.
    //
    // This is where the divergence warning's noise actually came from, and it is not what the issue
    // guessed. Instrumenting a fully green CoreTests run, 41 of 46 warnings named an assembly like
    // "ofqrxydn.tlz" -- Roslyn's Path.GetRandomFileName() default, i.e. Wolverine's OWN generated code
    // assembly, whose name is different on every run. Another 5 named "JasperFx". Not one named an
    // extension. The walk knew about System*/Microsoft*/test runners and nothing else, so the first
    // frame outside Wolverine was frequently code Wolverine had generated moments earlier.
    //
    // This matters beyond the warning: the same walk picks the application assembly for handler
    // discovery in the else-branch of establishApplicationAssembly. Adopting a generated assembly
    // there means scanning an assembly with no handlers in it -- the same silent-discovery-failure
    // shape as GH-3776, which took a day to find the last time.
    [UnconditionalSuppressMessage("SingleFile", "IL3000",
        Justification = "The empty-Location case IS the intent here. In a single-file app every assembly reports an empty location, so this predicate skips them all and determineCallingAssembly falls through to its Assembly.GetEntryAssembly() fallback — which in a single-file app is the application assembly. Correct answer either way.")]
    internal static bool IsNeverAnApplicationAssembly(Assembly assembly)
    {
        // Reflection.Emit output. Never on disk, never the application.
        if (assembly.IsDynamic) return true;

        // Runtime-compiled and loaded from a byte array (JasperFx.RuntimeCompiler), which is what the
        // random 8.3-style names above are.
        //
        // Single-file publish also reports an empty Location for every assembly, so there the walk
        // skips everything and lands on the Assembly.GetEntryAssembly() fallback below -- which in a
        // single-file app IS the application assembly. Right answer, different route.
        if (assembly.Location.IsEmpty()) return true;

        // The framework underneath Wolverine. Core Wolverine already excludes itself by carrying
        // [assembly: WolverineIgnore]; JasperFx carries no such marker, so it is named here.
        var name = assembly.GetName().Name;
        return name is not null &&
               (name == "JasperFx" || name.StartsWith("JasperFx.", StringComparison.OrdinalIgnoreCase));
    }

    // GH-7128: a frame on the registration stack whose assembly references no Wolverine assembly at all can't be the
    // application that registered Wolverine. The walk reached Npgsql when the first host of a test process was
    // registered from an assembly Wolverine ignores, inside a continuation Npgsql ran: code generation then couldn't
    // find Wolverine.Postgresql and every later host in the process failed too. The same goes for any other driver or
    // client library (MySqlConnector, a broker client, Polly), so this checks the references instead of naming them.
    //
    // Only for the stack walk: an assembly the host names (IHostEnvironment.ApplicationName) or the user sets
    // explicitly is still honoured. When the walk skips everything, Assembly.GetEntryAssembly() is the answer, as before.
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Only reached from determineCallingAssembly's stack walk, which a native image never takes (no frame carries method metadata there, GH-4287). Trimming keeps the reference to Wolverine of any assembly that calls into it, so a trimmed reference can only make a library look like what it is.")]
    internal static bool ReferencesNoWolverineAssembly(Assembly assembly)
    {
        AssemblyName[] references;
        try
        {
            references = assembly.GetReferencedAssemblies();
        }
        catch (Exception)
        {
            // Can't tell, so don't skip it
            return false;
        }

        foreach (var reference in references)
        {
            var name = reference.Name;
            if (name == null) continue;

            if (name == "Wolverine" || name.StartsWith("Wolverine.", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private void establishApplicationAssembly(string? assemblyName)
    {
        if (assemblyName.IsNotEmpty())
        {
            ApplicationAssembly ??= Assembly.Load(assemblyName);
        }
        else if (!RememberApplicationAssembly)
        {
            // GH-3521: opted out of the process-wide pin, so use where this host was registered, and record nothing
            ApplicationAssembly = RegistrationCallingAssembly ?? determineCallingAssembly();
        }
        else if (RememberedApplicationAssembly != null)
        {
            // GH-3778: this branch adopts an assembly pinned by whichever host started FIRST in the
            // process — the precise situation the divergence warning exists for — and used to do it
            // in silence. Only the jasperfx.ApplicationAssembly path in ReadJasperFxOptions checked,
            // so the warning could not fire on the path most likely to need it. JasperFxOptions
            // already calls its equivalent from the same branch; this closes the gap.
            ApplicationAssembly = RememberedApplicationAssembly;
            CheckForDivergentApplicationAssembly(RememberedApplicationAssembly);
        }
        else
        {
            RememberedApplicationAssembly = ApplicationAssembly = determineCallingAssembly();
        }

        if (ApplicationAssembly == null)
        {
            throw new InvalidOperationException("Unable to determine an application assembly");
        }

        HandlerGraph.Discovery.Assemblies.Fill(ApplicationAssembly);
    }

    /// <summary>
    /// GH-5667. Adopts the assembly the host names through <see cref="IHostEnvironment.ApplicationName"/> when
    /// nothing named the application assembly explicitly and JasperFx's answer is only a guess.
    ///
    /// <para>Under WebApplicationFactory (Alba) the entry assembly is the TEST project. When anything calls
    /// AddJasperFx() before UseWolverine() -- AddMarten() in a typical web application -- JasperFx pins the
    /// process-wide application assembly from its own resolution, which returns the entry assembly outright once
    /// that references a JasperFx tool such as Marten. ReadJasperFxOptions then adopted the test project, handler
    /// discovery found nothing, and every message failed with IndeterminateRoutesException. A pin left by an
    /// earlier host in the same process did the same to a second WebApplicationFactory host.</para>
    ///
    /// <para>WebApplicationFactory sets ApplicationName to the application's assembly name, and ASP.NET Core finds
    /// the application's MVC parts from the same value. It only counts here when it differs from the entry
    /// assembly's name, which is its default everywhere else: a console host, <c>dotnet run</c> and the codegen
    /// and describe commands all leave it alone, so the resolution they already had is unchanged.</para>
    /// </summary>
    internal void ReadHostEnvironment(IHostEnvironment? environment, JasperFxOptions jasperfx)
    {
        // Named explicitly on Wolverine, or through UseWolverine(assemblyName)
        if (_applicationAssembly != null) return;

        // Named explicitly on JasperFx, through CritterStackDefaults() or SetApplicationProject()
        var entryAssembly = Assembly.GetEntryAssembly();
        if (!IsGuessedApplicationAssembly(jasperfx.ApplicationAssembly, JasperFxOptions.RememberedApplicationAssembly,
                entryAssembly))
        {
            return;
        }

        var named = AssemblyNamedByHost(environment?.ApplicationName, entryAssembly);
        if (named != null)
        {
            ApplicationAssembly = named;
        }
    }

    /// <summary>
    /// GH-6193. The application assembly <see cref="ReadHostEnvironment"/> and <see cref="ReadJasperFxOptions(JasperFxOptions)"/>
    /// are going to settle on, for an extension that has to scan it while services are still being registered, such
    /// as <c>UseFluentValidation()</c> discovering validators. It assigns nothing: an extension that wrote its guess
    /// into <see cref="ApplicationAssembly"/> made it look like an explicit choice, and the host's own name for the
    /// application (GH-5667) was then never read.
    /// </summary>
    internal Assembly? ProvisionalApplicationAssembly(IHostEnvironment? environment, JasperFxOptions? jasperfx)
    {
        if (_applicationAssembly != null) return _applicationAssembly;

        var fromJasperFx = jasperfx?.ApplicationAssembly;
        var entryAssembly = Assembly.GetEntryAssembly();
        if (IsGuessedApplicationAssembly(fromJasperFx, JasperFxOptions.RememberedApplicationAssembly, entryAssembly)
            && AssemblyNamedByHost(environment?.ApplicationName, entryAssembly) is { } named)
        {
            return named;
        }

        return fromJasperFx;
    }

    // GH-5667. Whether JasperFx's application assembly is a guess rather than an explicit choice. JasperFx doesn't
    // record which it was, but a guess is always one of these: nothing yet, the process-wide pin (which the first
    // host's guess set), the entry assembly (what JasperFx guesses when the entry assembly references a JasperFx
    // tool), or a test runner. An explicit choice that happens to equal the pin is indistinguishable, and the host
    // name only replaces it when the host names some other assembly.
    internal static bool IsGuessedApplicationAssembly(Assembly? candidate, Assembly? pinned, Assembly? entry)
    {
        if (candidate == null) return true;
        if (candidate == pinned || candidate == entry) return true;

        return candidate.GetName().Name is { } name && IsTestRunnerAssembly(name);
    }

    // GH-5667. The assembly an IHostEnvironment.ApplicationName names, if the host named one deliberately: a name
    // equal to the entry assembly's is just the default, and a name that loads no assembly (an application can set
    // any display name it likes) is ignored. A test runner or generated assembly is never adopted, whatever its name.
    internal static Assembly? AssemblyNamedByHost(string? applicationName, Assembly? entryAssembly)
    {
        if (applicationName.IsEmpty()) return null;

        if (entryAssembly != null &&
            string.Equals(entryAssembly.GetName().Name, applicationName, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        Assembly assembly;
        try
        {
            assembly = Assembly.Load(new AssemblyName(applicationName));
        }
        catch (Exception)
        {
            return null;
        }

        var name = assembly.GetName().Name;
        if (name == null || IsTestRunnerAssembly(name) || IsNeverAnApplicationAssembly(assembly))
        {
            return null;
        }

        return assembly;
    }

    // GH-3521: the assembly this host's *own* registration call stack resolves to, captured in the
    // constructor while the caller's frame is still present (determineCallingAssembly is meaningless from
    // the lazy ReadJasperFxOptions path). Compared later against the assembly actually adopted for handler
    // discovery — which, for an implicit host, is the process-pinned jasperfx.ApplicationAssembly — so a
    // first-host-wins mismatch in a multi-host test process becomes a loud warning instead of a silent
    // "No routes can be determined". Null when a caller assembly could not be resolved.
    internal Assembly? RegistrationCallingAssembly { get; private set; }

    internal void CaptureRegistrationCallingAssembly()
    {
        RegistrationCallingAssembly = determineCallingAssembly();
    }

    /// <summary>
    /// GH-3778. Resolves the calling assembly from an entry point, BEFORE any WolverineOptions
    /// exists.
    ///
    /// <para>IHostBuilder.UseWolverine() defers its real work into a ConfigureServices callback that
    /// does not run until Build(). By then the registering caller's frame is gone, so deriving it
    /// inside the constructor learns who called <b>Build</b>, not who called <b>UseWolverine</b> —
    /// and in a harness whose hosts are built by a shared helper in another assembly, which is most
    /// of them, those are different assemblies. Capturing at the entry point is the only place the
    /// answer is still on the stack.</para>
    /// </summary>
    internal static Assembly? CaptureCallingAssemblyForRegistration() => determineCallingAssembly();

    /// <summary>
    /// Applies an assembly captured at the entry point by
    /// <see cref="CaptureCallingAssemblyForRegistration"/>. A null is ignored rather than overwriting
    /// a value the constructor resolved: an entry point that could not identify its caller has
    /// nothing better to offer than what the constructor already found.
    /// </summary>
    internal void UseRegistrationCallingAssembly(Assembly? assembly)
    {
        if (assembly != null)
        {
            RegistrationCallingAssembly = assembly;
        }
    }

    // GH-3521: record a warning (buffered until a logger exists at runtime startup) when the application
    // assembly adopted for handler discovery differs from where this host was registered. Only meaningful
    // for an implicit host (the user set neither ApplicationAssembly nor an assemblyName) — an explicit
    // choice is always honored silently.
    internal void CheckForDivergentApplicationAssembly(Assembly adopted)
    {
        var registered = RegistrationCallingAssembly;
        if (registered == null)
        {
            return;
        }

        if (string.Equals(registered.GetName().Name, adopted.GetName().Name, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        ApplicationAssemblyReuseWarning =
            $"Wolverine adopted application assembly '{adopted.GetName().Name}' for handler discovery, but this host was registered from '{registered.GetName().Name}'. " +
            $"The application assembly is a process-wide value pinned by whichever host started FIRST in this process (GH-3521), so handler discovery will NOT scan '{registered.GetName().Name}'. " +
            $"This typically only bites a test harness that stands up multiple Wolverine hosts across different assemblies. If handlers defined in '{registered.GetName().Name}' appear to be missing " +
            $"(e.g. \"No routes can be determined\"), set opts.ApplicationAssembly = typeof(SomeHandler).Assembly or opts.Discovery.IncludeAssembly(...) explicitly on this host.";
    }

    // GH-3576: Wolverine keeps its own detection rather than consolidating onto JasperFx's
    // JasperFxOptions.ApplicationAssemblyReuseWarning. JasperFx's captures the registering assembly inside
    // AddJasperFx, which IHostBuilder.UseWolverine() reaches only during Build() -- so a host registered in one
    // assembly and built by a helper in another gets a false positive there, where Wolverine's entry-point
    // capture (GH-3778) gets it right. JasperFx has no public way to accept the pre-captured assembly yet
    // (jasperfx#1179). Revisit consolidation once it does.
    //
    // Until then, exactly one warning per host: Wolverine's. Marten, Polecat and Fisher log JasperFx's copy from
    // their store activators, so in a Wolverine host it is cleared here before any store reads it. The setter is
    // internal to JasperFx; no public alternative exists. If it ever disappears, this degrades to the old double
    // warning rather than failing startup, and claiming_the_application_assembly_reuse_warning fails loudly.
    private static readonly MethodInfo? _jasperFxReuseWarningSetter = typeof(JasperFxOptions)
        .GetProperty(nameof(JasperFxOptions.ApplicationAssemblyReuseWarning), BindingFlags.Instance | BindingFlags.Public)
        ?.GetSetMethod(nonPublic: true);

    internal static bool CanClaimApplicationAssemblyReuseWarning => _jasperFxReuseWarningSetter != null;

    // Runs as a PostConfigure<JasperFxOptions>, after the user's configure callback and before
    // ReadJasperFxOptions, so a non-null _applicationAssembly here is an explicit choice.
    [DynamicDependency("set_" + nameof(JasperFxOptions.ApplicationAssemblyReuseWarning), typeof(JasperFxOptions))]
    internal void ClaimApplicationAssemblyReuseWarning(JasperFxOptions jasperfx)
    {
        if (jasperfx.ApplicationAssemblyReuseWarning == null) return;

        // An explicit Wolverine ApplicationAssembly is honored silently, but the stores still adopt JasperFx's
        // process pin. If the two differ, JasperFx's warning is the only one that speaks for the stores, so keep it.
        if (_applicationAssembly != null && _applicationAssembly != jasperfx.ApplicationAssembly) return;

        _jasperFxReuseWarningSetter?.Invoke(jasperfx, [null]);
    }

    internal void IncludeExtensionAssemblies(Assembly[] assemblies)
    {
        foreach (var assembly in assemblies) HandlerGraph.Discovery.IncludeAssembly(assembly);
    }
}