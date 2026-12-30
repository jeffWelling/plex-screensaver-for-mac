using Montage.Core.Imaging;
using Xunit;

namespace Montage.Core.Tests;

public sealed class RecentTitleHistoryTests
{
    private static string HistoryFile(TempDirectory directory, string account) =>
        Path.Combine(directory.Path, "recent-titles-v1", RecentTitleHistory.Digest(account), "history.json");

    [Fact]
    public async Task HistoryPersistsHashedIdentitiesAndKeepsAccountsSeparate()
    {
        using var directory = new TempDirectory();
        await new RecentTitleHistory("account-a", directory.Path).RecordDisplayedAsync("Private Movie|2026");
        var dates = await new RecentTitleHistory("account-a", directory.Path).DatesAsync();
        Assert.Equal(RecentTitleHistory.Digest("Private Movie|2026"), Assert.Single(dates).Key);
        Assert.Empty(await new RecentTitleHistory("account-b", directory.Path).DatesAsync());
        Assert.DoesNotContain("Private Movie", File.ReadAllText(HistoryFile(directory, "account-a")));
    }

    [Fact]
    public async Task HistoryExpiresAndCapsEntries()
    {
        using var directory = new TempDirectory();
        var clock = new ManualClock();
        var history = new RecentTitleHistory("account", directory.Path, () => clock.Now);
        await history.RecordDisplayedAsync("old");
        clock.Advance(RecentTitleHistory.MaxAge + TimeSpan.FromSeconds(1));
        Assert.Empty(await history.DatesAsync());
        for (var i = 0; i < RecentTitleHistory.MaxEntries + 20; i++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(1));
            await history.RecordDisplayedAsync($"title-{i}");
        }
        var dates = await history.DatesAsync();
        Assert.Equal(RecentTitleHistory.MaxEntries, dates.Count);
        Assert.DoesNotContain(RecentTitleHistory.Digest("title-19"), dates.Keys);
        Assert.Contains(RecentTitleHistory.Digest("title-20"), dates.Keys);
    }

    [Fact]
    public async Task IndependentHistoryWritersDoNotLoseOneAnothersEntries()
    {
        using var directory = new TempDirectory();
        var a = new RecentTitleHistory("account", directory.Path);
        var b = new RecentTitleHistory("account", directory.Path);
        await Task.WhenAll(a.RecordDisplayedAsync("left"), b.RecordDisplayedAsync("right"));
        Assert.Equal(2, (await a.DatesAsync()).Count);
    }

    [Fact]
    public async Task UnreadableHistoryIsNotOverwritten()
    {
        using var directory = new TempDirectory();
        var history = new RecentTitleHistory("account", directory.Path);
        await history.RecordDisplayedAsync("kept");
        var file = HistoryFile(directory, "account");
        using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Empty(await history.DatesAsync());
            await history.RecordDisplayedAsync("lost");
        }
        Assert.Equal(RecentTitleHistory.Digest("kept"), Assert.Single(await history.DatesAsync()).Key);
    }
}
