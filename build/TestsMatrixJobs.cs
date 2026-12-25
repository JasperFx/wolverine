using System;
using System.Collections.Generic;
using System.Linq;

// The jobs of tests.yml's test matrix, read from the TESTS_MATRIX block of its plan step (build/TestsMatrixPlan.cs).
//
// A line is one job: either a single build target, which names its own job ("CIMarten"), or a group, which runs
// several small targets one after another in one job ("CISmallSuites: CIAmazonS3 CIGrpc ..."). A group exists because
// each of its targets spent most of its own job building: of a ~2.5 minute job, ~25s went to setting up and compiling
// the build, ~60-100s to building Wolverine and the test project, and 15-40s to the tests. In one job the build is
// paid once.
//
// A group keeps the pull request selection of its members: a change that reaches only CIAmazonS3 runs the group's job
// with CIAmazonS3 alone. The job's name stays the group's, so a check keeps the same name from run to run.
//
// This file has no Nuke in it, so src/Testing/BuildTests can test it.

/// <summary>One job of the matrix: the name it reports as, and the build targets it runs in order.</summary>
sealed record TestsMatrixJob(string Name, string[] Targets)
{
    /// <summary>
    /// Reads the TESTS_MATRIX block: one job per line, "Target" or "Group: TargetA TargetB". Blank lines and lines
    /// starting with # are skipped. A target may appear in only one job.
    /// </summary>
    public static TestsMatrixJob[] Parse(string matrix)
    {
        var jobs = new List<TestsMatrixJob>();

        foreach (var raw in (matrix ?? "").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;

            var colon = line.IndexOf(':');
            var job = colon < 0
                ? new TestsMatrixJob(line, [line])
                : new TestsMatrixJob(
                    line[..colon].Trim(),
                    line[(colon + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

            if (job.Name.Length == 0 || job.Name.Contains(' '))
                throw new InvalidOperationException($"TESTS_MATRIX line \"{line}\" does not name a job.");
            if (job.Targets.Length == 0)
                throw new InvalidOperationException($"TESTS_MATRIX group {job.Name} lists no target.");

            jobs.Add(job);
        }

        var duplicateJobs = jobs.GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1)
            .Select(g => g.Key).ToArray();
        if (duplicateJobs.Length > 0)
            throw new InvalidOperationException($"TESTS_MATRIX names these jobs more than once: {string.Join(", ", duplicateJobs)}");

        var duplicateTargets = jobs.SelectMany(x => x.Targets).GroupBy(x => x, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1).Select(g => g.Key).ToArray();
        if (duplicateTargets.Length > 0)
            throw new InvalidOperationException(
                $"TESTS_MATRIX runs these targets in more than one job: {string.Join(", ", duplicateTargets)}");

        return jobs.ToArray();
    }

    /// <summary>
    /// The jobs that run when only the targets <paramref name="runs"/> accepts are needed: a single-target job when
    /// its target runs, a group with just its members that run, and nothing for a job none of whose targets run.
    /// </summary>
    public static TestsMatrixJob[] Select(IEnumerable<TestsMatrixJob> jobs, Func<string, bool> runs)
        => jobs
            .Select(job => job with { Targets = job.Targets.Where(runs).ToArray() })
            .Where(job => job.Targets.Length > 0)
            .ToArray();

    /// <summary>What the workflow's matrix reads: the job's name, and its targets as build.sh arguments.</summary>
    public object ToMatrixEntry() => new Dictionary<string, string>
    {
        ["name"] = Name,
        ["targets"] = string.Join(' ', Targets)
    };
}
