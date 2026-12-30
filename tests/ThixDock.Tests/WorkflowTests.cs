using System.Text.RegularExpressions;

namespace ThixDock.Tests;

/// <summary>
/// Who may write in the workflow that builds and publishes ThixDock: installed versions take their update from its releases without asking, so no step that runs a
/// package, a build target or a test may hold a token that replaces them. And how long its tests may take.
/// </summary>
public sealed class WorkflowTests
{
    private static readonly string Workflow = Read();

    /// <summary>What stands above the jobs holds for all of them.</summary>
    private static readonly string Top = Workflow[..Workflow.IndexOf("\njobs:\n", StringComparison.Ordinal)];

    [Fact]
    public void Only_the_job_that_publishes_may_write()
    {
        Assert.Matches(@"\npermissions:\n(  #[^\n]*\n)*  contents: read\b", Top);
        Assert.DoesNotMatch(@"_TOKEN:|secrets\.|github\.token", Top);
        var publish = Workflow.IndexOf("\n  publish:\n", StringComparison.Ordinal);
        var write = Assert.Single(Regex.Matches(Workflow, @":\s*write\b"));
        Assert.True(publish > 0 && write.Index > publish, "a job that builds may write");
        Assert.DoesNotContain("dotnet ", Workflow[publish..]); // it runs no code of the solution
    }

    [Fact]
    public void No_checkout_leaves_the_token_behind()
    {
        var checkouts = Regex.Split(Workflow, @"\n      - ").Where(step => step.StartsWith("uses: actions/checkout@", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(checkouts);
        Assert.All(checkouts, step => Assert.Contains("persist-credentials: false", step));
    }

    /// <summary>A UI test that hung kept the Windows job for 24 minutes, until a person cancelled it (GitHub itself ends a job only after six hours).</summary>
    [Fact]
    public void Every_test_run_has_a_time_limit()
    {
        var steps = Regex.Split(Workflow, @"\n      - ").Where(step => step.Contains("dotnet test ", StringComparison.Ordinal)).ToList();
        Assert.Equal(3, steps.Count); // Windows, macOS, Linux
        Assert.All(steps, step =>
        {
            Assert.Matches(@"\n        timeout-minutes: [1-9]\d?\n", step); // the step
            Assert.Matches(@"dotnet test [^\n]* --blame-hang-timeout [1-9]m\b", step); // a single test: it is named, and the step ends before its own limit
        });
    }

    /// <summary>The file in the repository above the test run, with LF line ends whatever git made of them.</summary>
    private static string Read()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            if (File.Exists(Path.Combine(folder.FullName, "ThixDock.slnx")))
            {
                return File.ReadAllText(Path.Combine(folder.FullName, ".github", "workflows", "desktop.yml")).Replace("\r\n", "\n", StringComparison.Ordinal);
            }
        }

        throw new DirectoryNotFoundException("ThixDock.slnx was not found above " + AppContext.BaseDirectory);
    }
}
