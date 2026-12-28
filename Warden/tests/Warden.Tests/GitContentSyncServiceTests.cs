using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Warden.Configuration;
using Warden.Services;

namespace Warden.Tests;

public sealed class GitContentSyncServiceTests
{
    [Theory]
    [InlineData("*/5 * * * *", "2026-08-21T10:02:00", "2026-08-21T10:05:00")]
    [InlineData("*/5 * * * *", "2026-08-21T10:05:00", "2026-08-21T10:10:00")]
    [InlineData("0 2 * * *", "2026-08-21T10:02:00", "2026-08-22T02:00:00")]
    [InlineData("0 */6 * * *", "2026-08-21T10:02:00", "2026-08-21T12:00:00")]
    [InlineData("30 9 * * 1", "2026-08-21T10:02:00", "2026-08-24T09:30:00")]
    public void NextOccurrence_MatchesExpectedSchedule(string cron, string after, string expected)
    {
        Assert.True(CronSchedule.TryParse(cron, out var schedule));
        Assert.Equal(DateTime.Parse(expected), schedule.NextOccurrence(DateTime.Parse(after)));
    }

    [Theory]
    [InlineData("* * * *")]
    [InlineData("60 * * * *")]
    [InlineData("* * * 13 *")]
    public void TryParse_RejectsInvalidExpressions(string cron) => Assert.False(CronSchedule.TryParse(cron, out _));

    [Fact]
    public async Task FailedClone_IsRetriedAndThenPulls()
    {
        var root = Directory.CreateTempSubdirectory("warden-git-").FullName;
        try
        {
            var remote = Path.Combine(root, "remote");
            var content = Path.Combine(root, "content");
            var sync = new GitContentSyncService(
                new GitSyncOptions { Enabled = true, Url = remote }, content, NullLogger<GitContentSyncService>.Instance);

            Assert.False(await sync.SyncAsync(CancellationToken.None));

            Directory.CreateDirectory(remote);
            Git(remote, "init", "-q");
            Commit(remote, "one");
            Assert.True(await sync.SyncAsync(CancellationToken.None));
            Assert.Equal("one", await File.ReadAllTextAsync(Path.Combine(content, "page.md")));

            Commit(remote, "two");
            Assert.True(await sync.SyncAsync(CancellationToken.None));
            Assert.Equal("two", await File.ReadAllTextAsync(Path.Combine(content, "page.md")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task InterruptedMerge_IsNotMistakenForACheckout()
    {
        var root = Directory.CreateTempSubdirectory("warden-git-").FullName;
        try
        {
            var remote = Directory.CreateDirectory(Path.Combine(root, "remote")).FullName;
            var content = Directory.CreateDirectory(Path.Combine(root, "content")).FullName;
            Git(remote, "init", "-q");
            Commit(remote, "one");
            var blocker = Directory.CreateDirectory(Path.Combine(content, "page.md")).FullName;
            var sync = new GitContentSyncService(
                new GitSyncOptions { Enabled = true, Url = remote }, content, NullLogger<GitContentSyncService>.Instance);

            Assert.False(await sync.SyncAsync(CancellationToken.None));
            Assert.False(Directory.Exists(Path.Combine(content, ".git")));

            Directory.Delete(blocker);
            Assert.True(await sync.SyncAsync(CancellationToken.None));
            Assert.Equal("one", await File.ReadAllTextAsync(Path.Combine(content, "page.md")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void Commit(string repo, string text)
    {
        File.WriteAllText(Path.Combine(repo, "page.md"), text);
        Git(repo, "add", ".");
        Git(repo, "-c", "user.name=t", "-c", "user.email=t@example.invalid", "-c", "commit.gpgsign=false", "commit", "-qm", text);
    }

    private static void Git(string repo, params string[] args)
    {
        using var process = Process.Start(new ProcessStartInfo("git", args) { WorkingDirectory = repo })!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }
}
