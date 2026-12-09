using BorgMate.Infrastructure.Borg;

namespace BorgMate.Tests.Infrastructure;

/// <summary>Runs real processes through a local bash.</summary>
public class ProcessRunnerTests
{
    private const int FailedStartExitCode = -1;

    private static string RequireBash()
    {
        BashHarness.RequireBash();
        var bash = BashHarness.FindOnPath("bash");
        Assert.NotNull(bash);
        return bash;
    }

    [SkippableFact]
    public async Task RunAsync_ReturnsExitCodeAndBothStreams()
    {
        var bash = RequireBash();

        var result = await ProcessRunner.RunAsync(bash, ["-c", "printf out; printf err >&2; exit 3"]);

        Assert.Equal(3, result.ExitCode);
        Assert.Equal("out", result.StandardOutput);
        Assert.Equal("err", result.StandardError);
        Assert.False(result.WasCancelled);
    }

    [SkippableFact]
    public async Task RunAsync_Argument_ReachesTheProgramAsOneVerbatimElement()
    {
        var bash = RequireBash();
        const string argument = "two words $(touch marker) 'quoted'";

        var result = await ProcessRunner.RunAsync(bash, ["-c", "printf %s \"$1\"", "bash", argument]);

        Assert.Equal(argument, result.StandardOutput);
    }

    [SkippableFact]
    public async Task RunAsync_EnvironmentVariable_ReachesTheProcess()
    {
        var bash = RequireBash();
        var environment = new Dictionary<string, string> { ["BORGMATE_TEST_VALUE"] = "from test" };

        var result = await ProcessRunner.RunAsync(
            bash, ["-c", "printf %s \"$BORGMATE_TEST_VALUE\""], environment: environment);

        Assert.Equal("from test", result.StandardOutput);
    }

    [SkippableFact]
    public async Task RunAsync_StderrCallback_ReceivesLinesSplitOnCarriageReturnAndLineFeed()
    {
        var bash = RequireBash();
        var lines = new List<string>();

        var result = await ProcessRunner.RunAsync(
            bash, ["-c", "printf 'first\\rsecond\\nthird' >&2"], null, null, lines.Add);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["first", "second", "third"], lines);
    }

    [SkippableFact]
    public async Task RunAsync_StdoutCallback_ReceivesEachLine()
    {
        var bash = RequireBash();
        var lines = new List<string>();

        await ProcessRunner.RunAsync(
            bash, ["-c", "printf 'first\\nsecond\\n'"], null, null, null, onStdoutLine: lines.Add);

        Assert.Equal(["first", "second"], lines);
    }

    [SkippableFact]
    public async Task RunAsync_WorkingDirectory_IsTheCurrentDirectoryOfTheProcess()
    {
        var bash = RequireBash();
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            File.WriteAllText(Path.Combine(directory.FullName, "marker.txt"), "");

            var result = await ProcessRunner.RunAsync(
                bash, ["-c", "test -f marker.txt"], null, directory.FullName, null);

            Assert.Equal(0, result.ExitCode);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [SkippableFact]
    public async Task RunAsync_Cancellation_KillsTheProcessAndReportsCancelled()
    {
        var bash = RequireBash();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        var result = await ProcessRunner.RunAsync(bash, ["-c", "sleep 60"], cancellation.Token);

        Assert.True(result.WasCancelled);
    }

    [Fact]
    public async Task RunAsync_MissingProgram_ReturnsFailedStart()
    {
        var result = await ProcessRunner.RunAsync("borgmate-test-missing-program", []);

        Assert.Equal(FailedStartExitCode, result.ExitCode);
        Assert.False(result.WasCancelled);
    }

    [SkippableFact]
    public async Task RunAsync_MissingWorkingDirectory_NamesTheDirectoryAndLeavesTheProgramOut()
    {
        var bash = RequireBash();
        var missingDirectory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());

        var result = await ProcessRunner.RunAsync(bash, ["-c", "true"], null, missingDirectory, null);

        Assert.Equal(FailedStartExitCode, result.ExitCode);
        Assert.Contains(missingDirectory, result.StandardError);
        Assert.DoesNotContain(bash, result.StandardError);
    }
}
