using System.Diagnostics;
using Shouldly;
using Xunit;
namespace Wolverine.EfCore.FSharpTests;

/// <summary>
///     The EF Core acceptance gate (issue GH-2969): regenerates the fixture's <c>Generated.fs</c> from
///     the sample's EF Core handler chain, then shells <c>dotnet build</c> on the checked-in F# fixture
///     and asserts a clean build. Mirrors the Core/Http surface gates.
/// </summary>
[Collection("EfCoreFSharp")]
public class EfCoreFSharpCompileGate
{
    private readonly ITestOutputHelper _output;

    public EfCoreFSharpCompileGate(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public async Task generated_fsharp_compiles_via_dotnet_build()
    {
        var code = EfCoreFSharpCodegenSample.GenerateCode();
        var generatedFile = EfCoreFSharpCodegenSample.DefaultGeneratedFilePath();
        File.WriteAllText(generatedFile, code);

        // GH-6753: the tenanted transaction frames, rendered from a second host into their own file
        var tenanted = EfCoreFSharpCodegenSample.GenerateTenantedCode();
        File.WriteAllText(EfCoreFSharpCodegenSample.TenantedGeneratedFilePath(), tenanted);
        _output.WriteLine(tenanted);

        File.Exists(generatedFile).ShouldBeTrue();
        _output.WriteLine(code);

        var fixtureProject = EfCoreFSharpCodegenSample.FixtureProjectPath();
        var (exitCode, output) = await RunDotnetAsync($"build \"{fixtureProject}\" -c Debug --nologo");

        // Retry once on the transient FS0193 internal-compiler crash or a concurrent-build file lock.
        if (exitCode != 0 && (output.Contains("FS0193") || output.Contains("internal error")
                                                        || output.Contains("being used by another process")
                                                        || output.Contains("MSB3883")))
        {
            (exitCode, output) = await RunDotnetAsync($"build \"{fixtureProject}\" -c Debug --nologo");
        }

        _output.WriteLine(output);
        exitCode.ShouldBe(0);
    }

    private static async Task<(int ExitCode, string Output)> RunDotnetAsync(string arguments)
    {
        var info = new ProcessStartInfo("dotnet", arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        info.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        info.Environment["MSBUILDDISABLENODEREUSE"] = "1";

        using var process = Process.Start(info)!;
        var stdout = await process.StandardOutput.ReadToEndAsync();
        var stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();

        return (process.ExitCode, stdout + stderr);
    }
}
