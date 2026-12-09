using BorgMate.Domain.Repositories;
using BorgMate.Domain.Settings;
using BorgMate.Infrastructure.Borg;
using BorgMate.Infrastructure.Platform;
using BorgMate.Runtime.Security;
using Microsoft.Extensions.Logging;
using NSubstitute;
using WslHelper = BorgMate.Infrastructure.Platform.WslHelper;

namespace BorgMate.Tests.Infrastructure;

/// <summary>
/// Tests Borg1Service command argument construction.
/// Uses a test subclass that captures arguments passed to RunCommandAsync.
/// </summary>
public class Borg1ServiceTests
{
    private static readonly WslHelper Wsl = new(Substitute.For<ILogger<WslHelper>>());
    private static readonly SshAgentHelper SshAgent = new(Substitute.For<ILogger<SshAgentHelper>>(), null, Wsl);
    private static readonly INetworkShareMounter Mounter = Substitute.For<INetworkShareMounter>();

    private static TestBorg1Service CreateService(AppSettings? settings = null)
    {
        var appSettings = settings ?? new AppSettings();
        var transport = new SshRepositoryTransport(
            appSettings, SshAgent, Wsl, Substitute.For<WslSshHostKeyTrust>(Substitute.For<ILogger<WslSshHostKeyTrust>>()),
            Substitute.For<ILogger<SshRepositoryTransport>>());
        return new TestBorg1Service(
            Substitute.For<ILogger<Borg1Service>>(), appSettings, transport, Wsl, Mounter,
            new PromptingPassphraseProvider(null));
    }

    private static BorgRepository LocalRepo(string path = "/repo", BorgEncryptionMode enc = BorgEncryptionMode.None) =>
        new() { Name = "test", Path = path, IsLocal = true, EncryptionMode = enc };

    [Fact]
    public async Task InitAsync_LocalRepo_ProducesCorrectArgs()
    {
        var svc = CreateService();
        var repo = LocalRepo();
        repo.EncryptionMode = BorgEncryptionMode.RepokeyBlake2;
        svc.SetPassphrase(repo, "pass");

        await svc.InitAsync(repo);

        Assert.Contains("init", svc.LastArgs!);
        Assert.Contains("--encryption repokey-blake2", svc.LastArgs!);
        Assert.Contains($"-- {repo.Path}", svc.LastArgs!);
    }

    [Fact]
    public async Task InitAsync_EncryptedRepoWithoutCachedPassphrase_Throws()
    {
        var svc = CreateService();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            svc.InitAsync(LocalRepo(enc: BorgEncryptionMode.RepokeyBlake2)));
        Assert.Null(svc.LastArgs);
    }

    [Fact]
    public async Task RepositoryCommand_WithoutCachedPassphrase_PassesEmptyPassphrase()
    {
        var svc = CreateService();

        await svc.InfoRepoAsync(LocalRepo(enc: BorgEncryptionMode.RepokeyBlake2));

        Assert.Equal(string.Empty, svc.LastEnvVars!["BORG_PASSPHRASE"]);
    }

    [Fact]
    public async Task CreateBackupAsync_ProducesCorrectArgs()
    {
        var svc = CreateService();
        var repo = LocalRepo();
        var sources = new[] { "/home/user/docs", "/home/user/pics" };

        await svc.CreateBackupAsync(repo, "test-archive", sources);

        Assert.Contains("create", svc.LastArgs!);
        Assert.Contains("--progress", svc.LastArgs!);
        Assert.Contains("test-archive", svc.LastArgs!);
        Assert.Contains("/home/user/docs", svc.LastArgs!);
        Assert.Contains("/home/user/pics", svc.LastArgs!);
    }

    [Fact]
    public async Task CreateBackupAsync_WaitsForRepositoryLock()
    {
        var svc = CreateService();

        await svc.CreateBackupAsync(LocalRepo(), "archive", ["/data"]);

        Assert.Contains("--lock-wait 600", svc.LastArgs!);
    }

    [Fact]
    public async Task CreateBackupAsync_WithRateLimit_IncludesFlag()
    {
        var svc = CreateService();
        var repo = LocalRepo();
        repo.RateLimit = 1000;

        await svc.CreateBackupAsync(repo, "archive", ["/data"]);

        Assert.Contains("--remote-ratelimit 1000", svc.LastArgs!);
    }

    [Fact]
    public async Task CreateBackupAsync_WithExcludedPaths_IncludesLiteralPathPrefixes()
    {
        var svc = CreateService();
        var repo = LocalRepo();
        repo.ExcludedPaths.Add("/home/user/cache");
        repo.ExcludedPaths.Add("/home/user/large file.bin");

        await svc.CreateBackupAsync(repo, "archive", ["/home/user"]);

        Assert.Contains("pp:/home/user/cache", svc.LastArgv!);
        Assert.Contains("pp:/home/user/large file.bin", svc.LastArgv!);
    }

    [Fact]
    public async Task CreateBackupAsync_WithBorg145_ExcludesDatalessByDefault()
    {
        var svc = CreateService();
        svc.VersionOutput = "borg 1.4.5";

        await svc.CreateBackupAsync(LocalRepo(), "archive", ["/data"]);

        Assert.Contains("--exclude-dataless", svc.LastArgs!);
    }

    [Fact]
    public async Task CreateBackupAsync_ExcludeCloudFilesDisabled_OmitsExcludeDataless()
    {
        var svc = CreateService();
        svc.VersionOutput = "borg 1.4.5";
        var repo = LocalRepo();
        repo.ExcludeCloudFiles = false;

        await svc.CreateBackupAsync(repo, "archive", ["/data"]);

        Assert.DoesNotContain("--exclude-dataless", svc.LastArgs!);
    }

    [Fact]
    public async Task CreateBackupAsync_WithOlderBorg_OmitsExcludeDataless()
    {
        var svc = CreateService();
        svc.VersionOutput = "borg 1.4.4";

        await svc.CreateBackupAsync(LocalRepo(), "archive", ["/data"]);

        Assert.DoesNotContain("--exclude-dataless", svc.LastArgs!);
    }

    [Fact]
    public async Task PruneAsync_WithBorg145_UsesQuickStats()
    {
        var svc = CreateService();
        svc.VersionOutput = "borg 1.4.5";

        await svc.PruneAsync(LocalRepo());

        Assert.Contains("--quick-stats", svc.LastArgs!);
        Assert.DoesNotContain("--stats", svc.LastArgs!);
    }

    [Fact]
    public async Task PruneAsync_WithOlderBorg_KeepsFullStats()
    {
        var svc = CreateService();
        svc.VersionOutput = "borg 1.4.4";

        await svc.PruneAsync(LocalRepo());

        Assert.Contains("--stats", svc.LastArgs!);
        Assert.DoesNotContain("--quick-stats", svc.LastArgs!);
    }

    [Theory]
    [InlineData("borg 1.4.4", false)]
    [InlineData("borg 1.4.5", true)]
    [InlineData("borg 1.5.0", true)]
    [InlineData("borg 2.0.0b21", false)]
    public async Task SupportsFeatureAsync_GatesBorg145Features(string version, bool expected)
    {
        var svc = CreateService();
        svc.VersionOutput = version;

        Assert.Equal(expected, await svc.SupportsFeatureAsync(BorgCliFeature.ExcludeDataless));
    }

    [Theory]
    [InlineData("-oProxyCommand=touch pwned@example.com:repo")]
    [InlineData("-oProxyCommand=touch:repo")]
    [InlineData("ssh://-oProxyCommand=touch$IFS@example.com/repo")]
    public async Task ListArchivesAsync_SshDestinationStartingWithDash_DoesNotRunBorg(string path)
    {
        var svc = CreateService();
        var repo = new BorgRepository
        {
            Name = "test", Path = path, IsLocal = false, LocationKind = BorgRepositoryLocationKind.SshFields
        };

        await Assert.ThrowsAsync<ArgumentException>(() => svc.ListArchivesAsync(repo));
        Assert.Null(svc.LastArgs);
    }

    [Fact]
    public async Task ListArchivesAsync_ProducesJsonFlag()
    {
        var svc = CreateService();
        var repo = LocalRepo();

        await svc.ListArchivesAsync(repo);

        Assert.Contains("list", svc.LastArgs!);
        Assert.Contains("--json", svc.LastArgs!);
        Assert.Contains($"-- {repo.Path}", svc.LastArgs!);
    }

    [Fact]
    public async Task InfoArchiveAsync_ProducesCorrectArgs()
    {
        var svc = CreateService();
        var repo = LocalRepo();

        await svc.InfoArchiveAsync(repo, "my-archive");

        Assert.Contains("info", svc.LastArgs!);
        Assert.Contains("--json", svc.LastArgs!);
        Assert.Contains($"{repo.Path}::my-archive", svc.LastArgs!);
    }

    [Fact]
    public async Task DeleteArchiveAsync_Borg1Syntax()
    {
        var svc = CreateService();
        var repo = LocalRepo();

        await svc.DeleteArchiveAsync(repo, "old-archive");

        Assert.Contains("delete", svc.LastArgs!);
        Assert.Contains($"{repo.Path}::old-archive", svc.LastArgs!);
    }

    [Fact]
    public async Task PruneAsync_ProducesStatsAndList()
    {
        var svc = CreateService();
        var repo = LocalRepo();

        await svc.PruneAsync(repo);

        Assert.Contains("prune", svc.LastArgs!);
        Assert.Contains($"-- {repo.Path}", svc.LastArgs!);
        Assert.Contains("--stats", svc.LastArgs!);
        Assert.Contains("--list", svc.LastArgs!);
    }

    [Fact]
    public async Task PruneAsync_EmitsKeepFlagsFromPruneOptions()
    {
        var svc = CreateService();
        var repo = LocalRepo();
        repo.PruneOptions.KeepDaily = 7;
        repo.PruneOptions.KeepWeekly = 4;
        repo.PruneOptions.KeepMonthly = 6;

        await svc.PruneAsync(repo);

        Assert.Contains("--keep-daily 7", svc.LastArgs!);
        Assert.Contains("--keep-weekly 4", svc.LastArgs!);
        Assert.Contains("--keep-monthly 6", svc.LastArgs!);
    }

    [Fact]
    public async Task PruneAsync_OmitsKeepFlagsWhenNoRetention()
    {
        var svc = CreateService();
        var repo = LocalRepo();

        await svc.PruneAsync(repo);

        Assert.DoesNotContain("--keep-", svc.LastArgs!);
    }

    [Fact]
    public async Task CheckAsync_ProducesProgressFlag()
    {
        var svc = CreateService();
        var repo = LocalRepo();

        await svc.CheckAsync(repo);

        Assert.Contains("check", svc.LastArgs!);
        Assert.Contains($"-- {repo.Path}", svc.LastArgs!);
        Assert.Contains("--progress", svc.LastArgs!);
    }

    [Fact]
    public async Task CompactAsync_ProducesProgressFlag()
    {
        var svc = CreateService();
        var repo = LocalRepo();

        await svc.CompactAsync(repo);

        Assert.Contains("compact", svc.LastArgs!);
        Assert.Contains($"-- {repo.Path}", svc.LastArgs!);
        Assert.Contains("--progress", svc.LastArgs!);
    }

    [Fact]
    public async Task ExtractAsync_WithPaths_IncludesThemInArgs()
    {
        var svc = CreateService();
        var repo = LocalRepo();

        await svc.ExtractAsync(repo, "archive", "/restore", new BorgExtractOptions(), ["dir1/file.txt", "dir2"]);

        Assert.Contains("extract", svc.LastArgs!);
        Assert.Contains("--progress", svc.LastArgs!);
        Assert.Contains("--noflags", svc.LastArgs!);
        Assert.Contains("--noacls", svc.LastArgs!);
        Assert.Contains("--noxattrs", svc.LastArgs!);
        Assert.DoesNotContain("--sparse", svc.LastArgs!);
        Assert.Contains("dir1/file.txt", svc.LastArgs!);
        Assert.Contains("dir2", svc.LastArgs!);
    }

    [Fact]
    public async Task ExtractAsync_UsesSelectedOptions()
    {
        var svc = CreateService();
        var repo = LocalRepo();
        var options = new BorgExtractOptions
        {
            NoFlags = false,
            NoAcls = true,
            NoXattrs = false,
            Sparse = true
        };

        await svc.ExtractAsync(repo, "archive", "/restore", options);

        Assert.DoesNotContain("--noflags", svc.LastArgs!);
        Assert.Contains("--noacls", svc.LastArgs!);
        Assert.DoesNotContain("--noxattrs", svc.LastArgs!);
        Assert.Contains("--sparse", svc.LastArgs!);
    }

    [Fact]
    public async Task DiffArchivesAsync_ProducesCorrectArgs()
    {
        var svc = CreateService();
        var repo = LocalRepo();

        await svc.DiffArchivesAsync(repo, "archive1", "archive2");

        Assert.Contains("diff", svc.LastArgs!);
        Assert.Contains($"{repo.Path}::archive1", svc.LastArgs!);
        Assert.Contains("archive2", svc.LastArgs!);
    }

    [Fact]
    public async Task InfoRepoAsync_ProducesJsonFlag()
    {
        var svc = CreateService();
        var repo = LocalRepo();

        await svc.InfoRepoAsync(repo);

        Assert.Contains("info", svc.LastArgs!);
        Assert.Contains("--json", svc.LastArgs!);
        Assert.Contains($"-- {repo.Path}", svc.LastArgs!);
    }

    [Fact]
    public async Task ChangePassphraseAsync_ProducesCorrectArgs()
    {
        var svc = CreateService();
        var repo = LocalRepo(enc: BorgEncryptionMode.RepokeyBlake2);

        await svc.ChangePassphraseAsync(repo, "new-pass");

        Assert.Contains("key change-passphrase", svc.LastArgs!);
        Assert.Contains($"-- {repo.Path}", svc.LastArgs!);
    }

    [Fact]
    public async Task ChangePassphraseAsync_SetsBothPassphraseEnvVars()
    {
        var svc = CreateService();
        var repo = LocalRepo(enc: BorgEncryptionMode.RepokeyBlake2);
        svc.SetPassphrase(repo, "old-pass");

        await svc.ChangePassphraseAsync(repo, "new-pass");

        Assert.NotNull(svc.LastEnvVars);
        Assert.Equal("old-pass", svc.LastEnvVars!["BORG_PASSPHRASE"]);
        Assert.Equal("new-pass", svc.LastEnvVars!["BORG_NEW_PASSPHRASE"]);
    }

    [Fact]
    public async Task RepositoryCommand_RefusesRelocatedRepositoryByDefault()
    {
        var svc = CreateService();

        await svc.ChangePassphraseAsync(LocalRepo(), "new-pass");

        Assert.Equal("no", svc.LastEnvVars!["BORG_RELOCATED_REPO_ACCESS_IS_OK"]);
    }

    [Fact]
    public async Task AcceptRelocationAsync_ListsLastArchiveAcceptingRelocation()
    {
        var svc = CreateService();
        var repo = LocalRepo();

        await svc.AcceptRelocationAsync(repo);

        Assert.StartsWith("list --short --last 1 -- ", svc.LastArgs);
        Assert.Contains($"-- {repo.Path}", svc.LastArgs!);
        Assert.Equal("yes", svc.LastEnvVars!["BORG_RELOCATED_REPO_ACCESS_IS_OK"]);
    }

    public static TheoryData<string> HostileValues => new()
    {
        "x$(touch marker)", "a\"b --rsh=evil", "-rf", "it's"
    };

    [Theory]
    [MemberData(nameof(HostileValues))]
    public async Task CreateBackupAsync_HostileSourcePath_IsOneVerbatimElementAfterDoubleDash(string value)
    {
        var svc = CreateService();

        await svc.CreateBackupAsync(LocalRepo(), "archive", [value]);

        Assert.Equal(["--", "/repo::archive", value], svc.LastArgv!.TakeLast(3));
    }

    [Theory]
    [MemberData(nameof(HostileValues))]
    public async Task ExtractAsync_HostileMemberPath_IsOneVerbatimElementAfterDoubleDash(string value)
    {
        var svc = CreateService();

        await svc.ExtractAsync(LocalRepo(), "archive", "/restore", new BorgExtractOptions(), [value]);

        Assert.Equal(["--", "/repo::archive", $"pp:{value}"], svc.LastArgv!.TakeLast(3));
    }

    [Theory]
    [InlineData("re:.*")]
    [InlineData("sh:**")]
    public async Task ExtractAsync_MemberPathLookingLikePattern_StaysLiteralPathPrefix(string value)
    {
        var svc = CreateService();

        await svc.ExtractAsync(LocalRepo(), "archive", "/restore", new BorgExtractOptions(), [value]);

        Assert.Equal($"pp:{value}", svc.LastArgv![^1]);
    }

    [Theory]
    [MemberData(nameof(HostileValues))]
    public async Task DeleteArchiveAsync_HostileArchiveName_IsOneVerbatimElementAfterDoubleDash(string value)
    {
        var svc = CreateService();

        await svc.DeleteArchiveAsync(LocalRepo(), value);

        Assert.Equal(["delete", "--", $"/repo::{value}"], svc.LastArgv);
    }

    [Fact]
    public async Task DeleteArchiveAsync_ArchiveNameWithBraces_StaysLiteralForPlaceholderExpansion()
    {
        var svc = CreateService();

        await svc.DeleteArchiveAsync(LocalRepo(), "backup-{now}");

        Assert.Equal(["delete", "--", "/repo::backup-{{now}}"], svc.LastArgv);
    }

    [Fact]
    public async Task CreateBackupAsync_ArchiveNameWithBraces_StaysLiteralForPlaceholderExpansion()
    {
        var svc = CreateService();

        await svc.CreateBackupAsync(LocalRepo(), "{hostname}-2026", ["/data"]);

        Assert.Equal(["--", "/repo::{{hostname}}-2026", "/data"], svc.LastArgv!.TakeLast(3));
    }

    [Fact]
    public async Task DiffArchivesAsync_ArchiveNamesWithBraces_StayLiteralForPlaceholderExpansion()
    {
        var svc = CreateService();

        await svc.DiffArchivesAsync(LocalRepo(), "backup-{a}", "backup-{b}");

        Assert.Equal(["diff", "--", "/repo::backup-{{a}}", "backup-{{b}}"], svc.LastArgv);
    }

    /// <summary>
    /// Test subclass that captures RunCommandAsync arguments instead of executing processes.
    /// </summary>
    private class TestBorg1Service : Borg1Service
    {
        private readonly PromptingPassphraseProvider _passphrase;

        public TestBorg1Service(
            ILogger<Borg1Service> logger,
            AppSettings settings,
            SshRepositoryTransport sshTransport,
            WslHelper wsl,
            INetworkShareMounter shareMounter,
            PromptingPassphraseProvider passphrase)
            : base(logger, settings, sshTransport, wsl, shareMounter, passphrase)
        {
            _passphrase = passphrase;
        }

        public string? LastFileName { get; private set; }
        public IReadOnlyList<string>? LastArgv { get; private set; }
        public string? LastArgs { get; private set; }
        public IReadOnlyDictionary<string, string>? LastEnvVars { get; private set; }

        /// <summary>Stdout returned for "borg --version" probes; empty means undetectable version.</summary>
        public string VersionOutput { get; set; } = "";

        public void SetPassphrase(BorgRepository repo, string value) => _passphrase.Set(repo, value);

        protected override Task<BorgResult> RunCommandAsync(
            string fileName, IReadOnlyList<string> arguments, BorgEnv? env = null,
            string? workingDirectory = null, CancellationToken ct = default,
            Action<string>? onStderrLine = null)
        {
            if (arguments is ["--version"])
                return Task.FromResult(new BorgResult(0, VersionOutput, ""));

            LastFileName = fileName;
            LastArgv = arguments;
            LastArgs = string.Join(' ', arguments);
            LastEnvVars = env?.Variables;
            return Task.FromResult(new BorgResult(0, "", ""));
        }
    }
}
