using Shouldly;
using Xunit;

namespace BuildTests;

// tests.yml's matrix: a line is one job, either a single target or a group of small targets that share a job, and a
// pull request runs only the members of a group its change reaches (build/TestsMatrixJobs.cs).
public class tests_matrix_jobs
{
    private const string Matrix = """
        # a comment
        CIMarten

        CISmallSuites: CIAmazonS3 CIAzureBlobStorage CIGrpc
          CIRedis
        """;

    [Fact]
    public void a_line_is_a_target_or_a_group_of_targets()
    {
        var jobs = TestsMatrixJob.Parse(Matrix);

        jobs.Select(x => x.Name).ShouldBe(["CIMarten", "CISmallSuites", "CIRedis"]);
        jobs[0].Targets.ShouldBe(["CIMarten"]);
        jobs[1].Targets.ShouldBe(["CIAmazonS3", "CIAzureBlobStorage", "CIGrpc"]);
        jobs[2].Targets.ShouldBe(["CIRedis"]);
    }

    [Fact]
    public void a_change_that_reaches_one_member_of_a_group_runs_the_group_with_that_member_alone()
    {
        var selected = TestsMatrixJob.Select(TestsMatrixJob.Parse(Matrix), target => target == "CIAmazonS3");

        selected.Length.ShouldBe(1);
        selected[0].Name.ShouldBe("CISmallSuites");
        selected[0].Targets.ShouldBe(["CIAmazonS3"]);
    }

    [Fact]
    public void a_job_none_of_whose_targets_is_reached_does_not_run()
    {
        TestsMatrixJob.Select(TestsMatrixJob.Parse(Matrix), target => target == "CIMarten")
            .Select(x => x.Name).ShouldBe(["CIMarten"]);

        TestsMatrixJob.Select(TestsMatrixJob.Parse(Matrix), _ => false).ShouldBeEmpty();
    }

    [Fact]
    public void every_target_runs_when_everything_is_selected()
    {
        var jobs = TestsMatrixJob.Parse(Matrix);

        TestsMatrixJob.Select(jobs, _ => true).Select(x => $"{x.Name}: {string.Join(" ", x.Targets)}")
            .ShouldBe(jobs.Select(x => $"{x.Name}: {string.Join(" ", x.Targets)}"));
    }

    [Fact]
    public void the_matrix_entry_carries_the_job_name_and_its_targets_as_build_arguments()
    {
        var entry = (IDictionary<string, string>)new TestsMatrixJob("CISmallSuites", ["CIAmazonS3", "CIGrpc"]).ToMatrixEntry();

        entry["name"].ShouldBe("CISmallSuites");
        entry["targets"].ShouldBe("CIAmazonS3 CIGrpc");
    }

    [Fact]
    public void a_target_in_two_jobs_is_refused()
    {
        Should.Throw<InvalidOperationException>(() => TestsMatrixJob.Parse("CIGrpc\nCISmallSuites: CIAmazonS3 CIGrpc"))
            .Message.ShouldContain("CIGrpc");
    }

    [Fact]
    public void a_group_with_no_targets_is_refused()
    {
        Should.Throw<InvalidOperationException>(() => TestsMatrixJob.Parse("CISmallSuites:"));
    }

    [Fact]
    public void the_workflow_matrix_still_runs_every_target_it_ran_before_the_small_suites_were_grouped()
    {
        var jobs = TestsMatrixJob.Parse(workflowMatrix());
        var targets = jobs.SelectMany(x => x.Targets).ToArray();

        targets.ShouldBeUnique();
        foreach (var target in new[] { "CIAmazonS3", "CIAzureBlobStorage", "CIClaimCheck", "CIExtensions", "CIGrpc", "CIOtel" })
        {
            targets.ShouldContain(target);
        }

        jobs.Single(x => x.Name == "CISmallSuites").Targets.Length.ShouldBe(6);
    }

    /// <summary>The TESTS_MATRIX block of .github/workflows/tests.yml, as the plan step hands it to the build.</summary>
    private static string workflowMatrix()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "wolverine.slnx"))) directory = directory.Parent;
        directory.ShouldNotBeNull("could not find the repository root above the test host");

        var lines = File.ReadAllLines(Path.Combine(directory!.FullName, ".github", "workflows", "tests.yml"));
        var start = Array.FindIndex(lines, x => x.Trim() == "TESTS_MATRIX: |");
        start.ShouldBeGreaterThan(0);

        var indent = lines[start + 1].Length - lines[start + 1].TrimStart().Length;
        return string.Join('\n', lines.Skip(start + 1)
            .TakeWhile(x => x.Trim().Length == 0 || x.Length - x.TrimStart().Length >= indent));
    }
}
