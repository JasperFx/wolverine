using System.Diagnostics;
using System.Runtime.CompilerServices;
using Shouldly;
using Xunit;

namespace Wolverine.Core.FSharpTests;

/// <summary>Builds the checked-in F# fixture project with the F# just generated into it</summary>
internal static class FixtureBuild
{
    public static string PathTo(string fileName, [CallerFilePath] string thisFile = "")
    {
        var testProjectDir = Path.GetDirectoryName(thisFile)!;
        var srcTestingDir = Path.GetDirectoryName(testProjectDir)!;
        return Path.Combine(srcTestingDir, "Wolverine.Core.FSharpFixture", fileName);
    }

    public static async Task ShouldBuildAsync(ITestOutputHelper log)
    {
        var project = PathTo("Wolverine.Core.FSharpFixture.fsproj");
        var (exitCode, output) = await runDotnetAsync($"build \"{project}\" -c Debug --nologo");
        if (exitCode != 0 && (output.Contains("FS0193") || output.Contains("internal error")
                                                        || output.Contains("being used by another process")
                                                        || output.Contains("MSB3883")))
        {
            (exitCode, output) = await runDotnetAsync($"build \"{project}\" -c Debug --nologo");
        }

        log.WriteLine(output);
        exitCode.ShouldBe(0);
    }

    private static async Task<(int ExitCode, string Output)> runDotnetAsync(string arguments)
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
