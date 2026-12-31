using System.Reflection;
using System.Reflection.Emit;
using FluentResults;
using JasperFx;
using Shouldly;
using Wolverine;
using Xunit;

namespace CoreTests.Configuration;

/// <summary>
/// GH-3778. The stack walk that picks an application assembly — and feeds the divergence warning —
/// knew about System*/Microsoft*/test runners and nothing else, so it happily adopted assemblies that
/// cannot be an application. Measured on a fully green CoreTests run, 41 of 46 warnings named a
/// runtime-compiled assembly (Roslyn's random "ofqrxydn.tlz" names, i.e. Wolverine's own generated
/// code) and 5 named JasperFx. After this predicate: 46 warnings became 1, and that 1 is real.
/// </summary>
public class never_an_application_assembly
{
    [Fact]
    public void a_dynamic_assembly_is_never_the_application()
    {
        var dynamic = AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName("some_dynamic_assembly"), AssemblyBuilderAccess.Run);

        WolverineOptions.IsNeverAnApplicationAssembly(dynamic).ShouldBeTrue();
    }

    [Fact]
    public void jasperfx_itself_is_never_the_application()
    {
        // JasperFx carries no ignore marker of its own -- core Wolverine excludes itself with
        // [assembly: WolverineIgnore], JasperFx has nothing equivalent -- so it has to be named.
        WolverineOptions.IsNeverAnApplicationAssembly(typeof(JasperFxOptions).Assembly).ShouldBeTrue();
    }

    [Fact]
    public void a_normal_assembly_on_disk_still_qualifies()
    {
        // The guard rail: this must stay narrow, or the walk skips the real application and falls
        // back to the entry assembly.
        WolverineOptions.IsNeverAnApplicationAssembly(GetType().Assembly).ShouldBeFalse();
        WolverineOptions.IsNeverAnApplicationAssembly(typeof(Module1.IModuleService).Assembly).ShouldBeFalse();
    }

    [Fact]
    public void a_library_that_references_no_wolverine_assembly_is_never_the_application()
    {
        // GH-7128: Npgsql was taken for the application. FluentResults stands in for any driver or client
        // library that knows nothing of Wolverine.
        WolverineOptions.ReferencesNoWolverineAssembly(typeof(Result).Assembly).ShouldBeTrue();
    }

    [Fact]
    public void an_assembly_that_references_wolverine_still_qualifies()
    {
        WolverineOptions.ReferencesNoWolverineAssembly(GetType().Assembly).ShouldBeFalse();
        WolverineOptions.ReferencesNoWolverineAssembly(typeof(Module1.IModuleService).Assembly).ShouldBeFalse();
    }

    [Fact]
    public void the_stack_walk_passes_over_a_library_that_runs_the_registration()
    {
        // GH-7128: the registration ran inside a continuation of a library, so the first frame outside Wolverine
        // belonged to the library. Result.Try invokes the Wolverine method directly, the way Npgsql's
        // continuation did, so the frame right after Wolverine's is FluentResults'.
        var result = Result.Try(WolverineOptions.CaptureCallingAssemblyForRegistration);

        result.IsSuccess.ShouldBeTrue();
        result.Value.ShouldNotBe(typeof(Result).Assembly);
    }
}
