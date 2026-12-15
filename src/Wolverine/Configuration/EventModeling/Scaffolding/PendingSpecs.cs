using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Microsoft.Extensions.DependencyInjection;

namespace Wolverine.Configuration.EventModeling.Scaffolding;

/// <summary>
///     GH-6009. Writes the pending specification skeletons <c>wolverine scaffold --pending-specs</c> asks for: one
///     pending success specification per declared-only slice, and one pending refusal specification per reason the
///     slice declares with <c>Refuses("...")</c>.
/// </summary>
/// <remarks>
///     <para>
///         <b>Core Wolverine has no implementation.</b> The specifications are WolverineFx.Bobcat text, written by the
///         same writer <c>write-specs</c> uses, and that writer lives in <c>WolverineFx.Bobcat.EventModel</c>, which
///         references Wolverine and not the other way round. That package names its implementation with
///         <see cref="PendingSpecScaffolderAttribute" />; an application can also register one in its container,
///         which wins.
///     </para>
///     <para>
///         <b>The implementation writes its own files</b>, unless <see cref="PendingSpecRequest.DryRun" /> is set,
///         because a spec project has files that are merged into rather than created. What it returns is reported
///         like everything else the scaffold did: every file in the plan's <c>files</c>, every notice with a stable
///         code.
///     </para>
/// </remarks>
public interface IPendingSpecScaffolder
{
    PendingSpecResult Scaffold(PendingSpecRequest request);
}

/// <summary>What <see cref="IPendingSpecScaffolder" /> is asked to write, and everything it may read to do it (GH-6009).</summary>
public sealed class PendingSpecRequest
{
    /// <summary>The Event Model being scaffolded: the declared model and the derived chains, assembled.</summary>
    public required EventModelDescriptor Model { get; init; }

    /// <summary>What the scaffold planned for the same model, so a specification names only types that exist or are about to.</summary>
    public required ScaffoldPlan Plan { get; init; }

    /// <summary>The application's root namespace, as the skeletons are written in (<c>--namespace</c>).</summary>
    public required string RootNamespace { get; init; }

    /// <summary>The directory the skeletons are written under (<c>--output</c>), as a full path.</summary>
    public required string OutputDirectory { get; init; }

    /// <summary><c>--specs-out</c>: the spec project's directory, or null for the default beside <see cref="OutputDirectory" />.</summary>
    public string? SpecsDirectory { get; init; }

    /// <summary><c>--specs-namespace</c>: the spec project's root namespace, or null for <c>{RootNamespace}.Specs</c>.</summary>
    public string? SpecsNamespace { get; init; }

    /// <summary>The CLR type behind a descriptor, when it exists, exactly as the scaffold resolves it.</summary>
    public Func<TypeDescriptor, Type?> ResolveType { get; init; } = _ => null;

    /// <summary>Whether the application maps Wolverine.Http endpoints, so an HTTP-triggered slice got an endpoint.</summary>
    public bool WolverineHttp { get; init; } = true;

    /// <summary>
    ///     The application's event store -- <c>marten</c>, <c>polecat</c> or <c>fisher</c> -- or null when it is none of them. GH-6605:
    ///     <c>wolverine</c> when Wolverine runs the store's projections as agents
    ///     (<c>UseWolverineManagedEventSubscriptionDistribution</c>), so the test host names no store-side daemon.
    /// </summary>
    public string? Store { get; init; }

    /// <summary>
    ///     GH-6531. How the application's event store keys its streams, as the scaffold read it
    ///     (<see cref="SliceScaffoldOptions.StreamIdentity" />), so a specification arranges a stream the way its handler
    ///     starts it. Null when the store is not known.
    /// </summary>
    public JasperFx.Events.StreamIdentity? StreamIdentity { get; init; }

    /// <summary>
    ///     GH-6621 (GH-6610). The external transports the host listens to or publishes on -- Kafka, RabbitMQ, ... -- by
    ///     name; empty when it has none. The spec project's test host stubs them out, and says when to stop.
    /// </summary>
    public IReadOnlyList<string> ExternalTransports { get; init; } = Array.Empty<string>();

    /// <summary><c>--dry-run</c>: report what would be written and write nothing.</summary>
    public bool DryRun { get; init; }
}

/// <summary>What <see cref="IPendingSpecScaffolder" /> wrote, or under a dry run would write (GH-6009).</summary>
/// <param name="Files">Every file written or merged into, its path relative to the scaffold's output directory.</param>
/// <param name="Notices">One notice per skeleton, per spec project file, and per slice that got nothing with the reason.</param>
public sealed record PendingSpecResult(IReadOnlyList<ScaffoldFile> Files, IReadOnlyList<ScaffoldNotice> Notices);

/// <summary>
///     GH-6009. Names the <see cref="IPendingSpecScaffolder" /> an assembly brings, so <c>wolverine scaffold</c> finds it
///     without the application registering anything: <c>[assembly: PendingSpecScaffolder(typeof(...))]</c>.
/// </summary>
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class PendingSpecScaffolderAttribute : Attribute
{
    public PendingSpecScaffolderAttribute(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] Type scaffolderType)
    {
        ScaffolderType = scaffolderType;
    }

    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)]
    public Type ScaffolderType { get; }
}

internal static class PendingSpecScaffolders
{
    /// <summary>The package that brings the implementation, by its assembly name.</summary>
    public const string BobcatEventModelAssembly = "Wolverine.Bobcat.EventModel";

    /// <summary>The package that brings the implementation, by its NuGet id.</summary>
    public const string BobcatEventModelPackage = "WolverineFx.Bobcat.EventModel";

    /// <summary>
    ///     The application's own registration, else the one an assembly names with <see cref="PendingSpecScaffolderAttribute" />.
    ///     Null when neither is there, which is an application that does not reference WolverineFx.Bobcat.EventModel.
    /// </summary>
    public static IPendingSpecScaffolder? Find(IServiceProvider services)
    {
        if (services.GetService<IPendingSpecScaffolder>() is { } registered) return registered;

        // The command line has already loaded every extension assembly to find its commands. Loading the package by
        // name covers a host that was handed its commands some other way.
        try
        {
            Assembly.Load(new AssemblyName(BobcatEventModelAssembly));
        }
        catch (Exception)
        {
            // not referenced: nothing to find
        }

        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (assembly.IsDynamic) continue;

            PendingSpecScaffolderAttribute? attribute;
            try
            {
                attribute = assembly.GetCustomAttribute<PendingSpecScaffolderAttribute>();
            }
            catch (Exception)
            {
                continue;
            }

            if (attribute is not null && Activator.CreateInstance(attribute.ScaffolderType) is IPendingSpecScaffolder found)
            {
                return found;
            }
        }

        return null;
    }
}
