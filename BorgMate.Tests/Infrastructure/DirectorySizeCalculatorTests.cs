using System.Diagnostics;
using BorgMate.Infrastructure.Platform;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace BorgMate.Tests.Infrastructure;

public class DirectorySizeCalculatorTests
{
    [Fact]
    public void Calculate_ExcludedFilesAndDirectories_AreNotCounted()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            File.WriteAllText(Path.Combine(root.FullName, "included.txt"), "1234");
            var excludedFile = Path.Combine(root.FullName, "excluded.txt");
            File.WriteAllText(excludedFile, "1234567");

            var excludedDirectory = root.CreateSubdirectory("cache");
            File.WriteAllText(Path.Combine(excludedDirectory.FullName, "cached.bin"), "123456");
            var similarlyNamedDirectory = root.CreateSubdirectory("cache-other");
            File.WriteAllText(Path.Combine(similarlyNamedDirectory.FullName, "kept.bin"), "12");

            var calculator = new DirectorySizeCalculator(
                Substitute.For<ILogger<DirectorySizeCalculator>>());

            var (totalSize, fileCount) = calculator.Calculate(
                [root.FullName],
                [excludedFile, excludedDirectory.FullName],
                CancellationToken.None);

            Assert.Equal(6, totalSize);
            Assert.Equal(2, fileCount);
        }
        finally
        {
            root.Delete(true);
        }
    }

    [Fact]
    public void Calculate_DirectoryLinkToAncestor_CountsEachFileOnce()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            File.WriteAllText(Path.Combine(root.FullName, "data.bin"), "1234");
            var link = Path.Combine(root.CreateSubdirectory("sub").FullName, "loop");
            CreateDirectoryLink(link, root.FullName);
            try
            {
                var calculator = new DirectorySizeCalculator(
                    Substitute.For<ILogger<DirectorySizeCalculator>>());

                var (totalSize, fileCount) = calculator.Calculate([root.FullName], [], CancellationToken.None);

                Assert.Equal(4, totalSize);
                Assert.Equal(1, fileCount);
            }
            finally
            {
                // A recursive delete reports a junction as inaccessible on Windows.
                Directory.Delete(link);
            }
        }
        finally
        {
            root.Delete(true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Calculate_SourceIsDirectoryLink_CountsNothingBehindIt(bool trailingSeparator)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var target = root.CreateSubdirectory("target").FullName;
            File.WriteAllText(Path.Combine(target, "data.bin"), "1234");
            var link = Path.Combine(root.FullName, "link");
            CreateDirectoryLink(link, target);
            try
            {
                var calculator = new DirectorySizeCalculator(
                    Substitute.For<ILogger<DirectorySizeCalculator>>());
                var source = trailingSeparator ? link + Path.DirectorySeparatorChar : link;

                var (totalSize, fileCount) = calculator.Calculate([source], [], CancellationToken.None);

                Assert.Equal(0, totalSize);
                Assert.Equal(0, fileCount);
            }
            finally
            {
                Directory.Delete(link);
            }
        }
        finally
        {
            root.Delete(true);
        }
    }

    /// <summary>Creates a junction on Windows, where a symbolic link needs a privilege, and a symbolic link elsewhere.</summary>
    private static void CreateDirectoryLink(string linkPath, string targetPath)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
            return;
        }

        using var process = Process.Start(new ProcessStartInfo("cmd.exe")
        {
            ArgumentList = { "/c", "mklink", "/J", linkPath, targetPath },
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        });
        Assert.NotNull(process);
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }
}
