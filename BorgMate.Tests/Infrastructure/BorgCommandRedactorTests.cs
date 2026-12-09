using BorgMate.Domain.Repositories;
using BorgMate.Infrastructure.Borg;

namespace BorgMate.Tests.Infrastructure;

public class BorgCommandRedactorTests
{
    [Theory]
    [InlineData("ssh://user:secret@host.example.com:2222/srv/borg", "ssh://***@host.example.com:2222/srv/borg")]
    [InlineData("ssh://user@host.example.com/srv/borg", "ssh://***@host.example.com/srv/borg")]
    [InlineData("s3:access:secret@bucket/path", "s3:***@bucket/path")]
    public void Redact_UserInfo_IsReplaced(string value, string expected)
    {
        Assert.Equal(expected, BorgCommandRedactor.Redact(value));
    }

    [Theory]
    [InlineData("")]
    [InlineData("--progress")]
    [InlineData("/srv/borg/repo::archive")]
    [InlineData(@"C:\Users\foo\repo")]
    [InlineData("ssh://host.example.com/srv/borg")]
    public void Redact_ValueWithoutUserInfo_IsKept(string value)
    {
        Assert.Equal(value, BorgCommandRedactor.Redact(value));
    }

    [Fact]
    public void RedactRepositoryLocation_SshRepository_HidesTheUserName()
    {
        var repository = new BorgRepository
        {
            Path = "backup@example.com:repo",
            LocationKind = BorgRepositoryLocationKind.SshFields,
            IsLocal = false
        };

        Assert.Equal("***@example.com:repo", BorgCommandRedactor.RedactRepositoryLocation(repository));
    }

    [Fact]
    public void RedactRepositoryLocation_BorgUrlRepository_RedactsTheUrlAndIgnoresThePath()
    {
        var repository = new BorgRepository
        {
            Path = "unused",
            BorgUrl = "sftp://user:secret@example.com/repo",
            LocationKind = BorgRepositoryLocationKind.BorgUrl,
            IsLocal = false
        };

        Assert.Equal("sftp://***@example.com/repo", BorgCommandRedactor.RedactRepositoryLocation(repository));
    }

    [Fact]
    public void RedactRepositoryLocation_LocalRepository_KeepsThePath()
    {
        var repository = new BorgRepository { Path = "/srv/borg/repo" };

        Assert.Equal("/srv/borg/repo", BorgCommandRedactor.RedactRepositoryLocation(repository));
    }
}
