using System.Globalization;
using System.Reflection;
using Shouldly;
using Wolverine;
using Xunit;

namespace CoreTests.Configuration;

// GH-6459. Under Native AOT with InvariantGlobalization the loaded assemblies include satellite resource assemblies
// (SqlClient's "cs", ...), and building their AssemblyName throws CultureNotFoundException. The GH-5523 test runner
// check read every name, so such an application crashed at startup.
public class test_runner_check_skips_satellite_assemblies_6459
{
    [Fact]
    public void an_assembly_whose_name_cannot_be_read_is_skipped()
    {
        WolverineOptions.IsTestFrameworkLoaded([new SatelliteAssembly(), typeof(WolverineOptions).Assembly])
            .ShouldBeFalse();
    }

    [Fact]
    public void a_test_framework_after_it_is_still_found()
    {
        WolverineOptions.IsTestFrameworkLoaded([new SatelliteAssembly(), typeof(FactAttribute).Assembly])
            .ShouldBeTrue();
    }

    // What a satellite assembly looks like to GetName() in globalization-invariant mode
    private class SatelliteAssembly : Assembly
    {
        public override AssemblyName GetName() =>
            throw new CultureNotFoundException("name", "cs",
                "Only the invariant culture is supported in globalization-invariant mode.");
    }
}
