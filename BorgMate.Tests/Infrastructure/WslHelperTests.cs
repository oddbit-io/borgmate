using BorgMate.Infrastructure.Borg;
using Microsoft.Extensions.Logging;
using NSubstitute;
using SshRepositoryTransport = BorgMate.Infrastructure.Platform.SshRepositoryTransport;
using WslHelper = BorgMate.Infrastructure.Platform.WslHelper;

namespace BorgMate.Tests.Infrastructure;

public class WslHelperTests
{
    [SkippableFact]
    public async Task KillJob_StopsOnlyProcessesOfThatJob()
    {
        BashHarness.RequireBash();
        var killScript = WslHelper.BuildKillJobArguments("cancelled")[3];
        const string script =
            "BORGMATE_JOB_ID=cancelled sleep 30 & cancelled=$!; " +
            "BORGMATE_JOB_ID=other sleep 30 & other=$!; " +
            "sleep 1; bash -c \"$1\" bash BORGMATE_JOB_ID cancelled; sleep 1; " +
            "kill -0 \"$cancelled\" 2>/dev/null && echo cancelled-alive; " +
            "kill -0 \"$other\" 2>/dev/null && echo other-alive; " +
            "kill \"$other\" \"$cancelled\" 2>/dev/null; true";

        var result = await BashHarness.RunWslArgumentsAsync(["--exec", "bash", "-c", script, "bash", killScript]);

        Assert.DoesNotContain("cancelled-alive", result.Stdout);
        Assert.Contains("other-alive", result.Stdout);
    }

    [Fact]
    public async Task IsAvailableAsync_AwaitsProbeWithoutBlockingAndCachesResult()
    {
        var probe = new ControllableWslAvailabilityProbe();
        var helper = new WslHelper(Substitute.For<ILogger<WslHelper>>(), probe, true);

        var availabilityTask = helper.IsAvailableAsync();

        Assert.False(availabilityTask.IsCompleted);
        Assert.False(helper.IsAvailable);

        probe.Complete(true);

        Assert.True(await availabilityTask);
        Assert.True(helper.IsAvailable);
        Assert.True(await helper.IsAvailableAsync());
        Assert.Equal(1, probe.Calls);
    }

    [Fact]
    public async Task IsAvailableAsync_NotRequired_DoesNotCallProbe()
    {
        var probe = new ControllableWslAvailabilityProbe();
        var helper = new WslHelper(Substitute.For<ILogger<WslHelper>>(), probe, false);

        Assert.False(await helper.IsAvailableAsync());
        Assert.Equal(0, probe.Calls);
    }

    [Theory]
    [InlineData(@"C:\Users\foo\Documents", "/mnt/c/Users/foo/Documents")]
    [InlineData(@"D:\backup\repo", "/mnt/d/backup/repo")]
    [InlineData(@"C:/Users/foo", "/mnt/c/Users/foo")]
    [InlineData(@"c:\data", "/mnt/c/data")]
    [InlineData(@"C:\Users\foo\mail@example.com", "/mnt/c/Users/foo/mail@example.com")]
    public void ToWslPath_ConvertsDriveLetter(string input, string expected)
    {
        Assert.Equal(expected, WslHelper.ToWslPath(input));
    }

    [Theory]
    [InlineData("/home/user/backup")]
    [InlineData("/mnt/c/Users")]
    public void ToWslPath_UnixPath_Unchanged(string input)
    {
        Assert.Equal(input, WslHelper.ToWslPath(input));
    }

    [Theory]
    [InlineData("user@host:/data/borg")]
    [InlineData("root@10.0.0.1:/backup")]
    public void ToWslPath_SshPath_Unchanged(string input)
    {
        Assert.Equal(input, WslHelper.ToWslPath(input));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(null)]
    public void ToWslPath_EmptyOrNull_ReturnsAsIs(string? input)
    {
        Assert.Equal(input, WslHelper.ToWslPath(input!));
    }

    [Theory]
    [InlineData("relative/path", "relative/path")]
    [InlineData(@"relative\path", "relative/path")]
    public void ToWslPath_RelativePath_ConvertsBackslashes(string input, string expected)
    {
        Assert.Equal(expected, WslHelper.ToWslPath(input));
    }

    [Fact]
    public void ShellEscape_BasicString()
    {
        Assert.Equal("$'hello'", WslHelper.ShellEscapePublic("hello"));
    }

    [Fact]
    public void ShellEscape_SingleQuotes()
    {
        Assert.Equal("$'it\\'s'", WslHelper.ShellEscapePublic("it's"));
    }

    [Fact]
    public void ShellEscape_Backslashes()
    {
        Assert.Equal("$'C:\\\\Users'", WslHelper.ShellEscapePublic("C:\\Users"));
    }

    [Fact]
    public void ShellEscape_Newlines()
    {
        Assert.Equal("$'line1\\nline2'", WslHelper.ShellEscapePublic("line1\nline2"));
    }

    [Fact]
    public void WrapCommand_ProducesCorrectStructure()
    {
        var arguments = WslHelper.WrapCommand("borg", ["create", "/repo::archive", "/data"]);

        Assert.Equal(
            ["--exec", "bash", "-c",
                "{ cd ~ || exit 203; } && { command -v -- \"$1\" >/dev/null || exit 202; } && \"$@\"",
                "bash", "borg", "create", "/repo::archive", "/data"],
            arguments);
    }

    [Fact]
    public void WrapCommand_WorkingDirectoryAndPreCommands_ReachBashAsPositionalParameters()
    {
        var arguments = WslHelper.WrapCommand("borg", ["extract"], "/mnt/c/a b", ["export X=1"]);

        Assert.Equal(
            ["--exec", "bash", "-c",
                "{ cd -- \"$1\" || exit 201; } && shift && { export X=1 || exit 203; } && " +
                "{ command -v -- \"$1\" >/dev/null || exit 202; } && \"$@\"",
                "bash", "/mnt/c/a b", "borg", "extract"],
            arguments);
    }

    [SkippableFact]
    public async Task WrapCommand_MissingWorkingDirectory_IsReportedAsFailedStart()
    {
        BashHarness.RequireBash();
        using var temp = new TempDirectory();
        var missingDirectory = temp.Path + "/missing";

        var result = await RunWrappedAsync("printf", missingDirectory);

        Assert.Equal(ProcessStartError.WorkingDirectoryMissing, result.StartError);
        Assert.False(result.Completed);
    }

    [SkippableTheory]
    [InlineData("borgmate-test-missing-program")]
    [InlineData("/borgmate-test/missing-program")]
    public async Task WrapCommand_MissingProgram_IsReportedAsFailedStart(string program)
    {
        BashHarness.RequireBash();

        var result = await RunWrappedAsync(program, null);

        Assert.Equal(ProcessStartError.ProgramUnavailable, result.StartError);
        Assert.False(result.Completed);
    }

    [SkippableFact]
    public async Task WrapCommand_AskPassScriptCannotBeCreated_IsReportedAsFailedStart()
    {
        BashHarness.RequireBash();
        using var temp = new TempDirectory();
        var environment = new Dictionary<string, string> { ["TMPDIR"] = temp.Path + "/missing" };

        var result = await RunWrappedAsync(
            "printf", temp.Path, SshRepositoryTransport.BuildWslAskPassCommands(), environment);

        Assert.Equal(ProcessStartError.PreparationFailed, result.StartError);
        Assert.False(result.Completed);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(100)]
    [InlineData(127)]
    public void TranslateStartError_BorgExitCode_KeepsTheResult(int exitCode)
    {
        var result = new BorgResult(exitCode, "out", "err");

        Assert.Same(result, WslHelper.TranslateStartError(result, "borg", "/mnt/c/data"));
    }

    private static async Task<BorgResult> RunWrappedAsync(
        string program,
        string? workingDirectory,
        List<string>? preCommands = null,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var run = await BashHarness.RunWslArgumentsAsync(
            WslHelper.WrapCommand(program, [], workingDirectory, preCommands), environment);
        return WslHelper.TranslateStartError(new BorgResult(run.ExitCode, run.Stdout, ""), program, workingDirectory);
    }

    [SkippableFact]
    public async Task WrapCommand_HostileArguments_ArriveVerbatimWithoutExecutingShellSyntax()
    {
        BashHarness.RequireBash();

        using var temp = new TempDirectory();
        var workingDirectory = temp.Path + "/wrap $dir";
        Directory.CreateDirectory(workingDirectory);
        var hostile = new List<string>
        {
            $"$(touch {temp.Path}/marker)", $"`touch {temp.Path}/marker2`", "a\"b", "$HOME", "", "-n"
        };
        // The msys runtime on Windows re-parses single quotes in its command line; Linux runs the real value.
        if (!OperatingSystem.IsWindows())
            hostile.Add("it's");

        var result = await BashHarness.RunWslArgumentsAsync(
            WslHelper.WrapCommand("printf", ["%s\n", .. hostile], workingDirectory));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(hostile, result.Stdout.Split('\n').SkipLast(1));
        Assert.False(File.Exists(temp.Path + "/marker"));
        Assert.False(File.Exists(temp.Path + "/marker2"));
    }

    [SkippableFact]
    public async Task WrapCommand_PreCommandExitTrap_RunsAndExitCodeIsPropagated()
    {
        BashHarness.RequireBash();

        using var temp = new TempDirectory();
        var recorded = temp.Path + "/path";
        var preCommands = new List<string>
        {
            $"f=$(mktemp) && trap \"rm -f \\\"$f\\\"\" EXIT && printf %s \"$f\" > \"{recorded}\""
        };

        var result = await BashHarness.RunWslArgumentsAsync(
            WslHelper.WrapCommand("sh", ["-c", "exit 3"], null, preCommands));

        Assert.Equal(3, result.ExitCode);
        var temporaryFile = await File.ReadAllTextAsync(recorded);
        Assert.NotEmpty(temporaryFile);
        var existsResult = await BashHarness.RunWslArgumentsAsync(
            ["--exec", "bash", "-c", "test -e \"$1\" && echo present || echo absent", "bash", temporaryFile]);
        Assert.Equal("absent", existsResult.Stdout.Trim());
    }

    [SkippableFact]
    public async Task BuildCopySshKeyArguments_ShellMetacharactersInPathsAreCopiedLiterally()
    {
        BashHarness.RequireBash();

        using var temp = new TempDirectory();
        var directory = temp.Path;
        var source = directory + "/key$(touch $MARKER1)`touch $MARKER2`";
        var destination = directory + "/home/.ssh/copy$(touch $MARKER3)";
        await File.WriteAllTextAsync(source, "key-data");

        var result = await BashHarness.RunWslArgumentsAsync(
            WslHelper.BuildCopySshKeyArguments(source, destination),
            new Dictionary<string, string>
            {
                ["HOME"] = directory + "/home",
                ["MARKER1"] = directory + "/marker1",
                ["MARKER2"] = directory + "/marker2",
                ["MARKER3"] = directory + "/marker3"
            });

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("key-data", await File.ReadAllTextAsync(destination));
        Assert.False(File.Exists(directory + "/marker1"));
        Assert.False(File.Exists(directory + "/marker2"));
        Assert.False(File.Exists(directory + "/marker3"));
    }

    [Fact]
    public void WslKeyPath_SameFileNameInDifferentFolders_GetsSeparateCopiesOutsideUserKeys()
    {
        var work = WslHelper.WslKeyPath("/home/user", @"C:\Users\me\work\id_ed25519");
        var personal = WslHelper.WslKeyPath("/home/user", @"C:\Users\me\.ssh\id_ed25519");

        Assert.NotEqual(work, personal);
        Assert.StartsWith("/home/user/.ssh/borgmate/", work);
        Assert.EndsWith("-id_ed25519", work);
        Assert.NotEqual("/home/user/.ssh/id_ed25519", personal);
        Assert.Equal(work, WslHelper.WslKeyPath("/home/user", @"c:\users\me\WORK\id_ed25519"));
    }

    [Fact]
    public void ForwardEnvironment_ListsVariablesInWslEnv()
    {
        var environment = WslHelper.ForwardEnvironment(new Dictionary<string, string>
        {
            ["BORG_PASSPHRASE"] = "secret",
            ["BORG_EXIT_CODES"] = "modern"
        });

        Assert.Equal("secret", environment["BORG_PASSPHRASE"]);
        Assert.Equal("modern", environment["BORG_EXIT_CODES"]);
        Assert.EndsWith("BORG_PASSPHRASE:BORG_EXIT_CODES", environment["WSLENV"]);
    }
}
